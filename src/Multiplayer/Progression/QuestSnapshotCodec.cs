using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed class QuestTaskSnapshot
    {
        public string Id { get; }
        // Native KnownNPC.TaskState.State: Visible=0, Complete=1, Unknown=2.
        public int State { get; }
        public QuestTaskSnapshot(string id, int state) { Id = id; State = state; }
    }

    internal sealed class QuestNpcSnapshot
    {
        public string NpcId { get; }
        public IList<QuestTaskSnapshot> Tasks { get; }
        public QuestNpcSnapshot(string npcId, IList<QuestTaskSnapshot> tasks)
        {
            NpcId = npcId;
            Tasks = QuestSnapshot.Freeze(tasks, QuestSnapshotCodec.MaxTasksPerNpc);
        }
    }

    internal sealed class QuestActiveSnapshot
    {
        public string QuestId { get; }
        // Native QuestState.State: Failed=-1 (wire FF), InProgress=0, Succeeded=1.
        public int State { get; }
        public long StartTime { get; }
        public QuestActiveSnapshot(string questId, int state, long startTime)
        { QuestId = questId; State = state; StartTime = startTime; }
    }

    /// <summary>Detached full quest data. This does not authenticate a sender or apply native story effects.</summary>
    internal sealed class QuestSnapshot
    {
        public uint Sequence { get; }
        public IList<QuestNpcSnapshot> Npcs { get; }
        public IList<QuestActiveSnapshot> ActiveQuests { get; }
        public IList<string> SucceededQuests { get; }
        public IList<string> FailedQuests { get; }
        public IList<string> ExecutedQuests { get; }

        internal QuestSnapshot(uint sequence, IList<QuestNpcSnapshot> npcs,
            IList<QuestActiveSnapshot> active, IList<string> succeeded, IList<string> failed, IList<string> executed)
        {
            Sequence = sequence;
            Npcs = Freeze(npcs, QuestSnapshotCodec.MaxNpcs);
            ActiveQuests = Freeze(active, QuestSnapshotCodec.MaxActiveQuests);
            SucceededQuests = Freeze(succeeded, QuestSnapshotCodec.MaxStringsPerList);
            FailedQuests = Freeze(failed, QuestSnapshotCodec.MaxStringsPerList);
            ExecutedQuests = Freeze(executed, QuestSnapshotCodec.MaxStringsPerList);
        }

        internal static IList<T> Freeze<T>(IList<T> source, int maximum)
        {
            if (source == null) return null;
            int count = source.Count;
            if (count < 0 || count > maximum) throw new ArgumentException("Quest collection exceeds its full-snapshot bound.");
            var copy = new T[count];
            for (int index = 0; index < count; index++) copy[index] = source[index];
            return new ReadOnlyCollection<T>(copy);
        }
    }

    /// <summary>
    /// Strict, bounded full QuestSync version-one payload. Keeps the existing
    /// BinaryWriter string/count layout, native enum bytes and sequence-zero
    /// semantics. No Steam, Unity, native lookup, mutation or merge occurs here.
    /// </summary>
    internal static class QuestSnapshotCodec
    {
        public const byte Version = 1;
        public const byte FullSnapshotSubtype = 0;
        public const int HeaderBytes = 6;
        public const int MinimumPayloadBytes = HeaderBytes + 5 * sizeof(ushort);
        public const int MaxPayloadBytes = 512 * 1024;
        public const int MaxNpcs = 256;
        public const int MaxTasksPerNpc = 128;
        public const int MaxActiveQuests = 256;
        public const int MaxStringsPerList = 4096;
        public const int MaxStringBytes = 1024;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() => QuestSnapshotWireVocabulary.EnsureAllCoverage();

        public static bool TryCreate(uint sequence, IList<QuestNpcSnapshot> npcs,
            IList<QuestActiveSnapshot> active, IList<string> succeeded, IList<string> failed, IList<string> executed,
            out QuestSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage()) return false;
            try
            {
                var candidate = new QuestSnapshot(sequence, npcs, active, succeeded, failed, executed);
                Validate(candidate);
                if (!EnsureWireFieldCoverage()) return false;
                snapshot = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        public static bool TryEncode(QuestSnapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage()) return false;
            try
            {
                int size = Validate(snapshot);
                using (var stream = new MemoryStream(size))
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(Version); writer.Write(FullSnapshotSubtype); writer.Write(snapshot.Sequence);
                    writer.Write((ushort)snapshot.Npcs.Count);
                    foreach (QuestNpcSnapshot npc in snapshot.Npcs)
                    {
                        WriteString(writer, npc.NpcId); writer.Write((ushort)npc.Tasks.Count);
                        foreach (QuestTaskSnapshot task in npc.Tasks)
                        { WriteString(writer, task.Id); writer.Write((byte)task.State); }
                    }
                    writer.Write((ushort)snapshot.ActiveQuests.Count);
                    foreach (QuestActiveSnapshot quest in snapshot.ActiveQuests)
                    { WriteString(writer, quest.QuestId); writer.Write(unchecked((byte)quest.State)); writer.Write(quest.StartTime); }
                    WriteStrings(writer, snapshot.SucceededQuests);
                    WriteStrings(writer, snapshot.FailedQuests);
                    WriteStrings(writer, snapshot.ExecutedQuests);
                    writer.Flush();
                    if (stream.Length != size || !EnsureWireFieldCoverage()) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out QuestSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage() || payload == null ||
                payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    if (reader.ReadByte() != Version || reader.ReadByte() != FullSnapshotSubtype) return false;
                    uint sequence = reader.ReadUInt32();
                    int count = ReadCount(reader, MaxNpcs);
                    var npcs = new List<QuestNpcSnapshot>(count);
                    for (int index = 0; index < count; index++)
                    {
                        string id = ReadString(reader);
                        int tasksCount = ReadCount(reader, MaxTasksPerNpc);
                        var tasks = new List<QuestTaskSnapshot>(tasksCount);
                        for (int task = 0; task < tasksCount; task++)
                            tasks.Add(new QuestTaskSnapshot(ReadString(reader), reader.ReadByte()));
                        npcs.Add(new QuestNpcSnapshot(id, tasks));
                    }
                    count = ReadCount(reader, MaxActiveQuests);
                    var active = new List<QuestActiveSnapshot>(count);
                    for (int index = 0; index < count; index++)
                    {
                        string id = ReadString(reader);
                        byte state = reader.ReadByte();
                        active.Add(new QuestActiveSnapshot(id, state == byte.MaxValue ? -1 : state, reader.ReadInt64()));
                    }
                    IList<string> succeeded = ReadStrings(reader), failed = ReadStrings(reader), executed = ReadStrings(reader);
                    if (stream.Position != stream.Length) return false;
                    if (!TryCreate(sequence, npcs, active, succeeded, failed, executed, out var candidate) ||
                        !EnsureWireFieldCoverage()) return false;
                    snapshot = candidate;
                    return true;
                }
            }
            catch (Exception) { snapshot = null; return false; }
        }

        public static string ContentFingerprint(QuestSnapshot snapshot)
        {
            if (!TryEncode(snapshot, out byte[] payload)) return null;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(payload, HeaderBytes, payload.Length - HeaderBytes);
                var result = new StringBuilder(digest.Length * 2);
                foreach (byte value in digest) result.Append(value.ToString("x2"));
                return result.ToString();
            }
        }

        private static int Validate(QuestSnapshot snapshot)
        {
            if (!EnsureWireFieldCoverage()) throw new ArgumentException("Quest snapshot wire-field coverage is unavailable.");
            if (snapshot == null) throw new ArgumentException("Quest snapshot is absent.");
            int size = MinimumPayloadBytes;
            ValidateCount(snapshot.Npcs, MaxNpcs);
            var npcIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (QuestNpcSnapshot npc in snapshot.Npcs)
            {
                if (npc == null) throw new ArgumentException("Quest NPC is absent.");
                AddString(ref size, npc.NpcId, npcIds); AddSize(ref size, sizeof(ushort));
                ValidateCount(npc.Tasks, MaxTasksPerNpc);
                var taskIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (QuestTaskSnapshot task in npc.Tasks)
                {
                    if (task == null || task.State < 0 || task.State > 2) throw new ArgumentException("Invalid native task state.");
                    AddString(ref size, task.Id, taskIds); AddSize(ref size, sizeof(byte));
                }
            }
            ValidateCount(snapshot.ActiveQuests, MaxActiveQuests);
            var questIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (QuestActiveSnapshot quest in snapshot.ActiveQuests)
            {
                if (quest == null || quest.State < -1 || quest.State > 1) throw new ArgumentException("Invalid native quest state.");
                AddString(ref size, quest.QuestId, questIds); AddSize(ref size, sizeof(byte) + sizeof(long));
            }
            // Native terminal merge is success-wins. Overlap between these lists
            // is meaningful and is not an invalid duplicate within either list.
            ValidateStrings(ref size, snapshot.SucceededQuests);
            ValidateStrings(ref size, snapshot.FailedQuests);
            ValidateStrings(ref size, snapshot.ExecutedQuests);
            return size;
        }

        private static void ValidateCount<T>(IList<T> list, int maximum)
        {
            if (list == null || list.Count > maximum) throw new ArgumentException("Invalid quest collection size.");
        }

        private static void ValidateStrings(ref int size, IList<string> values)
        {
            ValidateCount(values, MaxStringsPerList);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (string value in values) AddString(ref size, value, ids);
        }

        private static void AddString(ref int size, string value, HashSet<string> ids)
        {
            if (string.IsNullOrEmpty(value) || !ids.Add(value)) throw new ArgumentException("Quest identity is absent or repeated.");
            int bytes = StrictUtf8.GetByteCount(value);
            if (bytes > MaxStringBytes) throw new ArgumentException("Quest identity exceeds its UTF8 bound.");
            AddSize(ref size, bytes + (bytes < 128 ? 1 : 2));
        }

        private static void AddSize(ref int size, int amount)
        {
            size = checked(size + amount);
            if (size > MaxPayloadBytes) throw new ArgumentException("Quest snapshot exceeds its byte bound.");
        }

        private static int ReadCount(BinaryReader reader, int maximum)
        {
            int count = reader.ReadUInt16();
            if (count > maximum) throw new InvalidDataException("Quest collection exceeds its count bound.");
            return count;
        }

        private static IList<string> ReadStrings(BinaryReader reader)
        {
            int count = ReadCount(reader, MaxStringsPerList);
            var values = new List<string>(count);
            for (int index = 0; index < count; index++) values.Add(ReadString(reader));
            return values;
        }

        private static string ReadString(BinaryReader reader)
        {
            int first = reader.ReadByte(), length = first & 0x7f;
            if ((first & 0x80) != 0)
            {
                int second = reader.ReadByte();
                if ((second & 0x80) != 0 || second == 0) throw new InvalidDataException("Noncanonical quest string length.");
                length |= second << 7;
            }
            if (length == 0 || length > MaxStringBytes || reader.BaseStream.Length - reader.BaseStream.Position < length)
                throw new InvalidDataException("Invalid quest string byte length.");
            return StrictUtf8.GetString(reader.ReadBytes(length));
        }

        private static void WriteStrings(BinaryWriter writer, IList<string> values)
        {
            writer.Write((ushort)values.Count);
            foreach (string value in values) WriteString(writer, value);
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            byte[] bytes = StrictUtf8.GetBytes(value);
            if (bytes.Length >= 128) writer.Write((byte)((bytes.Length & 0x7f) | 0x80));
            writer.Write((byte)(bytes.Length >= 128 ? bytes.Length >> 7 : bytes.Length));
            writer.Write(bytes);
        }
    }
}
