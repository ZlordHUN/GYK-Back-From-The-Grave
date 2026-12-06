using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The one byte form of a <see cref="QuestLifecycleLedger"/>.
    ///
    /// Why it exists: a baseline, a save or a late join can only adopt the
    /// ledger if two peers holding the same ledger produce the same bytes and
    /// a receiver can refuse anything else. So the form is canonical (rows in
    /// ordinal id order, one length prefix per length, defined values only)
    /// and the decoder is strict: any accepted input re-encodes to itself.
    ///
    /// Layout, all integers little-endian:
    /// version (1) | ledger revision (u64) | quest count (u16) | quests |
    /// NPC count (u16) | NPCs. A quest is id | state | flags | revision (u64)
    /// | pending outcome | start time (i64) | completions (u32) | start
    /// operation | completion operation. An NPC is id | membership | revision
    /// (u64) | last operation | task count (u8) | tasks. A task is id | state
    /// | revision (u64) | last operation. An operation is actor, session
    /// epoch and operation id, each u64. An id is a one- or two-byte length
    /// followed by strict UTF-8, the same prefix QuestEventCodec uses.
    ///
    /// It is NOT carried or stored by anything: no message, save file or
    /// state-boundary catalog names it, and it authenticates nobody.
    /// </summary>
    public static class QuestLifecycleLedgerCodec
    {
        public const byte Version = 1;

        /// <summary>Actor, session epoch and operation id, eight bytes each.</summary>
        public const int OperationRefBytes = 24;

        /// <summary>Version, ledger revision and quest count.</summary>
        public const int HeaderBytes = 1 + 8 + 2;

        /// <summary>A quest row without its id.</summary>
        public const int QuestFixedBytes = 1 + 1 + 8 + 1 + 8 + 4 + 2 * OperationRefBytes;

        /// <summary>An NPC row without its id and its tasks.</summary>
        public const int NpcFixedBytes = 1 + 8 + OperationRefBytes + 1;

        /// <summary>A task row without its id.</summary>
        public const int TaskFixedBytes = 1 + 8 + OperationRefBytes;

        /// <summary>The longest id field: a two-byte length and the longest id.</summary>
        public const int MaxIdFieldBytes = 2 + QuestLifecycleLedger.MaxIdBytes;

        /// <summary>An empty ledger: the header and an NPC count of zero.</summary>
        public const int MinimumEncodedBytes = HeaderBytes + 2;

        /// <summary>
        /// The size of a ledger with every table full and every id at its
        /// longest. It is derived from the ledger bounds, so every ledger the
        /// ledger itself accepts has an encoding and nothing longer is read.
        /// </summary>
        public const int MaxEncodedBytes =
            HeaderBytes +
            QuestLifecycleLedger.MaxQuests * (MaxIdFieldBytes + QuestFixedBytes) +
            2 +
            QuestLifecycleLedger.MaxNpcs * (MaxIdFieldBytes + NpcFixedBytes +
                QuestLifecycleLedger.MaxTasksPerNpc * (MaxIdFieldBytes + TaskFixedBytes));

        public const byte FlagOneTime = 1;
        public const byte FlagExecuted = 2;

        /// <summary>
        /// The two history flags are stored because nothing else implies them:
        /// a repeatable quest that was rearmed keeps them with no terminal state.
        /// </summary>
        public const byte FlagHasSucceeded = 4;
        public const byte FlagHasFailed = 8;

        /// <summary>Any other flag bit is refused, so a flags byte has one meaning.</summary>
        public const byte DefinedFlags = FlagOneTime | FlagExecuted | FlagHasSucceeded | FlagHasFailed;

        // The shortest row of each kind, used to refuse a count the remaining
        // bytes cannot hold before a list is sized from it.
        private const int MinQuestBytes = 2 + QuestFixedBytes;
        private const int MinNpcBytes = 2 + NpcFixedBytes;
        private const int MinTaskBytes = 2 + TaskFixedBytes;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>
        /// Writes the ledger in its canonical form. The size is measured and
        /// checked first, so a refusal allocates no result. False only for a
        /// null ledger or one that breaks its own bounds.
        /// </summary>
        public static bool TryEncode(QuestLifecycleLedger ledger, out byte[] bytes)
        {
            bytes = null;
            if (ledger == null)
                return false;

            // The copies are already in ordinal id order, which is the canonical order.
            QuestLifecycleRecord[] quests = ledger.CopyRecords();
            QuestNpcRecord[] npcs = ledger.CopyNpcs();
            if (quests.Length > QuestLifecycleLedger.MaxQuests || npcs.Length > QuestLifecycleLedger.MaxNpcs)
                return false;

            long total = MinimumEncodedBytes;
            int idBytes;
            for (int index = 0; index < quests.Length; index++)
            {
                if (!TryMeasureId(quests[index].QuestId, out idBytes))
                    return false;
                total += idBytes + QuestFixedBytes;
            }

            var tasks = new QuestTaskRecord[npcs.Length][];
            for (int index = 0; index < npcs.Length; index++)
            {
                if (!TryMeasureId(npcs[index].NpcId, out idBytes))
                    return false;
                total += idBytes + NpcFixedBytes;

                QuestTaskRecord[] rows = ledger.CopyTasks(npcs[index].NpcId);
                if (rows.Length > QuestLifecycleLedger.MaxTasksPerNpc)
                    return false;
                for (int task = 0; task < rows.Length; task++)
                {
                    if (!TryMeasureId(rows[task].TaskId, out idBytes))
                        return false;
                    total += idBytes + TaskFixedBytes;
                }

                tasks[index] = rows;
            }

            if (total > MaxEncodedBytes)
                return false;

            var buffer = new byte[(int)total];
            int position = 0;
            buffer[position++] = Version;
            WriteUInt64(buffer, ref position, ledger.LedgerRevision);
            WriteUInt16(buffer, ref position, quests.Length);
            for (int index = 0; index < quests.Length; index++)
            {
                QuestLifecycleRecord quest = quests[index];
                WriteId(buffer, ref position, quest.QuestId);
                buffer[position++] = (byte)quest.State;
                buffer[position++] = (byte)(
                    (quest.OneTime ? FlagOneTime : 0) |
                    (quest.Executed ? FlagExecuted : 0) |
                    (quest.HasSucceeded ? FlagHasSucceeded : 0) |
                    (quest.HasFailed ? FlagHasFailed : 0));
                WriteUInt64(buffer, ref position, quest.Revision);
                buffer[position++] = (byte)quest.PendingOutcome;
                WriteUInt64(buffer, ref position, unchecked((ulong)quest.StartTime));
                WriteUInt32(buffer, ref position, quest.Completions);
                WriteOperation(buffer, ref position, quest.StartOperation);
                WriteOperation(buffer, ref position, quest.CompletionOperation);
            }

            WriteUInt16(buffer, ref position, npcs.Length);
            for (int index = 0; index < npcs.Length; index++)
            {
                QuestNpcRecord npc = npcs[index];
                WriteId(buffer, ref position, npc.NpcId);
                buffer[position++] = (byte)npc.Membership;
                WriteUInt64(buffer, ref position, npc.Revision);
                WriteOperation(buffer, ref position, npc.LastOperation);
                buffer[position++] = (byte)tasks[index].Length;
                for (int task = 0; task < tasks[index].Length; task++)
                {
                    QuestTaskRecord row = tasks[index][task];
                    WriteId(buffer, ref position, row.TaskId);
                    buffer[position++] = (byte)row.State;
                    WriteUInt64(buffer, ref position, row.Revision);
                    WriteOperation(buffer, ref position, row.LastOperation);
                }
            }

            if (position != buffer.Length)
                return false;
            bytes = buffer;
            return true;
        }

        /// <summary>
        /// Reads a ledger, or refuses the whole input. Every row is rebuilt
        /// through the record rules and the ledger is assembled only after the
        /// last byte was accounted for, so a caller never sees part of one.
        /// Each byte is read once into a validated value, so the input array
        /// need not be copied to be safe against a later change.
        /// </summary>
        public static bool TryDecode(byte[] bytes, out QuestLifecycleLedger ledger)
        {
            ledger = null;
            if (bytes == null || bytes.Length < MinimumEncodedBytes || bytes.Length > MaxEncodedBytes)
                return false;

            var reader = new Reader(bytes);
            byte version;
            ulong ledgerRevision;
            int questCount;
            if (!reader.TryReadByte(out version) || version != Version ||
                !reader.TryReadUInt64(out ledgerRevision) ||
                !reader.TryReadUInt16(out questCount) ||
                questCount > QuestLifecycleLedger.MaxQuests ||
                (long)questCount * MinQuestBytes > reader.Remaining)
                return false;

            var quests = new List<QuestLifecycleRecord>(questCount);
            string previousId = null;
            for (int index = 0; index < questCount; index++)
            {
                string questId;
                byte state;
                byte flags;
                ulong revision;
                byte pendingOutcome;
                ulong startTime;
                uint completions;
                QuestOperationRef startOperation;
                QuestOperationRef completionOperation;
                QuestLifecycleRecord record;
                if (!reader.TryReadId(out questId) ||
                    !IsAfter(previousId, questId) ||
                    !reader.TryReadByte(out state) ||
                    !reader.TryReadByte(out flags) || (flags & ~DefinedFlags) != 0 ||
                    !reader.TryReadUInt64(out revision) ||
                    !reader.TryReadByte(out pendingOutcome) ||
                    !reader.TryReadUInt64(out startTime) ||
                    !reader.TryReadUInt32(out completions) ||
                    !reader.TryReadOperation(out startOperation) ||
                    !reader.TryReadOperation(out completionOperation) ||
                    !QuestLifecycleRecord.TryCreate(
                        questId,
                        (QuestLifecycleState)state,
                        revision,
                        (flags & FlagOneTime) != 0,
                        (flags & FlagExecuted) != 0,
                        startOperation,
                        completionOperation,
                        (QuestLifecycleOutcome)pendingOutcome,
                        unchecked((long)startTime),
                        completions,
                        (flags & FlagHasSucceeded) != 0,
                        (flags & FlagHasFailed) != 0,
                        out record))
                    return false;

                quests.Add(record);
                previousId = questId;
            }

            int npcCount;
            if (!reader.TryReadUInt16(out npcCount) ||
                npcCount > QuestLifecycleLedger.MaxNpcs ||
                (long)npcCount * MinNpcBytes > reader.Remaining)
                return false;

            var npcs = new List<QuestNpcRecord>(npcCount);
            var tasks = new List<QuestTaskRecord>();
            previousId = null;
            for (int index = 0; index < npcCount; index++)
            {
                string npcId;
                byte membership;
                ulong revision;
                QuestOperationRef lastOperation;
                byte taskCount;
                QuestNpcRecord npc;
                if (!reader.TryReadId(out npcId) ||
                    !IsAfter(previousId, npcId) ||
                    !reader.TryReadByte(out membership) ||
                    !reader.TryReadUInt64(out revision) ||
                    !reader.TryReadOperation(out lastOperation) ||
                    !reader.TryReadByte(out taskCount) ||
                    taskCount > QuestLifecycleLedger.MaxTasksPerNpc ||
                    (long)taskCount * MinTaskBytes > reader.Remaining ||
                    !QuestNpcRecord.TryCreate(npcId, (QuestNpcMembership)membership, revision, lastOperation, out npc))
                    return false;

                string previousTaskId = null;
                for (int task = 0; task < taskCount; task++)
                {
                    string taskId;
                    byte taskState;
                    ulong taskRevision;
                    QuestOperationRef taskOperation;
                    QuestTaskRecord row;
                    if (!reader.TryReadId(out taskId) ||
                        !IsAfter(previousTaskId, taskId) ||
                        !reader.TryReadByte(out taskState) ||
                        !reader.TryReadUInt64(out taskRevision) ||
                        !reader.TryReadOperation(out taskOperation) ||
                        !QuestTaskRecord.TryCreate(
                            npcId, taskId, (QuestTaskState)taskState, taskRevision, taskOperation, out row))
                        return false;

                    tasks.Add(row);
                    previousTaskId = taskId;
                }

                npcs.Add(npc);
                previousId = npcId;
            }

            if (reader.Remaining != 0)
                return false;

            // The rules that span rows (a removed NPC holds only tombstones,
            // and the bounds once more) belong to the ledger and are applied there.
            return QuestLifecycleLedger.TryRestore(ledgerRevision, quests, npcs, tasks, out ledger);
        }

        /// <summary>
        /// Strictly ascending in the ordinal (UTF-16 code unit) order the
        /// ledger lists its rows in. One rule refuses both a repeated id and
        /// rows out of order, which is what gives a ledger a single encoding.
        /// </summary>
        private static bool IsAfter(string previousId, string id)
        {
            return previousId == null || string.CompareOrdinal(previousId, id) < 0;
        }

        private static bool TryMeasureId(string value, out int fieldBytes)
        {
            fieldBytes = 0;
            if (!QuestLedgerText.IsBoundedId(value, QuestLifecycleLedger.MaxIdBytes))
                return false;

            int length = StrictUtf8.GetByteCount(value);
            fieldBytes = length + (length >= 128 ? 2 : 1);
            return true;
        }

        private static void WriteId(byte[] buffer, ref int position, string value)
        {
            int length = StrictUtf8.GetByteCount(value);
            if (length >= 128)
            {
                buffer[position++] = (byte)((length & 0x7f) | 0x80);
                buffer[position++] = (byte)(length >> 7);
            }
            else
            {
                buffer[position++] = (byte)length;
            }

            position += StrictUtf8.GetBytes(value, 0, value.Length, buffer, position);
        }

        private static void WriteOperation(byte[] buffer, ref int position, QuestOperationRef operation)
        {
            WriteUInt64(buffer, ref position, operation.ActorSteamId);
            WriteUInt64(buffer, ref position, operation.SessionEpoch);
            WriteUInt64(buffer, ref position, operation.OperationId);
        }

        private static void WriteUInt16(byte[] buffer, ref int position, int value)
        {
            buffer[position++] = (byte)value;
            buffer[position++] = (byte)(value >> 8);
        }

        private static void WriteUInt32(byte[] buffer, ref int position, uint value)
        {
            for (int shift = 0; shift < 32; shift += 8)
                buffer[position++] = (byte)(value >> shift);
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                buffer[position++] = (byte)(value >> shift);
        }

        /// <summary>
        /// A forward-only cursor that answers false instead of reading past
        /// the end, so a truncated input is a refusal and never an exception.
        /// </summary>
        private sealed class Reader
        {
            private readonly byte[] data;
            private int position;

            internal Reader(byte[] data)
            {
                this.data = data;
            }

            internal int Remaining => data.Length - position;

            internal bool TryReadByte(out byte value)
            {
                value = 0;
                if (Remaining < 1)
                    return false;
                value = data[position++];
                return true;
            }

            internal bool TryReadUInt16(out int value)
            {
                value = 0;
                if (Remaining < 2)
                    return false;
                value = data[position] | (data[position + 1] << 8);
                position += 2;
                return true;
            }

            internal bool TryReadUInt32(out uint value)
            {
                value = 0u;
                if (Remaining < 4)
                    return false;
                for (int shift = 0; shift < 32; shift += 8)
                    value |= (uint)data[position++] << shift;
                return true;
            }

            internal bool TryReadUInt64(out ulong value)
            {
                value = 0UL;
                if (Remaining < 8)
                    return false;
                for (int shift = 0; shift < 64; shift += 8)
                    value |= (ulong)data[position++] << shift;
                return true;
            }

            internal bool TryReadOperation(out QuestOperationRef operation)
            {
                operation = QuestOperationRef.Absent;
                ulong actor;
                ulong epoch;
                ulong operationId;
                if (!TryReadUInt64(out actor) || !TryReadUInt64(out epoch) || !TryReadUInt64(out operationId))
                    return false;
                operation = new QuestOperationRef(actor, epoch, operationId);
                return true;
            }

            /// <summary>
            /// A length below 128 takes one byte and any other takes two, so a
            /// two-byte prefix whose high part is zero is a second spelling of
            /// a short length and is refused.
            /// </summary>
            internal bool TryReadId(out string value)
            {
                value = null;
                byte first;
                if (!TryReadByte(out first))
                    return false;

                int length = first & 0x7f;
                if ((first & 0x80) != 0)
                {
                    byte second;
                    if (!TryReadByte(out second) || (second & 0x80) != 0 || second == 0)
                        return false;
                    length |= second << 7;
                }

                if (length == 0 || length > QuestLifecycleLedger.MaxIdBytes || length > Remaining)
                    return false;

                try
                {
                    value = StrictUtf8.GetString(data, position, length);
                }
                catch (DecoderFallbackException)
                {
                    value = null;
                    return false;
                }

                position += length;
                return true;
            }
        }
    }
}
