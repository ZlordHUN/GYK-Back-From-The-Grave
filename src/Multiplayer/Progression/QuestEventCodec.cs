using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Detached quest event facts, not proof that native story effects ran.</summary>
    internal sealed class QuestEvent
    {
        public byte Subtype { get; }
        public uint Sequence { get; }
        public string Id { get; }
        public string TaskId { get; }
        public int TaskState { get; }
        public bool Succeeded { get; }

        internal QuestEvent(byte subtype, uint sequence, string id, string taskId, int taskState, bool succeeded)
        {
            Subtype = subtype; Sequence = sequence; Id = id;
            TaskId = taskId; TaskState = taskState; Succeeded = succeeded;
        }
    }

    /// <summary>
    /// Strict legacy version-one event bodies. All five event kinds retain the
    /// same per-origin uint sequence as full snapshots; no second cursor exists.
    /// This codec performs no authority checks, native lookups or application.
    /// </summary>
    internal static class QuestEventCodec
    {
        public const byte Version = 1;
        public const int HeaderBytes = 6;
        public const int MinimumPayloadBytes = HeaderBytes + 2;
        public const int MaxStringBytes = 1024;
        public const int MaxPayloadBytes = HeaderBytes + 2 * (MaxStringBytes + 2) + 1;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool EnsureWireFieldCoverage() =>
            QuestMessageWireVocabulary.EnsureEventCoverage();

        public static bool TryEncode(byte subtype, uint sequence, string id, string taskId,
            int taskState, bool succeeded, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || subtype < 1 || subtype > 5) return false;
            try
            {
                byte[] encodedId = EncodeId(id);
                byte[] encodedTask = subtype == 1 ? EncodeId(taskId) : null;
                if (subtype == 1 && (taskState < 0 || taskState > 2)) return false;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(Version); writer.Write(subtype); writer.Write(sequence);
                    WriteId(writer, encodedId);
                    if (subtype == 1) { WriteId(writer, encodedTask); writer.Write((byte)taskState); }
                    else if (subtype == 5) writer.Write(succeeded);
                    writer.Flush();
                    if (stream.Length > MaxPayloadBytes || !EnsureWireFieldCoverage()) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out QuestEvent result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    if (reader.ReadByte() != Version) return false;
                    byte subtype = reader.ReadByte();
                    if (subtype < 1 || subtype > 5) return false;
                    uint sequence = reader.ReadUInt32();
                    string id = ReadId(reader), taskId = null;
                    int taskState = 0;
                    bool succeeded = false;
                    if (subtype == 1)
                    {
                        taskId = ReadId(reader); taskState = reader.ReadByte();
                        if (taskState > 2) return false;
                    }
                    else if (subtype == 5)
                    {
                        byte value = reader.ReadByte();
                        if (value > 1) return false;
                        succeeded = value == 1;
                    }
                    if (stream.Position != stream.Length) return false;
                    var candidate = new QuestEvent(subtype, sequence, id, taskId, taskState, succeeded);
                    if (!EnsureWireFieldCoverage()) return false;
                    result = candidate;
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        private static byte[] EncodeId(string value)
        {
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("Quest event identity is absent.");
            int length = StrictUtf8.GetByteCount(value);
            if (length > MaxStringBytes) throw new ArgumentException("Quest event identity exceeds its UTF8 bound.");
            return StrictUtf8.GetBytes(value);
        }

        private static void WriteId(BinaryWriter writer, byte[] encoded)
        {
            if (encoded.Length >= 128) writer.Write((byte)((encoded.Length & 0x7f) | 0x80));
            writer.Write((byte)(encoded.Length >= 128 ? encoded.Length >> 7 : encoded.Length));
            writer.Write(encoded);
        }

        private static string ReadId(BinaryReader reader)
        {
            int first = reader.ReadByte(), length = first & 0x7f;
            if ((first & 0x80) != 0)
            {
                int second = reader.ReadByte();
                if ((second & 0x80) != 0 || second == 0) throw new InvalidDataException("Noncanonical quest event identity length.");
                length |= second << 7;
            }
            if (length == 0 || length > MaxStringBytes || reader.BaseStream.Length - reader.BaseStream.Position < length)
                throw new InvalidDataException("Invalid quest event identity length.");
            return StrictUtf8.GetString(reader.ReadBytes(length));
        }
    }
}
