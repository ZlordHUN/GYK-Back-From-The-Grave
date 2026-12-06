using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Detached legacy craft event. Grammar is not lease authority or an applied receipt.</summary>
    internal sealed class CraftEvent
    {
        private readonly CraftSync.CraftStateEntry finalState;
        public uint Sequence { get; }
        public byte Subtype { get; }
        public uint RequestId { get; }
        public ulong TargetSteamId { get; }
        public uint LeaseRevision { get; }
        public bool Granted { get; }
        public string Reason { get; }
        public string CraftId { get; }
        public bool IsWorkContinuation { get; }
        public long UniqueId { get; }
        public string ObjId { get; }
        public string CustomTag { get; }
        public float PosX { get; }
        public float PosY { get; }
        public float PosZ { get; }
        public byte Intent { get; }
        /// <summary>Protocol 66 claim tail: the host checkpoint revision the documents were taken under (0 = none).</summary>
        public uint CheckpointRevision { get; }
        /// <summary>Protocol 66 claim tail: the index of the durability document (255 = none).</summary>
        public byte DurabilityIndex { get; }
        /// <summary>Protocol 66 claim tail: the craft amount of the start (1 to 9999), carried with or without documents.</summary>
        public ushort ClaimAmount { get; }
        /// <summary>The client-minted operation id of a start (claim tail) or of the job a completion finishes (0 = none).</summary>
        public ulong OperationId { get; }
        /// <summary>Phase B STORY-03 (B4): the iteration of the operation this completion finishes (1 to 9999; 0 for other subtypes).</summary>
        public ushort Iteration { get; }
        /// <summary>Protocol 66 claim tail: canonical item documents of the materials the start took.</summary>
        public byte[][] Documents { get; }

        internal CraftEvent(uint sequence, byte subtype, uint requestId, ulong targetSteamId,
            uint leaseRevision, bool granted, string reason, string craftId, bool continuation,
            long uniqueId, string objId, string customTag, float x, float y, float z,
            CraftSync.CraftStateEntry finalState, byte intent, uint checkpointRevision, byte durabilityIndex,
            ushort claimAmount, ulong operationId, byte[][] documents, ushort iteration = 0)
        {
            if (!CraftEventCodec.EnsureWireFieldCoverage() ||
                (subtype == 1 && !CraftSnapshot.EnsureRecordTypeCoverage()))
                throw new InvalidOperationException("Craft event record coverage is unavailable.");
            Sequence = sequence; Subtype = subtype; RequestId = requestId; TargetSteamId = targetSteamId;
            LeaseRevision = leaseRevision; Granted = granted; Reason = reason; CraftId = craftId;
            IsWorkContinuation = continuation; UniqueId = uniqueId; ObjId = objId; CustomTag = customTag;
            PosX = x; PosY = y; PosZ = z; Intent = intent;
            CheckpointRevision = checkpointRevision; DurabilityIndex = durabilityIndex; ClaimAmount = claimAmount;
            OperationId = operationId;
            Iteration = iteration;
            Documents = CraftEventCodec.CopyDocuments(documents);
            this.finalState = finalState == null ? null : CraftSnapshot.CloneEntry(finalState);
        }

        public CraftSync.CraftStateEntry CopyFinalState() =>
            CraftEventCodec.EnsureWireFieldCoverage() &&
            (Subtype != 1 || CraftSnapshot.EnsureRecordTypeCoverage())
                ? finalState == null ? null : CraftSnapshot.CloneEntry(finalState)
                : null;
    }

    /// <summary>
    /// Whole-body validation for all five existing v4 event grammars, including
    /// completion's optional station state. Values retain their legacy domains;
    /// sender, target, lease and native-definition policy belongs to the adapter.
    /// Phase A (A13e): the lease request ends with one intent byte, 0 for work or a
    /// start and 1 for a cancel, so the host can tell a cancel from other work.
    /// </summary>
    internal static class CraftEventCodec
    {
        public const int MinimumPayloadBytes = 29;
        public const int MaxPayloadBytes = CraftSnapshotCodec.MaxLivePayloadBytes;

        // Protocol 66 claim tail (subtype 2). At most 64 documents, each 1 to 15360 bytes, 64 KiB in all.
        public const int MaxClaimDocuments = 64;
        public const int MaxClaimDocumentBytes = 15360;
        public const int MaxClaimTotalBytes = 64 * 1024;
        public const int MaxClaimAmount = 9999;
        // Phase B STORY-03 (B4): a completion names its iteration of its start, 1 to the largest craft amount.
        public const ushort MaxCompletionIteration = 9999;
        public const byte NoDurabilityIndex = 255;
        internal static readonly byte[][] NoDocuments = new byte[0][];
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() => CraftMessageWireProtocolVocabulary.EnsureEventCoverage();

        // The tail's shape. The amount is always 1 to 9999. No documents iff no revision, and then the index is 255.
        // With documents the index is 255 (the recipe spends no durability) or names a document below the count.
        // A continuation carries no documents.
        internal static bool IsClaimTailShape(uint revision, int index, int amount, int count, bool continuation)
        {
            if (count < 0 || count > MaxClaimDocuments || index < 0 || index > NoDurabilityIndex) return false;
            if (amount < 1 || amount > MaxClaimAmount) return false;
            if ((count == 0) != (revision == 0U)) return false;
            if (count == 0) return index == NoDurabilityIndex;
            return !continuation && (index == NoDurabilityIndex || index < count);
        }

        // A completion's iteration is 1 to the largest craft amount. Zero names no iteration and is refused.
        internal static bool IsCompletionIterationShape(ushort iteration) =>
            iteration >= 1 && iteration <= MaxCompletionIteration;

        // A completion of a lease (a nonzero revision) names its operation. A revision-zero completion may name none (H5).
        internal static bool IsCompletionOperationShape(uint revision, ulong operationId) =>
            revision == 0U || operationId != 0UL;

        // The operation id of a start (Phase B STORY-03, B3). A continuation names no start, so it carries 0. A start
        // with documents (a nonzero revision) always names its id. A revision-zero start may carry 0: an untouched
        // station, decision H5.
        internal static bool IsClaimOperationShape(uint revision, ulong operationId, bool continuation) =>
            continuation ? operationId == 0UL : revision == 0U || operationId != 0UL;

        internal static bool AreClaimDocumentsWithinBounds(byte[][] documents)
        {
            if (documents == null || documents.Length > MaxClaimDocuments) return false;
            long total = 0;
            for (int i = 0; i < documents.Length; i++)
            {
                byte[] bytes = documents[i];
                if (bytes == null || bytes.Length < 1 || bytes.Length > MaxClaimDocumentBytes) return false;
                total += bytes.Length;
                if (total > MaxClaimTotalBytes) return false;
            }
            return true;
        }

        internal static byte[][] CopyDocuments(byte[][] documents)
        {
            if (documents == null || documents.Length == 0) return NoDocuments;
            var copy = new byte[documents.Length][];
            for (int i = 0; i < documents.Length; i++) copy[i] = (byte[])documents[i].Clone();
            return copy;
        }

        private static bool IsStrictUtf8(byte[] bytes)
        {
            try { StrictUtf8.GetString(bytes); return true; }
            catch (DecoderFallbackException) { return false; }
        }

        /// <summary>Reads the protocol 66 claim tail after the continuation flag; the frame's exact end is checked by the caller.</summary>
        internal static bool ReadClaimTail(BinaryReader reader, bool continuation,
            out uint checkpointRevision, out byte durabilityIndex, out ushort claimAmount, out ulong operationId, out byte[][] documents)
        {
            checkpointRevision = 0U; durabilityIndex = NoDurabilityIndex; claimAmount = 1; operationId = 0UL; documents = NoDocuments;
            try
            {
                uint revision = reader.ReadUInt32();
                byte index = reader.ReadByte();
                ushort amount = reader.ReadUInt16();
                ulong identity = reader.ReadUInt64();
                int count = reader.ReadByte();
                if (count > MaxClaimDocuments || !IsClaimTailShape(revision, index, amount, count, continuation) ||
                    !IsClaimOperationShape(revision, identity, continuation)) return false;
                var list = new byte[count][];
                long total = 0;
                for (int i = 0; i < count; i++)
                {
                    int length = reader.ReadUInt16();
                    if (length < 1 || length > MaxClaimDocumentBytes) return false;
                    total += length;
                    if (total > MaxClaimTotalBytes) return false;
                    byte[] bytes = reader.ReadBytes(length);
                    if (bytes.Length != length || !IsStrictUtf8(bytes)) return false;
                    list[i] = bytes;
                }
                checkpointRevision = revision; durabilityIndex = index; claimAmount = amount; operationId = identity; documents = list;
                return true;
            }
            catch (Exception)
            {
                checkpointRevision = 0U; durabilityIndex = NoDurabilityIndex; claimAmount = 1; operationId = 0UL; documents = NoDocuments;
                return false;
            }
        }

        /// <summary>Writes the claim tail. The shape and bounds are checked first, so a frame it writes is one the reader accepts.</summary>
        internal static void WriteClaimTail(BinaryWriter writer, uint checkpointRevision, byte durabilityIndex, ushort claimAmount,
            ulong operationId, byte[][] documents)
        {
            byte[][] tail = documents ?? NoDocuments;
            if (!IsClaimTailShape(checkpointRevision, durabilityIndex, claimAmount, tail.Length, false) ||
                !IsClaimOperationShape(checkpointRevision, operationId, false) || !AreClaimDocumentsWithinBounds(tail))
                throw new InvalidOperationException("Craft claim tail is outside its bounds.");
            writer.Write(checkpointRevision);
            writer.Write(durabilityIndex);
            writer.Write(claimAmount);
            writer.Write(operationId);
            writer.Write((byte)tail.Length);
            for (int i = 0; i < tail.Length; i++)
            {
                writer.Write((ushort)tail[i].Length);
                writer.Write(tail[i]);
            }
        }

        public static bool TryDecode(byte[] payload, out CraftEvent result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != CraftSnapshotCodec.PayloadVersion) return false;
                    byte subtype = reader.ReadByte();
                    if (subtype < 1 || subtype > 5) return false;
                    if (subtype == 1 && !CraftSnapshot.EnsureRecordTypeCoverage()) return false;
                    uint sequence = reader.ReadUInt32();
                    uint request = 0, revision = 0;
                    ulong target = 0;
                    long uniqueId;
                    string objId = "", tag = "", craftId = "", reason = "";
                    float x = 0, y = 0, z = 0;
                    bool granted = false, continuation = false;
                    byte intent = 0;
                    CraftSync.CraftStateEntry final = null;
                    uint checkpointRevision = 0U;
                    byte durabilityIndex = NoDurabilityIndex;
                    ushort claimAmount = 1;
                    ulong operationId = 0UL;
                    ushort iteration = 0;
                    byte[][] documents = NoDocuments;
                    if (subtype == 5)
                    {
                        target = reader.ReadUInt64(); request = reader.ReadUInt32();
                        uniqueId = reader.ReadInt64(); revision = reader.ReadUInt32();
                        granted = CraftSnapshotCodec.ReadBool(reader); reason = CraftSnapshotCodec.ReadString(reader);
                    }
                    else
                    {
                        if (subtype == 1)
                        { craftId = CraftSnapshotCodec.ReadString(reader); revision = reader.ReadUInt32(); }
                        if (subtype == 4) request = reader.ReadUInt32();
                        uniqueId = reader.ReadInt64();
                        objId = CraftSnapshotCodec.ReadString(reader); tag = CraftSnapshotCodec.ReadString(reader);
                        x = CraftSnapshotCodec.ReadFloat(reader); y = CraftSnapshotCodec.ReadFloat(reader);
                        z = CraftSnapshotCodec.ReadFloat(reader);
                        if (subtype == 1)
                        {
                            operationId = reader.ReadUInt64();
                            iteration = reader.ReadUInt16();
                            if (!IsCompletionIterationShape(iteration) || !IsCompletionOperationShape(revision, operationId)) return false;
                            if (CraftSnapshotCodec.ReadBool(reader)) final = CraftSnapshotCodec.ReadEntry(reader);
                        }
                        else craftId = CraftSnapshotCodec.ReadString(reader);
                        if (subtype == 2) continuation = CraftSnapshotCodec.ReadBool(reader);
                        if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;
                        if (subtype == 4) { intent = reader.ReadByte(); if (intent > 1) return false; }
                    }
                    if (stream.Position != stream.Length) return false;
                    result = new CraftEvent(sequence, subtype, request, target, revision, granted, reason,
                        craftId, continuation, uniqueId, objId, tag, x, y, z, final, intent,
                        checkpointRevision, durabilityIndex, claimAmount, operationId, documents, iteration);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }
    }
}
