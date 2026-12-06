using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Detached craft settlement frame (Phase A, A13e). The four frames carry the payer's materials back
    /// to the payer when another player cancels a craft someone else paid for: the canceller's request,
    /// the host's order to the payer, the payer's result and the host's verdict. Grammar is not lease
    /// authority, an applied order or a credit.
    /// </summary>
    internal sealed class CraftSettlement
    {
        public uint Sequence { get; }
        public byte Subtype { get; }
        public uint RequestId { get; }
        public uint OrderId { get; }
        public ulong TargetSteamId { get; }
        public ulong RequesterSteamId { get; }
        public long UniqueId { get; }
        public string ObjId { get; }
        public string CustomTag { get; }
        public float PosX { get; }
        public float PosY { get; }
        public float PosZ { get; }
        public string CraftId { get; }
        public int Amount { get; }
        public uint LeaseRevision { get; }
        public byte Flags { get; }
        public byte Outcome { get; }
        public byte Credited { get; }
        public byte Overflow { get; }
        public ulong RefundOpId { get; }
        /// <summary>Phase B STORY-03 (B5): the operation of the job the order or the result names (0 = none known).</summary>
        public ulong OperationId { get; }
        public string Reason { get; }
        /// <summary>Protocol 66 order tail: the payer's custody record id; all zero means no record.</summary>
        public Guid CustodyId { get; }
        /// <summary>Protocol 66 restore tail: the record's durability document index (255 for none) and its credit.</summary>
        public byte DurabilityIndex { get; }
        public int DurabilityCredit { get; }
        /// <summary>Protocol 66 restore tail: the record's item documents, null for every other subtype.</summary>
        public byte[][] Documents { get; }

        internal CraftSettlement(uint sequence, byte subtype, uint requestId, uint orderId, ulong targetSteamId,
            ulong requesterSteamId, long uniqueId, string objId, string customTag, float x, float y, float z,
            string craftId, int amount, uint leaseRevision, byte flags, byte outcome, byte credited, byte overflow,
            ulong refundOpId, string reason, Guid custodyId, byte durabilityIndex = CraftSettlementCodec.RestoreNoDurabilityItem,
            int durabilityCredit = 0, byte[][] documents = null, ulong operationId = 0UL)
        {
            DurabilityIndex = durabilityIndex; DurabilityCredit = durabilityCredit; OperationId = operationId;
            Documents = documents;
            if (!CraftSettlementCodec.EnsureWireFieldCoverage())
                throw new InvalidOperationException("Craft settlement record coverage is unavailable.");
            Sequence = sequence; Subtype = subtype; RequestId = requestId; OrderId = orderId;
            TargetSteamId = targetSteamId; RequesterSteamId = requesterSteamId; UniqueId = uniqueId;
            ObjId = objId; CustomTag = customTag; PosX = x; PosY = y; PosZ = z;
            CraftId = craftId; Amount = amount; LeaseRevision = leaseRevision; Flags = flags;
            Outcome = outcome; Credited = credited; Overflow = overflow; RefundOpId = refundOpId; Reason = reason; CustodyId = custodyId;
        }
    }

    /// <summary>
    /// Whole-body validation for the four settlement frames (subtypes 6 to 9 of the v4 craft lane). The five
    /// older event grammars are not touched. Values keep the domains below; sender, target, lease, job and
    /// native-definition policy belongs to the adapter, and the lane's direction, admission and rate rows to
    /// <see cref="CraftSettlementLanePolicy"/>.
    /// </summary>
    internal static class CraftSettlementCodec
    {
        public const byte SubRequest = 6;
        public const byte SubOrder = 7;
        public const byte SubResult = 8;
        public const byte SubVerdict = 9;
        // WP-6 stage 2 (iv): the restore order (the order plus the record's documents, for a payer whose game restarted) and the
        // host's retire notice (prunes the payer's marker). Both are host-to-payer frames.
        public const byte SubRestore = 10;
        public const byte SubRetire = 11;
        // The restore frame's bound: the settlement bound plus the claim tail's document bytes (64 KiB). Only that subtype takes it.
        public const int MaxRestorePayloadBytes = MaxPayloadBytes + RestoreMaximumTotalBytes;
        // The claim tail's bounds, held here so that the wire suites that link this codec need no record file. The record's own
        // constants are the source; CraftRestoreRetireTests asserts that the two sets are equal.
        internal const int RestoreMaximumDocuments = 64;
        internal const int RestoreMaximumDocumentBytes = 15 * 1024;
        internal const int RestoreMaximumTotalBytes = 64 * 1024;
        internal const int RestoreMaximumDurabilityCredit = 100000;
        internal const byte RestoreNoDurabilityItem = 255;

        public const int MinimumPayloadBytes = 32;
        public const int MaxPayloadBytes = 1280;
        public const int MaxStationStringBytes = 256;
        public const int MaxRecipeBytes = 128;
        public const int MaxReasonBytes = 64;
        public const int MaxAmount = 9999;
        public const int MaxCredited = 64;

        /// <summary>The one defined request flag: the canceller's action is the delete of the running gratitude entry.</summary>
        public const byte FlagReturnsGratitude = 1;

        // Result outcomes: what the payer's game did with the order.
        public const byte ResultSettled = 1;
        public const byte ResultAlreadySettled = 2;
        public const byte ResultNoRecord = 3;
        public const byte ResultOtherJob = 4;
        public const byte ResultBusy = 5;
        public const byte ResultNotLoaded = 6;
        public const byte ResultExpired = 7;
        public const byte ResultFailed = 8;

        // Verdict outcomes: what the host tells the canceller.
        public const byte VerdictProceed = 1;
        public const byte VerdictPayerUnknown = 2;
        public const byte VerdictPayerAway = 3;
        public const byte VerdictPayerIsRequester = 4;
        public const byte VerdictDeclinedNoRecord = 5;
        public const byte VerdictDeclinedOtherJob = 6;
        public const byte VerdictDeclinedBusy = 7;
        public const byte VerdictDeclinedNotLoaded = 8;
        public const byte VerdictDeclinedExpired = 9;
        public const byte VerdictDeclinedFailed = 10;
        public const byte VerdictInUse = 11;
        public const byte VerdictStateChanged = 12;
        public const byte VerdictTimeout = 13;
        public const byte VerdictRate = 14;

        // Where the part of the refund that did not fit the payer's inventory went (Result.Overflow).
        public const byte OverflowNone = 0;
        public const byte OverflowStorage = 1;
        public const byte OverflowDropped = 2;
        public const byte OverflowBoth = 3;

        internal static bool EnsureWireFieldCoverage() => CraftMessageWireProtocolVocabulary.EnsureSettlementCoverage();

        internal static bool IsSettlementSubtype(byte subtype) => subtype >= SubRequest && subtype <= SubRetire;

        // The bound of a whole frame: the restore frame alone takes the document bytes.
        private static int PayloadLimit(byte[] payload) =>
            payload != null && payload.Length > 1 && payload[1] == SubRestore ? MaxRestorePayloadBytes : MaxPayloadBytes;

        /// <summary>
        /// Writes the restore tail: the durability index and credit, then the record's documents under the claim tail's bounds.
        /// False, with nothing the caller may send, when a bound fails.
        /// </summary>
        internal static bool TryWriteRestoreTail(BinaryWriter writer, byte durabilityIndex, int durabilityCredit,
            IList<byte[]> documents)
        {
            if (documents == null || documents.Count < 1 || documents.Count > RestoreMaximumDocuments ||
                durabilityCredit < 0 || durabilityCredit > RestoreMaximumDurabilityCredit ||
                (durabilityIndex != RestoreNoDurabilityItem && durabilityIndex >= documents.Count)) return false;
            int total = 0;
            foreach (byte[] document in documents)
            {
                if (document == null || document.Length < 1 || document.Length > RestoreMaximumDocumentBytes)
                    return false;
                total += document.Length;
                if (total > RestoreMaximumTotalBytes) return false;
            }
            writer.Write(durabilityIndex);
            writer.Write(durabilityCredit);
            writer.Write((byte)documents.Count);
            foreach (byte[] document in documents)
            {
                writer.Write((ushort)document.Length);
                writer.Write(document);
            }
            return true;
        }

        // The strict reader of the restore tail. Every shape outside the claim tail's bounds throws, and TryDecode refuses the frame.
        internal static void ReadRestoreTail(BinaryReader reader, out byte durabilityIndex, out int durabilityCredit,
            out List<byte[]> documents)
        {
            durabilityIndex = reader.ReadByte();
            durabilityCredit = reader.ReadInt32();
            int count = reader.ReadByte();
            if (count < 1 || count > RestoreMaximumDocuments ||
                durabilityCredit < 0 || durabilityCredit > RestoreMaximumDurabilityCredit ||
                (durabilityIndex != RestoreNoDurabilityItem && durabilityIndex >= count))
                throw new InvalidDataException("Craft restore tail is outside its bounds.");
            documents = new List<byte[]>(count);
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                int length = reader.ReadUInt16();
                if (length < 1 || length > RestoreMaximumDocumentBytes)
                    throw new InvalidDataException("Craft restore document is outside its bounds.");
                total += length;
                if (total > RestoreMaximumTotalBytes)
                    throw new InvalidDataException("Craft restore documents exceed their bound.");
                byte[] document = reader.ReadBytes(length);
                if (document.Length != length) throw new InvalidDataException("Craft restore document is truncated.");
                documents.Add(document);
            }
        }

        // The order's 16-byte custody id. The byte order is DurableOperationEncoding.WriteGuid's (DurableOperationRecords.cs);
        // all zero means no record. Local so that every suite that links this codec compiles it alone.
        internal static void WriteOrderCustodyId(BinaryWriter writer, Guid custodyId)
        {
            byte[] bytes = custodyId.ToByteArray();
            writer.Write(bytes[3]); writer.Write(bytes[2]); writer.Write(bytes[1]); writer.Write(bytes[0]);
            writer.Write(bytes[5]); writer.Write(bytes[4]); writer.Write(bytes[7]); writer.Write(bytes[6]);
            for (int i = 8; i < 16; i++) writer.Write(bytes[i]);
        }

        internal static Guid ReadOrderCustodyId(BinaryReader reader)
        {
            byte[] bytes = new byte[16];
            bytes[3] = reader.ReadByte(); bytes[2] = reader.ReadByte(); bytes[1] = reader.ReadByte(); bytes[0] = reader.ReadByte();
            bytes[5] = reader.ReadByte(); bytes[4] = reader.ReadByte(); bytes[7] = reader.ReadByte(); bytes[6] = reader.ReadByte();
            for (int i = 8; i < 16; i++) bytes[i] = reader.ReadByte();
            return new Guid(bytes);
        }

        public static bool TryDecode(byte[] payload, out CraftSettlement result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes ||
                payload.Length > PayloadLimit(payload)) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != CraftSnapshotCodec.PayloadVersion) return false;
                    byte subtype = reader.ReadByte();
                    if (!IsSettlementSubtype(subtype)) return false;
                    uint sequence = reader.ReadUInt32();
                    uint request = 0, order = 0, revision = 0;
                    ulong target = 0, requester = 0, refundOpId = 0;
                    long uniqueId;
                    string objId = "", tag = "", craftId = "", reason = "";
                    float x = 0, y = 0, z = 0;
                    int amount = 0;
                    byte flags = 0, outcome = 0, credited = 0, overflow = 0;
                    ulong operationId = 0UL;
                    Guid custody = Guid.Empty;
                    byte durabilityIndex = RestoreNoDurabilityItem;
                    int durabilityCredit = 0;
                    List<byte[]> documents = null;
                    if (subtype == SubVerdict)
                    {
                        target = reader.ReadUInt64(); request = reader.ReadUInt32();
                        uniqueId = reader.ReadInt64(); outcome = reader.ReadByte();
                        revision = reader.ReadUInt32(); reason = ReadString(reader, MaxReasonBytes);
                    }
                    else if (subtype == SubResult)
                    {
                        order = reader.ReadUInt32(); uniqueId = reader.ReadInt64();
                        revision = reader.ReadUInt32(); outcome = reader.ReadByte();
                        credited = reader.ReadByte(); overflow = reader.ReadByte(); refundOpId = reader.ReadUInt64();
                        operationId = reader.ReadUInt64();
                    }
                    else if (subtype == SubRetire)
                    {
                        target = reader.ReadUInt64(); uniqueId = reader.ReadInt64();
                        custody = ReadOrderCustodyId(reader);
                    }
                    else
                    {
                        bool orderShaped = subtype == SubOrder || subtype == SubRestore;
                        if (orderShaped)
                        { target = reader.ReadUInt64(); order = reader.ReadUInt32(); }
                        else request = reader.ReadUInt32();
                        uniqueId = reader.ReadInt64();
                        objId = ReadString(reader, MaxStationStringBytes); tag = ReadString(reader, MaxStationStringBytes);
                        x = CraftSnapshotCodec.ReadFloat(reader); y = CraftSnapshotCodec.ReadFloat(reader);
                        z = CraftSnapshotCodec.ReadFloat(reader);
                        craftId = ReadString(reader, MaxRecipeBytes); amount = reader.ReadInt32();
                        if (orderShaped)
                        { revision = reader.ReadUInt32(); requester = reader.ReadUInt64(); }
                        flags = reader.ReadByte();
                        // Operation identity (protocol 66): a request names the operation the canceller saw on the station, after
                        // its flags. Zero means the canceller does not know it; the host refuses such a request.
                        if (subtype == SubRequest) operationId = reader.ReadUInt64();
                        // Phase B STORY-03 (B5): an order and a restore name the operation of their job, before the custody id.
                        if (orderShaped) operationId = reader.ReadUInt64();
                        if (orderShaped) custody = ReadOrderCustodyId(reader);
                        if (subtype == SubRestore) ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);
                    }
                    if (stream.Position != stream.Length) return false;
                    // A restore or a retire names a record, so its id is nonzero. An order keeps zero for no record.
                    if ((subtype == SubRestore || subtype == SubRetire) && custody == Guid.Empty) return false;
                    if (!IsValid(subtype, request, order, target, requester, uniqueId, craftId, amount, revision,
                            flags, outcome, credited, overflow, reason)) return false;
                    result = new CraftSettlement(sequence, subtype, request, order, target, requester, uniqueId,
                        objId, tag, x, y, z, craftId, amount, revision, flags, outcome, credited, overflow,
                        refundOpId, reason, custody, durabilityIndex, durabilityCredit, documents?.ToArray(), operationId);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        // The value domains of one frame. A zero id, a revision of zero or the tombstone, an undefined flag or
        // outcome, or a payer that is its own canceller is not a frame any peer sends.
        private static bool IsValid(byte subtype, uint request, uint order, ulong target, ulong requester,
            long uniqueId, string craftId, int amount, uint revision, byte flags, byte outcome, byte credited,
            byte overflow, string reason)
        {
            if (uniqueId <= 0L) return false;
            if (subtype == SubRequest || subtype == SubOrder || subtype == SubRestore)
            {
                if (string.IsNullOrEmpty(craftId) || amount < 1 || amount > MaxAmount ||
                    (flags & ~FlagReturnsGratitude) != 0) return false;
            }
            switch (subtype)
            {
                case SubRequest:
                    return request != 0U;
                case SubOrder:
                case SubRestore:
                    return order != 0U && target != 0UL && requester != 0UL && requester != target &&
                        revision != 0U && revision != uint.MaxValue;
                case SubRetire:
                    return target != 0UL;
                case SubResult:
                    return order != 0U && revision != 0U && revision != uint.MaxValue &&
                        outcome >= ResultSettled && outcome <= ResultFailed && credited <= MaxCredited &&
                        overflow <= OverflowBoth;
                default:
                    return target != 0UL && request != 0U && outcome >= VerdictProceed && outcome <= VerdictRate &&
                        (outcome == VerdictProceed ? revision != 0U && revision != uint.MaxValue : revision == 0U);
            }
        }

        // The same strict, canonical string the other craft grammars read, with the tighter bound of this lane.
        private static string ReadString(BinaryReader reader, int maxBytes)
        {
            string value = CraftSnapshotCodec.ReadString(reader);
            if (System.Text.Encoding.UTF8.GetByteCount(value) > maxBytes)
                throw new InvalidDataException("Craft settlement string exceeds its bound.");
            return value;
        }
    }
}
