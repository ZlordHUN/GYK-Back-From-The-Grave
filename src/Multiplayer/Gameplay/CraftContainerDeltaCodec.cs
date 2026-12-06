using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Craft container delta frame (protocol 66, craft lane, payload family <c>craft-container-delta-record</c>). Subtype 12
    /// is the crafter's request for one craft iteration's change to shared containers; subtype 13 is the host's answer.
    /// Grammar is not authority: the host checks the sender, the job and the containers before it applies anything.
    /// </summary>
    internal sealed class CraftContainerDelta
    {
        public uint Sequence { get; }
        public byte Subtype { get; }
        public ulong OperationId { get; }
        public ushort Iteration { get; }
        public uint LeaseRevision { get; }
        public string CraftId { get; }
        public long UniqueId { get; }
        public string ObjId { get; }
        public string CustomTag { get; }
        public float PosX { get; }
        public float PosY { get; }
        public float PosZ { get; }
        public byte Kind { get; }
        public CraftContainerEntry[] Entries { get; }
        public ulong TargetSteamId { get; }
        public byte Outcome { get; }
        public byte Refusal { get; }

        internal CraftContainerDelta(uint sequence, byte subtype, ulong operationId, ushort iteration, uint leaseRevision,
            string craftId, long uniqueId, string objId, string customTag, float x, float y, float z, byte kind,
            CraftContainerEntry[] entries, ulong targetSteamId, byte outcome, byte refusal)
        {
            if (!CraftContainerDeltaCodec.EnsureWireFieldCoverage())
                throw new InvalidOperationException("Craft container delta record coverage is unavailable.");
            Sequence = sequence; Subtype = subtype; OperationId = operationId; Iteration = iteration;
            LeaseRevision = leaseRevision; CraftId = craftId; UniqueId = uniqueId; ObjId = objId; CustomTag = customTag;
            PosX = x; PosY = y; PosZ = z; Kind = kind; Entries = entries; TargetSteamId = targetSteamId;
            Outcome = outcome; Refusal = refusal;
        }
    }

    /// <summary>
    /// Whole-body validation for the two container delta frames. Each frame carries its own payload version
    /// (<see cref="Version"/>), not the craft payload version. Every list and count is bounded on encode and on decode.
    /// </summary>
    internal static class CraftContainerDeltaCodec
    {
        /// <summary>The frame's own payload version byte (format matrix row craft-container-delta).</summary>
        public const byte Version = 1;
        public const byte SubRequest = 12;
        public const byte SubAnswer = 13;
        public const byte KindConsume = 1;
        public const byte KindProduce = 2;
        public const byte OutcomeApplied = 1;
        public const byte OutcomeRefused = 2;
        public const int MinimumPayloadBytes = 16;
        public const int MaxPayloadBytes = 48 * 1024;
        public const int MaxEntries = CraftContainerDeltaPolicy.MaxEntries;
        public const int MaxCount = CraftContainerDeltaPolicy.MaxCount;
        public const int MaxTextBytes = CraftContainerDeltaPolicy.MaxTextBytes;
        public const int MaxRecipeBytes = 128;
        public const ushort MaxIteration = 9999;
        public const byte MaxRefusal = (byte)CraftContainerRefusal.CountAboveHeld;

        internal static bool EnsureWireFieldCoverage() => CraftMessageWireProtocolVocabulary.EnsureContainerDeltaCoverage();

        internal static bool IsContainerDeltaSubtype(byte subtype) => subtype == SubRequest || subtype == SubAnswer;

        /// <summary>
        /// Encodes the crafter's request. False, with nothing to send, when a bound fails: an empty or oversized list, a
        /// text over its bound, a count outside 1 to <see cref="MaxCount"/>, or an entry that does not name its container.
        /// </summary>
        internal static bool TryEncodeRequest(uint sequence, ulong operationId, ushort iteration, uint leaseRevision,
            string craftId, long uniqueId, string objId, string customTag, float x, float y, float z, byte kind,
            IList<CraftContainerEntry> entries, out byte[] body)
        {
            body = null;
            if (!EnsureWireFieldCoverage() || operationId == 0UL || iteration > MaxIteration || uniqueId <= 0L ||
                !IsRecipeText(craftId) || !IsTextOrEmpty(customTag) || !IsText(objId) || !IsFinite(x, y, z) ||
                (kind != KindConsume && kind != KindProduce) || entries == null || entries.Count < 1 ||
                entries.Count > MaxEntries || !EntriesWellFormed(entries, kind == KindConsume)) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
                {
                    writer.Write(Version); writer.Write(SubRequest); writer.Write(sequence);
                    writer.Write(operationId); writer.Write(iteration); writer.Write(leaseRevision);
                    writer.Write(craftId); writer.Write(uniqueId); writer.Write(objId); writer.Write(customTag);
                    writer.Write(x); writer.Write(y); writer.Write(z); writer.Write(kind);
                    writer.Write((byte)entries.Count);
                    for (int i = 0; i < entries.Count; i++) WriteEntry(writer, entries[i]);
                    writer.Flush();
                    body = stream.ToArray();
                }
                return body.Length <= MaxPayloadBytes;
            }
            catch (Exception) { body = null; return false; }
        }

        /// <summary>Encodes the host's answer for one request. False when a field is outside its domain.</summary>
        internal static bool TryEncodeAnswer(uint sequence, ulong operationId, ushort iteration, ulong targetSteamId,
            byte outcome, byte refusal, out byte[] body)
        {
            body = null;
            if (!EnsureWireFieldCoverage() || operationId == 0UL || iteration > MaxIteration || targetSteamId == 0UL ||
                !IsAnswerDomain(outcome, refusal)) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
                {
                    writer.Write(Version); writer.Write(SubAnswer); writer.Write(sequence);
                    writer.Write(operationId); writer.Write(iteration); writer.Write(targetSteamId);
                    writer.Write(outcome); writer.Write(refusal);
                    writer.Flush();
                    body = stream.ToArray();
                }
                return true;
            }
            catch (Exception) { body = null; return false; }
        }

        /// <summary>Strict decode of one body. False for a short, long, unknown or out-of-bound frame.</summary>
        public static bool TryDecode(byte[] payload, out CraftContainerDelta result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes ||
                payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != Version) return false;
                    byte subtype = reader.ReadByte();
                    if (!IsContainerDeltaSubtype(subtype)) return false;
                    uint sequence = reader.ReadUInt32();
                    ulong operationId = reader.ReadUInt64();
                    ushort iteration = reader.ReadUInt16();
                    uint revision = 0;
                    string craftId = string.Empty, objId = string.Empty, tag = string.Empty;
                    long uniqueId = 0;
                    float x = 0, y = 0, z = 0;
                    byte kind = 0;
                    CraftContainerEntry[] entries = Array.Empty<CraftContainerEntry>();
                    ulong target = 0;
                    byte outcome = 0, refusal = 0;
                    if (subtype == SubRequest)
                    {
                        revision = reader.ReadUInt32();
                        craftId = ReadBoundedText(reader, MaxRecipeBytes);
                        uniqueId = reader.ReadInt64();
                        objId = ReadBoundedText(reader, MaxTextBytes);
                        tag = ReadBoundedText(reader, MaxTextBytes);
                        x = CraftSnapshotCodec.ReadFloat(reader); y = CraftSnapshotCodec.ReadFloat(reader);
                        z = CraftSnapshotCodec.ReadFloat(reader);
                        kind = reader.ReadByte();
                        int count = reader.ReadByte();
                        if (count < 1 || count > MaxEntries) return false;
                        var list = new List<CraftContainerEntry>(count);
                        for (int i = 0; i < count; i++) list.Add(ReadEntry(reader));
                        entries = list.ToArray();
                    }
                    else
                    {
                        target = reader.ReadUInt64();
                        outcome = reader.ReadByte();
                        refusal = reader.ReadByte();
                    }
                    if (stream.Position != stream.Length) return false;
                    if (operationId == 0UL || iteration > MaxIteration) return false;
                    if (subtype == SubRequest)
                    {
                        if (uniqueId <= 0L || !IsRecipeText(craftId) || !IsText(objId) || !IsFinite(x, y, z) ||
                            (kind != KindConsume && kind != KindProduce) ||
                            !EntriesWellFormed(entries, kind == KindConsume)) return false;
                    }
                    else if (target == 0UL || !IsAnswerDomain(outcome, refusal)) return false;
                    result = new CraftContainerDelta(sequence, subtype, operationId, iteration, revision, craftId,
                        uniqueId, objId, tag, x, y, z, kind, entries, target, outcome, refusal);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        internal static bool EntriesWellFormed(IList<CraftContainerEntry> entries, bool consume)
        {
            if (entries == null || entries.Count < 1 || entries.Count > MaxEntries) return false;
            for (int i = 0; i < entries.Count; i++)
            {
                CraftContainerEntry entry = entries[i];
                if (entry.ContainerUniqueId <= 0L || !IsText(entry.ContainerObjId) || !IsText(entry.ItemId) ||
                    entry.Count < 1 || entry.Count > MaxCount || entry.Remove != consume) return false;
            }
            return true;
        }

        private static bool IsAnswerDomain(byte outcome, byte refusal)
        {
            if (outcome == OutcomeApplied) return refusal == 0;
            return outcome == OutcomeRefused && refusal >= 1 && refusal <= MaxRefusal;
        }

        private static void WriteEntry(BinaryWriter writer, CraftContainerEntry entry)
        {
            writer.Write(entry.ContainerUniqueId); writer.Write(entry.ContainerObjId); writer.Write(entry.ItemId);
            writer.Write(entry.Count); writer.Write(entry.Remove ? (byte)1 : (byte)0);
        }

        private static CraftContainerEntry ReadEntry(BinaryReader reader)
        {
            var entry = new CraftContainerEntry();
            entry.ContainerUniqueId = reader.ReadInt64();
            entry.ContainerObjId = ReadBoundedText(reader, MaxTextBytes);
            entry.ItemId = ReadBoundedText(reader, MaxTextBytes);
            entry.Count = reader.ReadInt32();
            byte remove = reader.ReadByte();
            if (remove > 1) throw new InvalidDataException("Craft container entry flag is outside its domain.");
            entry.Remove = remove == 1;
            return entry;
        }

        private static string ReadBoundedText(BinaryReader reader, int maxBytes)
        {
            string value = CraftSnapshotCodec.ReadString(reader);
            if (Encoding.UTF8.GetByteCount(value) > maxBytes)
                throw new InvalidDataException("Craft container text exceeds its bound.");
            return value;
        }

        private static bool IsText(string value) =>
            !string.IsNullOrEmpty(value) && Encoding.UTF8.GetByteCount(value) <= MaxTextBytes;

        private static bool IsTextOrEmpty(string value) =>
            value == null || Encoding.UTF8.GetByteCount(value) <= MaxTextBytes;

        private static bool IsRecipeText(string value) =>
            !string.IsNullOrEmpty(value) && Encoding.UTF8.GetByteCount(value) <= MaxRecipeBytes;

        private static bool IsFinite(float x, float y, float z) =>
            !float.IsNaN(x) && !float.IsInfinity(x) && !float.IsNaN(y) && !float.IsInfinity(y) &&
            !float.IsNaN(z) && !float.IsInfinity(z);
    }
}
