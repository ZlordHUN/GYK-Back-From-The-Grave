using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Detached navigation event facts, not native application or authority evidence.</summary>
    internal sealed class ZoneNavEvent
    {
        public byte Subtype { get; }
        public uint Sequence { get; }
        public string Id { get; }
        public bool Enabled { get; }
        public int LockParam { get; }
        public byte EventType { get; }
        public string Music { get; }

        internal static bool EnsureRecordTypeCoverage() =>
            Ownership.ZoneNavWireProtocolVocabulary.EnsureEventCoverage();

        internal ZoneNavEvent(byte subtype, uint sequence, string id, bool enabled,
            int lockParam, byte eventType, string music)
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("ZoneNav event record coverage is unavailable.");
            Subtype = subtype; Sequence = sequence; Id = id; Enabled = enabled;
            LockParam = lockParam; EventType = eventType; Music = music;
        }
    }

    /// <summary>
    /// Version-three event bodies, sharing their sole per-origin uint sequence
    /// with full snapshots. Empty discovery IDs are representable native values;
    /// GDZone event names and member GD point request tags must be nonempty.
    /// Subtype 6 is a member's GD point change request to the host (kind 1: a
    /// story Flow change, any state; kind 2: a camp change, enable only).
    /// </summary>
    internal static class ZoneNavEventCodec
    {
        public const byte Version = 3;
        public const byte SubGDPointRequestKind = 1, SubGDPointRequestCampKind = 2;
        public const int HeaderBytes = 6;
        public const int MinimumPayloadBytes = HeaderBytes + 1;
        public const int MaxStringBytes = 1024;
        public const int MaxPayloadBytes = HeaderBytes + 2 * (MaxStringBytes + 2) + 1;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() => ZoneNavEvent.EnsureRecordTypeCoverage();

        // Used only to retain a successful local discovery while wire schema
        // admission is unavailable. This bounded grammar check has no record
        // or session side effects; actual send remains guarded by TryEncode.
        internal static bool IsValidDiscoveryId(string value)
        {
            if (value == null) return false;
            try { return StrictUtf8.GetByteCount(value) <= MaxStringBytes; }
            catch (Exception) { return false; }
        }

        public static bool TryEncode(byte subtype, uint sequence, string id, bool enabled,
            int lockParam, byte eventType, string music, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || subtype < 1 || subtype > 6) return false;
            try
            {
                byte[] encodedId = subtype == 4 ? null : EncodeString(id, subtype != 5 && subtype != 6);
                byte[] encodedMusic = subtype == 5 ? EncodeString(music, true) : null;
                if (subtype == 5 && eventType > 1) return false;
                if (subtype == 6 && !IsGDPointRequestKind(eventType, enabled)) return false;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(Version); writer.Write(subtype); writer.Write(sequence);
                    if (subtype != 4) WriteString(writer, encodedId);
                    if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6) writer.Write(enabled);
                    if (subtype == 6) writer.Write(eventType);
                    if (subtype == 4) writer.Write(lockParam);
                    if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }
                    writer.Flush();
                    if (stream.Length > MaxPayloadBytes) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out ZoneNavEvent result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null ||
                payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    if (reader.ReadByte() != Version) return false;
                    byte subtype = reader.ReadByte();
                    if (subtype < 1 || subtype > 6) return false;
                    uint sequence = reader.ReadUInt32();
                    string id = subtype == 4 ? null : ReadString(reader, subtype != 5 && subtype != 6), music = null;
                    bool enabled = false;
                    int lockParam = 0;
                    byte eventType = 0;
                    if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6)
                    {
                        byte value = reader.ReadByte();
                        if (value > 1) return false;
                        enabled = value == 1;
                    }
                    if (subtype == 6)
                    {
                        eventType = reader.ReadByte();
                        if (!IsGDPointRequestKind(eventType, enabled)) return false;
                    }
                    if (subtype == 4) lockParam = reader.ReadInt32();
                    if (subtype == 5)
                    {
                        eventType = reader.ReadByte();
                        if (eventType > 1) return false;
                        music = ReadString(reader, true);
                    }
                    if (stream.Position != stream.Length) return false;
                    result = new ZoneNavEvent(subtype, sequence, id, enabled, lockParam, eventType, music);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        // Only a story change may set or clear a point; the camp helper only enables one.
        internal static bool IsGDPointRequestKind(byte kind, bool enabled) =>
            kind == SubGDPointRequestKind || (kind == SubGDPointRequestCampKind && enabled);

        private static byte[] EncodeString(string value, bool allowEmpty)
        {
            if (value == null || (!allowEmpty && value.Length == 0))
                throw new ArgumentException("Navigation event string is absent.");
            int length = StrictUtf8.GetByteCount(value);
            if (length > MaxStringBytes) throw new ArgumentException("Navigation event string exceeds its UTF8 bound.");
            return StrictUtf8.GetBytes(value);
        }

        private static void WriteString(BinaryWriter writer, byte[] encoded)
        {
            if (encoded.Length >= 128) writer.Write((byte)((encoded.Length & 0x7f) | 0x80));
            writer.Write((byte)(encoded.Length >= 128 ? encoded.Length >> 7 : encoded.Length));
            writer.Write(encoded);
        }

        private static string ReadString(BinaryReader reader, bool allowEmpty)
        {
            int first = reader.ReadByte(), length = first & 0x7f;
            if ((first & 0x80) != 0)
            {
                int second = reader.ReadByte();
                if ((second & 0x80) != 0 || second == 0)
                    throw new InvalidDataException("Noncanonical navigation event string length.");
                length |= second << 7;
            }
            if ((!allowEmpty && length == 0) || length > MaxStringBytes ||
                reader.BaseStream.Length - reader.BaseStream.Position < length)
                throw new InvalidDataException("Invalid navigation event string length.");
            return StrictUtf8.GetString(reader.ReadBytes(length));
        }
    }
}
