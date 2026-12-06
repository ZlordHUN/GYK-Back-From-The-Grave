using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The native side of a committed task update on the host. It is called once
    /// for each commit the handler reports, never for a refusal or a replay. It
    /// applies the task to the host's game through the legacy receive path and
    /// announces it, and it must not throw.
    /// </summary>
    public interface IQuestTaskStateEffects
    {
        void ApplyCommitted(string npcId, string taskId, QuestTaskState state);
    }

    /// <summary>
    /// The canonical form of quest.task-state:v1: the NPC id and the task id in
    /// the ledger's id form (a length of one byte below 128, otherwise two, then
    /// 1 to 1,024 bytes of strict UTF-8), the requested state as the ledger's
    /// <see cref="QuestTaskState"/> byte, and the expected task revision, integers
    /// little-endian. Zero is the expected revision of a task with no row. The
    /// answer is one ledger result, a zero byte and the task revision after the
    /// command.
    /// </summary>
    public static class QuestTaskStateWire
    {
        public const string Token = "quest.task-state:v1";

        /// <summary>The state byte and the expected revision.</summary>
        public const int FixedPayloadBytes = 1 + 8;

        /// <summary>The largest id field: the two-byte length and 1,024 bytes.</summary>
        public const int MaximumIdFieldBytes = 2 + QuestLifecycleLedger.MaxIdBytes;

        /// <summary>Two id fields and the fixed fields.</summary>
        public const int PayloadBound = 2 * MaximumIdFieldBytes + FixedPayloadBytes;

        public const int ResultBytes = 1 + 1 + 8;

        private const string ProducerDomain = "gkcoop.host-command.quest-task-state.v1\0";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>
        /// Encodes a request. False for an id the ledger would refuse, an undefined
        /// state, or an encoding fault; nothing is produced then.
        /// </summary>
        public static bool TryEncodePayload(
            string npcId,
            string taskId,
            QuestTaskState state,
            ulong expectedTaskRevision,
            out byte[] payload)
        {
            payload = null;
            if (!QuestLedgerText.IsBoundedId(npcId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestLedgerText.IsBoundedId(taskId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestTaskPolicy.IsDefined(state))
                return false;

            if (!TryWriteIdField(npcId, out byte[] npcField) || !TryWriteIdField(taskId, out byte[] taskField))
                return false;

            var bytes = new byte[npcField.Length + taskField.Length + FixedPayloadBytes];
            int position = 0;
            Buffer.BlockCopy(npcField, 0, bytes, position, npcField.Length);
            position += npcField.Length;
            Buffer.BlockCopy(taskField, 0, bytes, position, taskField.Length);
            position += taskField.Length;
            bytes[position++] = (byte)state;
            WriteUInt64(bytes, ref position, expectedTaskRevision);
            payload = bytes;
            return true;
        }

        /// <summary>
        /// Reads a payload or refuses it whole: a field the ledger would refuse, a
        /// short input, a trailing byte, or an undefined state. Whatever this
        /// accepts encodes back to the same bytes.
        /// </summary>
        public static bool TryDecodePayload(
            byte[] payload,
            out string npcId,
            out string taskId,
            out QuestTaskState state,
            out ulong expectedTaskRevision)
        {
            return TryDecode(payload, out npcId, out taskId, out state, out expectedTaskRevision, out int _, out int _);
        }

        /// <summary>
        /// The trigger identity the host expects: the token and the SHA-256 digest
        /// of the producer tuple, which is the domain, the token, a zero byte, the
        /// two id fields exactly as the payload carries them and the state byte.
        /// The expected revision is a parameter of the command, not of its
        /// producer, so a resend under a new revision keeps the same trigger.
        /// </summary>
        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecode(canonicalPayload, out _, out _, out QuestTaskState state, out _,
                    out int npcFieldBytes, out int taskFieldBytes))
                return false;

            int fieldBytes = npcFieldBytes + taskFieldBytes;
            int domainBytes = ProducerDomain.Length;
            var tuple = new byte[domainBytes + Token.Length + 1 + fieldBytes + 1];
            int position = 0;
            for (int index = 0; index < domainBytes; index++)
                tuple[position++] = (byte)ProducerDomain[index];
            for (int index = 0; index < Token.Length; index++)
                tuple[position++] = (byte)Token[index];
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, fieldBytes);
            position += fieldBytes;
            tuple[position] = (byte)state;

            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);

            return ActorOperationTriggerIdentity.TryCreate(Token, digest, out expected, out ActorOperationFailure _);
        }

        /// <summary>The canonical answer: the ledger result, a zero byte and the task revision after the command.</summary>
        public static byte[] DescribeResult(QuestTaskResult answer, ulong taskRevision)
        {
            var bytes = new byte[ResultBytes];
            int position = 0;
            bytes[position++] = (byte)answer;
            bytes[position++] = 0;
            WriteUInt64(bytes, ref position, taskRevision);
            return bytes;
        }

        /// <summary>Reads an answer of exactly <see cref="ResultBytes"/> bytes; any other length is refused.</summary>
        public static bool TryDecodeResult(byte[] result, out byte answer, out ulong taskRevision)
        {
            answer = 0;
            taskRevision = 0UL;
            if (result == null || result.Length != ResultBytes)
                return false;

            int position = 0;
            answer = result[position++];
            position++;
            taskRevision = ReadUInt64(result, ref position);
            return true;
        }

        private static bool TryWriteIdField(string id, out byte[] field)
        {
            field = null;
            int idBytes = StrictUtf8.GetByteCount(id);
            int prefix = idBytes >= 128 ? 2 : 1;
            field = new byte[prefix + idBytes];
            int position = 0;
            if (prefix == 2)
            {
                field[position++] = (byte)((idBytes & 0x7f) | 0x80);
                field[position++] = (byte)(idBytes >> 7);
            }
            else
            {
                field[position++] = (byte)idBytes;
            }

            StrictUtf8.GetBytes(id, 0, id.Length, field, position);
            return true;
        }

        private static bool TryDecode(
            byte[] payload,
            out string npcId,
            out string taskId,
            out QuestTaskState state,
            out ulong expectedTaskRevision,
            out int npcFieldBytes,
            out int taskFieldBytes)
        {
            npcId = null;
            taskId = null;
            state = QuestTaskState.None;
            expectedTaskRevision = 0UL;
            npcFieldBytes = 0;
            taskFieldBytes = 0;
            if (payload == null || payload.Length < 2 + 2 + FixedPayloadBytes || payload.Length > PayloadBound)
                return false;

            if (!TryReadIdField(payload, 0, out npcId, out npcFieldBytes))
                return false;
            if (!TryReadIdField(payload, npcFieldBytes, out taskId, out taskFieldBytes))
                return false;

            int position = npcFieldBytes + taskFieldBytes;
            if (payload.Length != position + FixedPayloadBytes)
                return false;

            var named = (QuestTaskState)payload[position++];
            ulong revision = ReadUInt64(payload, ref position);
            if (!QuestTaskPolicy.IsDefined(named))
                return false;

            state = named;
            expectedTaskRevision = revision;
            return true;
        }

        private static bool TryReadIdField(byte[] payload, int offset, out string id, out int fieldBytes)
        {
            id = null;
            fieldBytes = 0;
            if (offset >= payload.Length)
                return false;

            // A length below 128 takes one byte and any other takes two, so a two-byte
            // prefix whose high part is zero is a second spelling of a short length.
            int length = payload[offset] & 0x7f;
            int prefix = 1;
            if ((payload[offset] & 0x80) != 0)
            {
                if (offset + 1 >= payload.Length || (payload[offset + 1] & 0x80) != 0 || payload[offset + 1] == 0)
                    return false;
                length |= payload[offset + 1] << 7;
                prefix = 2;
            }

            if (length == 0 || length > QuestLifecycleLedger.MaxIdBytes || offset + prefix + length > payload.Length)
                return false;

            try
            {
                id = StrictUtf8.GetString(payload, offset + prefix, length);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            if (!QuestLedgerText.IsBoundedId(id, QuestLifecycleLedger.MaxIdBytes))
                return false;
            fieldBytes = prefix + length;
            return true;
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                buffer[position++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] buffer, ref int position)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)buffer[position++] << shift;
            return value;
        }
    }

    /// <summary>
    /// The host command handler of quest.task-state:v1. A member asks the host to
    /// set one task of one NPC. The host decides against its quest ledger: a
    /// removed NPC is refused, an NPC not yet met is met first (native
    /// SetTaskState meets it through GetOrCreateNPC), a lower rank is ignored, an
    /// equal rank is unchanged, and a rise must expect the stored task revision.
    /// Nothing changes unless the authenticated actor holds heads in the active
    /// session and the heads match the ones the gate authorized.
    /// </summary>
    public sealed class QuestTaskStateCommandHandler : IHostCommandHandler
    {
        private readonly Func<QuestLifecycleLedger> currentQuests;
        private readonly Func<ActorOperationHeadLedger> currentHeads;

        public QuestTaskStateCommandHandler(
            Func<QuestLifecycleLedger> currentQuests,
            Func<ActorOperationHeadLedger> currentHeads)
        {
            this.currentQuests = currentQuests ?? throw new ArgumentNullException(nameof(currentQuests));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
        }

        public string HandlerToken => QuestTaskStateWire.Token;

        public int MaximumPayloadBytes => QuestTaskStateWire.PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return QuestTaskStateWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        /// <summary>
        /// Decides one task update for the authenticated actor. A refusal and a
        /// no-op are deterministic rejections that move no head. An applied update
        /// advances the campaign head once.
        /// </summary>
        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !QuestTaskStateWire.TryDecodePayload(canonicalPayload, out string npcId, out string taskId,
                    out QuestTaskState state, out ulong expectedRevision))
                return null;

            QuestLifecycleLedger quests = currentQuests();
            if (quests == null)
            {
                throw new InvalidOperationException(
                    "The task-state handler has no quest ledger to apply the command to.");
            }

            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.TryGetHeads(
                    context.AuthenticatedActorSteamId,
                    out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
            {
                throw new InvalidOperationException(
                    "The task-state handler has no head ledger, or it does not state the heads the gate authorized.");
            }

            if (campaignRevision == ulong.MaxValue || quests.LedgerRevision >= ulong.MaxValue - 1UL)
                return Reject(context, QuestTaskResult.CapacityExceeded, 0UL);

            var operation = new QuestOperationRef(
                context.AuthenticatedActorSteamId,
                context.SessionEpoch,
                context.OperationId);

            // A removed NPC is a tombstone: a request does not meet it again.
            bool known = quests.TryGetNpc(npcId, out QuestNpcRecord npc);
            if (known && npc.Membership != QuestNpcMembership.Met)
                return Reject(context, QuestTaskResult.UnknownNpc, 0UL);

            // Native SetTaskState meets an unmet NPC first. A new NPC has no task rows, so the
            // rise is decided before the meeting is recorded: an Unknown state changes nothing
            // (no meeting is recorded for it), and a stale expectation is refused.
            bool met = false;
            if (!known)
            {
                if (state == QuestTaskState.Unknown)
                    return Reject(context, QuestTaskResult.Unchanged, 0UL);
                if (expectedRevision != 0UL)
                    return Reject(context, QuestTaskResult.StaleRevision, 0UL);
                if (quests.NpcCount >= QuestLifecycleLedger.MaxNpcs)
                    return Reject(context, QuestTaskResult.CapacityExceeded, 0UL);

                QuestTaskResult meeting = quests.ApplyMembership(
                    npcId, QuestNpcMembership.Met, 0UL, operation, out QuestNpcRecord _);
                if (meeting != QuestTaskResult.Applied)
                    return Reject(context, meeting, 0UL);
                met = true;
            }

            QuestTaskResult answer = quests.ApplyTaskState(
                npcId, taskId, state, expectedRevision, operation, out QuestTaskRecord record);
            if (answer != QuestTaskResult.Applied)
            {
                if (met)
                {
                    throw new InvalidOperationException(
                        "The quest ledger refused the task of an NPC it had just met.");
                }

                return Reject(context, answer, record == null ? 0UL : record.Revision);
            }

            if (!heads.TryAdvance(
                    context,
                    ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision,
                    out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
            {
                throw new InvalidOperationException(
                    "The head ledger refused to advance the campaign head of an applied task update.");
            }

            if (!ActorOperationTerminalResult.TryCreateCommittedCampaignOnly(
                    advancedCampaignRevision,
                    unchangedCharacterRevision,
                    QuestTaskStateWire.DescribeResult(QuestTaskResult.Applied, record.Revision),
                    out ActorOperationTerminalResult committed))
            {
                throw new InvalidOperationException(
                    "A campaign-only commit could not be built from the advanced heads.");
            }

            return committed;
        }

        private static ActorOperationTerminalResult Reject(
            ActorOperationContext context,
            QuestTaskResult answer,
            ulong taskRevision)
        {
            if (!ActorOperationTerminalResult.TryCreateDeterministicRejection(
                    context.ExpectedCampaignRevision,
                    context.ExpectedCharacterRevision,
                    QuestTaskStateWire.DescribeResult(answer, taskRevision),
                    out ActorOperationTerminalResult rejected))
            {
                throw new InvalidOperationException(
                    "A rejection could not be built from the authorized heads.");
            }

            return rejected;
        }
    }

    /// <summary>
    /// The registered form of the task-state route. It delegates every registry
    /// and dispatcher question to the handler, and after a commit it applies the
    /// task on the host once. A refusal or a replay never reaches the effects.
    /// </summary>
    public sealed class QuestTaskStateHostRoute : IHostCommandHandler
    {
        private readonly QuestTaskStateCommandHandler handler;
        private readonly IQuestTaskStateEffects effects;

        public QuestTaskStateHostRoute(QuestTaskStateCommandHandler handler, IQuestTaskStateEffects effects)
        {
            this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
            this.effects = effects ?? throw new ArgumentNullException(nameof(effects));
        }

        public string HandlerToken => handler.HandlerToken;

        public int MaximumPayloadBytes => handler.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => handler.IntentPolicy;

        public HostCommandCustodyClass CustodyClass => handler.CustodyClass;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return handler.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            ActorOperationTerminalResult result = handler.Execute(context, canonicalPayload);
            if (result != null && result.State == ActorOperationReceiptState.Committed &&
                QuestTaskStateWire.TryDecodePayload(canonicalPayload, out string npcId, out string taskId,
                    out QuestTaskState state, out ulong _))
            {
                effects.ApplyCommitted(npcId, taskId, state);
            }

            return result;
        }
    }
}
