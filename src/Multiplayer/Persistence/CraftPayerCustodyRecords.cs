using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Where one custody record stands.</summary>
    public enum CraftPayerCustodyState : byte
    {
        /// <summary>The craft is still running: the host holds the payer's paid materials for it. A queued entry has not started yet.</summary>
        Held = 1,

        /// <summary>
        /// Someone other than the payer cancelled the craft, and the host has not yet turned the materials into a
        /// refund the payer can receive. The record names the canceller.
        /// </summary>
        RefundOwed = 2,

        /// <summary>
        /// Another player cancelled the craft while its payer was away. The host keeps the payer's documents for the
        /// payer's next bind, where the restore order credits them once. The record names the canceller. No settlement
        /// order is live for it, so it is never reverted to Held (R8) and never retired by the craft's end.
        /// </summary>
        OwedToAway = 3
    }

    /// <summary>The result of running a custody refund's external credit callback.</summary>
    public enum CraftPayerCustodyRefundOutcome : byte
    {
        /// <summary>The refund was applied completely and its record may be retired.</summary>
        Credited = 1,

        /// <summary>The callback refused before applying the credit; the record may return to Held.</summary>
        Refused = 2,

        /// <summary>A native callback interrupted after credit mutation began; preserve the receipt and block checkpoint publication.</summary>
        InterruptedAfterMutation = 3
    }

    public enum CraftPayerCustodyFailure : byte
    {
        None = 0,
        Malformed = 1,
        UnsupportedVersion = 2,
        InvalidChecksum = 3,
        TooManyRecords = 4,
        TooManyBytes = 5,
        NonCanonical = 6,
        InvalidRecord = 7,
        DuplicateCustody = 8
    }

    /// <summary>
    /// What the host keeps of the materials one player paid for a craft that runs at a shared workstation, so that
    /// another player's cancel can send them back to the payer even when the payer's own game no longer holds them.
    /// It is campaign state, not character state: it is held by the host's game, written into the checkpoint's
    /// obligations component and read back when the host opens the campaign. It is an immutable value.
    /// <para>
    /// The start lease and the start id of the craft are deliberately not part of the record. Both belong to one
    /// online session of the host and are zero again after every restore; the host's live store keeps them beside the
    /// record it holds. Items are kept as the item documents the payer's game serialized, byte for byte; this type
    /// checks only that each is bounded, non-empty UTF-8 text, because whether it is a valid item is the host's
    /// admission rule.
    /// </para>
    /// </summary>
    public sealed class CraftPayerCustodyRecord
    {
        public const int MaximumDocuments = 64;
        public const int MaximumDocumentBytes = 15 * 1024;
        public const int MaximumRecordDocumentBytes = 64 * 1024;
        public const int MaximumStationStringBytes = 256;
        public const int MaximumRecipeBytes = 128;
        public const int MaximumAmount = 9999;
        public const int MaximumDurabilityCredit = 100000;

        /// <summary>The durability index that names no document.</summary>
        public const byte NoDurabilityItem = 255;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly byte[][] documents;

        private CraftPayerCustodyRecord(Guid custodyId, ulong payer, CraftPayerCustodyState state, ulong canceller,
            long stationUniqueId, string stationObjectId, string stationTag, float x, float y, float z,
            string recipe, int startAmount, int remainingAmount, int durabilityCredit, byte durabilityIndex,
            byte[][] documents, int totalDocumentBytes)
        {
            CustodyId = custodyId;
            Payer = payer;
            State = state;
            Canceller = canceller;
            StationUniqueId = stationUniqueId;
            StationObjectId = stationObjectId;
            StationTag = stationTag;
            StationX = x;
            StationY = y;
            StationZ = z;
            Recipe = recipe;
            StartAmount = startAmount;
            RemainingAmount = remainingAmount;
            DurabilityCredit = durabilityCredit;
            DurabilityIndex = durabilityIndex;
            this.documents = documents;
            TotalDocumentBytes = totalDocumentBytes;
        }

        /// <summary>Minted by the host; the identity a refund and its receipt are keyed by.</summary>
        public Guid CustodyId { get; }

        /// <summary>
        /// The player whose game paid the materials, or zero when the station holds them (K-Q4): a host-run automatic
        /// or worker craft has no personal payer, so the station is its payer. See <see cref="IsStationHeld"/>.
        /// </summary>
        public ulong Payer { get; }

        /// <summary>True for a station-held record: no player paid, the record is Held and names no canceller.</summary>
        public bool IsStationHeld => Payer == 0UL;

        public CraftPayerCustodyState State { get; }

        /// <summary>The player who cancelled; zero while the record is held, never zero once a refund is owed.</summary>
        public ulong Canceller { get; }

        public long StationUniqueId { get; }
        public string StationObjectId { get; }
        public string StationTag { get; }
        public float StationX { get; }
        public float StationY { get; }
        public float StationZ { get; }
        public string Recipe { get; }

        /// <summary>The amount the craft was started with.</summary>
        public int StartAmount { get; }

        /// <summary>What is still to be made; a record with nothing left is retired, so this is at least one.</summary>
        public int RemainingAmount { get; }

        public int DurabilityCredit { get; }

        /// <summary>The document that is the durability item, or <see cref="NoDurabilityItem"/>.</summary>
        public byte DurabilityIndex { get; }

        public int DocumentCount => documents.Length;
        public int TotalDocumentBytes { get; }

        public int GetDocumentLength(int index) => documents[index].Length;

        /// <summary>A copy of one item document.</summary>
        public byte[] GetDocument(int index) => (byte[])documents[index].Clone();

        /// <summary>
        /// Builds a record, which must satisfy every domain of the stored format: a non-empty custody id, a payer,
        /// a state with the matching canceller, a positive station uid with bounded strict UTF-8 strings and finite
        /// coordinates, a recipe of one to 128 bytes, an amount of one to 9,999 with at most that much remaining,
        /// a bounded durability credit and index, and one to 64 non-empty UTF-8 documents of at most 15,360 bytes
        /// each and 64 KiB together. The caller's documents are copied.
        /// </summary>
        public static bool TryCreate(Guid custodyId, ulong payer, CraftPayerCustodyState state, ulong canceller,
            long stationUniqueId, string stationObjectId, string stationTag, float x, float y, float z,
            string recipe, int startAmount, int remainingAmount, int durabilityCredit, byte durabilityIndex,
            IList<byte[]> documents, out CraftPayerCustodyRecord record)
        {
            record = null;
            // Payer zero is the station itself (K-Q4, station custody): no player paid, so the record is held
            // for the station alone. Only a Held record can be station-held, and it names no canceller.
            if (custodyId == Guid.Empty || stationUniqueId <= 0L) return false;
            if (payer == 0UL && state != CraftPayerCustodyState.Held) return false;
            if (state == CraftPayerCustodyState.Held ? canceller != 0UL
                : (state != CraftPayerCustodyState.RefundOwed && state != CraftPayerCustodyState.OwedToAway) ||
                  canceller == 0UL) return false;
            if (!IsBoundedText(stationObjectId, 0, MaximumStationStringBytes) ||
                !IsBoundedText(stationTag, 0, MaximumStationStringBytes) ||
                !IsBoundedText(recipe, 1, MaximumRecipeBytes)) return false;
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z)) return false;
            if (startAmount < 1 || startAmount > MaximumAmount ||
                remainingAmount < 1 || remainingAmount > startAmount) return false;
            if (durabilityCredit < 0 || durabilityCredit > MaximumDurabilityCredit) return false;
            if (documents == null || documents.Count < 1 || documents.Count > MaximumDocuments) return false;
            if (durabilityIndex != NoDurabilityItem && durabilityIndex >= documents.Count) return false;

            var copy = new byte[documents.Count][];
            int total = 0;
            for (int i = 0; i < copy.Length; i++)
            {
                byte[] document = documents[i];
                if (document == null || document.Length < 1 || document.Length > MaximumDocumentBytes ||
                    !IsStrictUtf8(document)) return false;
                total += document.Length;
                if (total > MaximumRecordDocumentBytes) return false;
                copy[i] = (byte[])document.Clone();
            }
            record = new CraftPayerCustodyRecord(custodyId, payer, state, canceller, stationUniqueId,
                stationObjectId, stationTag, x, y, z, recipe, startAmount, remainingAmount,
                durabilityCredit, durabilityIndex, copy, total);
            return true;
        }

        /// <summary>The same record in another state; the documents are shared, which is safe because they are never mutated.</summary>
        internal CraftPayerCustodyRecord WithState(CraftPayerCustodyState newState, ulong newCanceller) =>
            new CraftPayerCustodyRecord(CustodyId, Payer, newState, newCanceller, StationUniqueId, StationObjectId,
                StationTag, StationX, StationY, StationZ, Recipe, StartAmount, RemainingAmount, DurabilityCredit,
                DurabilityIndex, documents, TotalDocumentBytes);

        /// <summary>The same record with another remaining amount (the caller keeps it between one and the start amount).</summary>
        internal CraftPayerCustodyRecord WithRemaining(int newRemaining) =>
            new CraftPayerCustodyRecord(CustodyId, Payer, State, Canceller, StationUniqueId, StationObjectId,
                StationTag, StationX, StationY, StationZ, Recipe, StartAmount, newRemaining, DurabilityCredit,
                DurabilityIndex, documents, TotalDocumentBytes);

        public bool SameContent(CraftPayerCustodyRecord other)
        {
            if (other == null || other.CustodyId != CustodyId || other.Payer != Payer ||
                other.State != State || other.Canceller != Canceller ||
                other.StationUniqueId != StationUniqueId ||
                !string.Equals(other.StationObjectId, StationObjectId, StringComparison.Ordinal) ||
                !string.Equals(other.StationTag, StationTag, StringComparison.Ordinal) ||
                BitConverter.DoubleToInt64Bits(other.StationX) != BitConverter.DoubleToInt64Bits(StationX) ||
                BitConverter.DoubleToInt64Bits(other.StationY) != BitConverter.DoubleToInt64Bits(StationY) ||
                BitConverter.DoubleToInt64Bits(other.StationZ) != BitConverter.DoubleToInt64Bits(StationZ) ||
                !string.Equals(other.Recipe, Recipe, StringComparison.Ordinal) ||
                other.StartAmount != StartAmount || other.RemainingAmount != RemainingAmount ||
                other.DurabilityCredit != DurabilityCredit || other.DurabilityIndex != DurabilityIndex ||
                other.documents.Length != documents.Length) return false;
            for (int i = 0; i < documents.Length; i++)
                if (!DurableOperationEncoding.BytesEqual(documents[i], other.documents[i])) return false;
            return true;
        }

        internal static bool IsBoundedText(string value, int minimumBytes, int maximumBytes)
        {
            if (value == null) return false;
            try
            {
                int length = StrictUtf8.GetByteCount(value);
                return length >= minimumBytes && length <= maximumBytes;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }

        internal static bool IsStrictUtf8(byte[] bytes)
        {
            try
            {
                StrictUtf8.GetString(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// Every custody record of one campaign, as an immutable set. Records are kept in ascending custody id order (the
    /// big-endian byte order of the id) and no id appears twice. At most <see cref="MaximumRecords"/> records hold
    /// at most <see cref="MaximumTotalDocumentBytes"/> bytes of item documents between them; a set past either bound
    /// is refused, never trimmed, because dropping a record would drop a player's materials.
    /// </summary>
    public sealed class CraftPayerCustodyLedger
    {
        public const int MaximumRecords = 512;
        public const int MaximumTotalDocumentBytes = 4 * 1024 * 1024;

        private readonly CraftPayerCustodyRecord[] records;

        private CraftPayerCustodyLedger(Guid campaignId, CraftPayerCustodyRecord[] records, long totalDocumentBytes)
        {
            CampaignId = campaignId;
            this.records = records;
            TotalDocumentBytes = (int)totalDocumentBytes;
        }

        public Guid CampaignId { get; }
        public int Count => records.Length;
        public bool IsEmpty => records.Length == 0;
        public int TotalDocumentBytes { get; }

        public CraftPayerCustodyRecord GetRecord(int index) => records[index];

        public static CraftPayerCustodyLedger CreateEmpty(Guid campaignId) =>
            new CraftPayerCustodyLedger(campaignId, new CraftPayerCustodyRecord[0], 0L);

        public bool TryGetRecord(Guid custodyId, out CraftPayerCustodyRecord record)
        {
            record = null;
            for (int i = 0; i < records.Length; i++)
            {
                if (records[i].CustodyId != custodyId) continue;
                record = records[i];
                return true;
            }
            return false;
        }

        /// <summary>
        /// Builds a ledger from records in any order: a null entry, a duplicate custody id or a set past a bound is
        /// refused. The caller's list is copied before it is read.
        /// </summary>
        public static bool TryCreate(Guid campaignId, IList<CraftPayerCustodyRecord> source,
            out CraftPayerCustodyLedger ledger, out CraftPayerCustodyFailure failure)
        {
            ledger = null;
            failure = CraftPayerCustodyFailure.InvalidRecord;
            if (campaignId == Guid.Empty || source == null) return false;
            if (source.Count > MaximumRecords)
            {
                failure = CraftPayerCustodyFailure.TooManyRecords;
                return false;
            }
            var sorted = new CraftPayerCustodyRecord[source.Count];
            long documentBytes = 0L;
            for (int i = 0; i < sorted.Length; i++)
            {
                CraftPayerCustodyRecord record = source[i];
                if (record == null) return false;
                documentBytes += record.TotalDocumentBytes;
                sorted[i] = record;
            }
            if (documentBytes > MaximumTotalDocumentBytes)
            {
                failure = CraftPayerCustodyFailure.TooManyBytes;
                return false;
            }
            Array.Sort(sorted, (a, b) => CompareIds(a.CustodyId, b.CustodyId));
            for (int i = 1; i < sorted.Length; i++)
            {
                if (sorted[i - 1].CustodyId != sorted[i].CustodyId) continue;
                failure = CraftPayerCustodyFailure.DuplicateCustody;
                return false;
            }
            ledger = new CraftPayerCustodyLedger(campaignId, sorted, documentBytes);
            failure = CraftPayerCustodyFailure.None;
            return true;
        }

        /// <summary>The same records under another campaign (a fork's world holds the same running crafts).</summary>
        public CraftPayerCustodyLedger WithCampaign(Guid campaignId) =>
            campaignId == CampaignId ? this : new CraftPayerCustodyLedger(campaignId, records, TotalDocumentBytes);

        public bool SameContent(CraftPayerCustodyLedger other)
        {
            if (other == null || other.CampaignId != CampaignId || other.records.Length != records.Length) return false;
            for (int i = 0; i < records.Length; i++)
                if (!records[i].SameContent(other.records[i])) return false;
            return true;
        }

        /// <summary>Order of the ids as they are written: the big-endian text form compares like the bytes do.</summary>
        internal static int CompareIds(Guid left, Guid right) =>
            string.CompareOrdinal(left.ToString("N"), right.ToString("N"));
    }

    /// <summary>
    /// The canonical bytes of a <see cref="CraftPayerCustodyLedger"/> (<c>GKCC</c>): ASCII magic, a version byte, the
    /// campaign GUID (RFC 4122 order), the record count (UInt16), the records in ascending custody id order and a
    /// SHA-256 digest of every preceding byte. A record is the custody id, the payer (UInt64), the state byte, the
    /// canceller (UInt64), the station uid (Int64), the station object id and tag (UInt16 length and UTF-8 bytes
    /// each), the station position (three IEEE singles), the recipe (UInt16 length and UTF-8 bytes), the start and
    /// remaining amounts (UInt16 each), the durability credit (Int32), the durability index (byte), the document
    /// count (byte) and the documents (UInt16 length and bytes each). Decoding is strict: exact length and digest, a
    /// supported version, the count and size bounds, every record domain of <see cref="CraftPayerCustodyRecord"/>,
    /// strictly ascending ids and nothing after the last record. A frame that is not the canonical encoding of its
    /// content is refused, never repaired. It is the fourth section of the obligations bundle written as version 5.
    /// </summary>
    public static class CraftPayerCustodyCodec
    {
        public const byte Version = 1;
        public const int DigestBytes = 32;
        public const int FrameOverhead = 4 + 1 + 16 + 2 + DigestBytes;

        /// <summary>The longest fixed part of a record: its strings at their bounds and its document length words.</summary>
        public const int MaximumRecordOverheadBytes = 16 + 8 + 1 + 8 + 8 + (2 + CraftPayerCustodyRecord.MaximumStationStringBytes) * 2 +
            12 + (2 + CraftPayerCustodyRecord.MaximumRecipeBytes) + 2 + 2 + 4 + 1 + 1 +
            2 * CraftPayerCustodyRecord.MaximumDocuments;

        public const int MaximumEncodedBytes = FrameOverhead +
            CraftPayerCustodyLedger.MaximumRecords * MaximumRecordOverheadBytes +
            CraftPayerCustodyLedger.MaximumTotalDocumentBytes;

        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'C', (byte)'C' };
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>The exact encoded length, or zero when the ledger cannot be encoded.</summary>
        public static int EncodedLength(CraftPayerCustodyLedger ledger)
        {
            if (ledger == null) return 0;
            try
            {
                long length = FrameOverhead;
                for (int i = 0; i < ledger.Count; i++)
                {
                    CraftPayerCustodyRecord record = ledger.GetRecord(i);
                    length += 16 + 8 + 1 + 8 + 8 + 2 + StrictUtf8.GetByteCount(record.StationObjectId) +
                        2 + StrictUtf8.GetByteCount(record.StationTag) + 12 +
                        2 + StrictUtf8.GetByteCount(record.Recipe) + 2 + 2 + 4 + 1 + 1;
                    length += 2L * record.DocumentCount + record.TotalDocumentBytes;
                }
                return length > MaximumEncodedBytes ? 0 : (int)length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public static bool TryEncode(CraftPayerCustodyLedger ledger, out byte[] bytes)
        {
            bytes = null;
            int expected = EncodedLength(ledger);
            if (expected == 0) return false;
            try
            {
                using (var stream = new MemoryStream(expected))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    DurableOperationEncoding.WriteGuid(writer, ledger.CampaignId);
                    writer.Write((ushort)ledger.Count);
                    for (int i = 0; i < ledger.Count; i++) WriteRecord(writer, ledger.GetRecord(i));
                    writer.Flush();
                    byte[] body = stream.ToArray();
                    byte[] digest = DurableOperationEncoding.Sha256(body);
                    bytes = new byte[body.Length + DigestBytes];
                    Buffer.BlockCopy(body, 0, bytes, 0, body.Length);
                    Buffer.BlockCopy(digest, 0, bytes, body.Length, DigestBytes);
                }
                if (bytes.Length != expected)
                {
                    bytes = null;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        public static bool TryDecode(byte[] bytes, out CraftPayerCustodyLedger ledger,
            out CraftPayerCustodyFailure failure)
        {
            ledger = null;
            failure = CraftPayerCustodyFailure.Malformed;
            if (bytes == null || bytes.Length < FrameOverhead || bytes.Length > MaximumEncodedBytes)
            {
                if (bytes != null && bytes.Length > MaximumEncodedBytes)
                    failure = CraftPayerCustodyFailure.TooManyBytes;
                return false;
            }
            byte[] frozen = (byte[])bytes.Clone();
            if (!DigestMatches(frozen))
            {
                failure = CraftPayerCustodyFailure.InvalidChecksum;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    for (int i = 0; i < Magic.Length; i++)
                        if (reader.ReadByte() != Magic[i]) return false;
                    if (reader.ReadByte() != Version)
                    {
                        failure = CraftPayerCustodyFailure.UnsupportedVersion;
                        return false;
                    }
                    Guid campaignId = DurableOperationEncoding.ReadGuid(reader);
                    int count = reader.ReadUInt16();
                    if (count > CraftPayerCustodyLedger.MaximumRecords)
                    {
                        failure = CraftPayerCustodyFailure.TooManyRecords;
                        return false;
                    }
                    var records = new CraftPayerCustodyRecord[count];
                    for (int i = 0; i < records.Length; i++)
                    {
                        if (!TryReadRecord(reader, stream.Length - DigestBytes, out records[i]))
                        {
                            failure = CraftPayerCustodyFailure.InvalidRecord;
                            return false;
                        }
                        if (i > 0 && CraftPayerCustodyLedger.CompareIds(records[i - 1].CustodyId, records[i].CustodyId) >= 0)
                        {
                            failure = CraftPayerCustodyFailure.NonCanonical;
                            return false;
                        }
                    }
                    if (stream.Position != stream.Length - DigestBytes) return false;
                    if (!CraftPayerCustodyLedger.TryCreate(campaignId, records, out ledger, out failure)) return false;
                    if (!TryEncode(ledger, out byte[] canonical) ||
                        !DurableOperationEncoding.BytesEqual(frozen, canonical))
                    {
                        ledger = null;
                        failure = CraftPayerCustodyFailure.NonCanonical;
                        return false;
                    }
                    failure = CraftPayerCustodyFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                ledger = null;
                failure = CraftPayerCustodyFailure.Malformed;
                return false;
            }
        }

        private static void WriteRecord(BinaryWriter writer, CraftPayerCustodyRecord record)
        {
            DurableOperationEncoding.WriteGuid(writer, record.CustodyId);
            writer.Write(record.Payer);
            writer.Write((byte)record.State);
            writer.Write(record.Canceller);
            writer.Write(record.StationUniqueId);
            WriteText(writer, record.StationObjectId);
            WriteText(writer, record.StationTag);
            writer.Write(record.StationX);
            writer.Write(record.StationY);
            writer.Write(record.StationZ);
            WriteText(writer, record.Recipe);
            writer.Write((ushort)record.StartAmount);
            writer.Write((ushort)record.RemainingAmount);
            writer.Write(record.DurabilityCredit);
            writer.Write(record.DurabilityIndex);
            writer.Write((byte)record.DocumentCount);
            for (int i = 0; i < record.DocumentCount; i++)
            {
                writer.Write((ushort)record.GetDocumentLength(i));
                writer.Write(record.GetDocument(i));
            }
        }

        private static bool TryReadRecord(BinaryReader reader, long end, out CraftPayerCustodyRecord record)
        {
            record = null;
            Guid custodyId = DurableOperationEncoding.ReadGuid(reader);
            ulong payer = reader.ReadUInt64();
            CraftPayerCustodyState state = (CraftPayerCustodyState)reader.ReadByte();
            ulong canceller = reader.ReadUInt64();
            long uid = reader.ReadInt64();
            if (!TryReadText(reader, end, CraftPayerCustodyRecord.MaximumStationStringBytes, 0, out string objectId) ||
                !TryReadText(reader, end, CraftPayerCustodyRecord.MaximumStationStringBytes, 0, out string tag))
                return false;
            float x = reader.ReadSingle(), y = reader.ReadSingle(), z = reader.ReadSingle();
            if (!TryReadText(reader, end, CraftPayerCustodyRecord.MaximumRecipeBytes, 1, out string recipe)) return false;
            int startAmount = reader.ReadUInt16();
            int remainingAmount = reader.ReadUInt16();
            int durabilityCredit = reader.ReadInt32();
            byte durabilityIndex = reader.ReadByte();
            int documentCount = reader.ReadByte();
            if (documentCount < 1 || documentCount > CraftPayerCustodyRecord.MaximumDocuments) return false;
            var documents = new byte[documentCount][];
            for (int i = 0; i < documents.Length; i++)
            {
                int length = reader.ReadUInt16();
                if (length < 1 || length > CraftPayerCustodyRecord.MaximumDocumentBytes ||
                    reader.BaseStream.Position + length > end) return false;
                documents[i] = reader.ReadBytes(length);
                if (documents[i].Length != length) return false;
            }
            return CraftPayerCustodyRecord.TryCreate(custodyId, payer, state, canceller, uid, objectId, tag,
                x, y, z, recipe, startAmount, remainingAmount, durabilityCredit, durabilityIndex, documents,
                out record);
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            byte[] bytes = StrictUtf8.GetBytes(value);
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }

        private static bool TryReadText(BinaryReader reader, long end, int maximum, int minimum, out string value)
        {
            value = null;
            int length = reader.ReadUInt16();
            if (length < minimum || length > maximum || reader.BaseStream.Position + length > end) return false;
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) return false;
            value = StrictUtf8.GetString(bytes);
            return true;
        }

        private static bool DigestMatches(byte[] frame)
        {
            int bodyLength = frame.Length - DigestBytes;
            byte[] expected;
            using (SHA256 sha = SHA256.Create()) expected = sha.ComputeHash(frame, 0, bodyLength);
            int difference = 0;
            for (int i = 0; i < DigestBytes; i++) difference |= expected[i] ^ frame[bodyLength + i];
            return difference == 0;
        }
    }

    /// <summary>
    /// Where the next checkpoint's craft custody section comes from while a host runs a campaign. Like the
    /// story-item record, custody has no append chain: it is the host game's own state, read at the cut. The host's
    /// running game registers a reader of its live set here, and the obligations tip then carries that set instead of
    /// the head's. With nothing registered, or another campaign's set, the tip carries the head's own section, exactly
    /// as before. The source returns an immutable value, may return an empty set (every craft ended), and is
    /// registered only after the live set was seeded from the head, so a failed seed can never replace stored custody
    /// with nothing. A source that throws never fails the checkpoint: the head's section is carried.
    /// </summary>
    public static class CraftPayerCustodyTipSource
    {
        private static volatile Func<Guid, CraftPayerCustodyLedger> source;

        /// <summary>Registers the live set source of this process; null removes it.</summary>
        public static void Register(Func<Guid, CraftPayerCustodyLedger> liveSet) => source = liveSet;

        public static bool IsRegistered => source != null;

        /// <summary>The section the tip carries for a head whose own section is <paramref name="head"/>.</summary>
        public static CraftPayerCustodyLedger Merge(CraftPayerCustodyLedger head)
        {
            if (!TryMerge(head, out CraftPayerCustodyLedger merged))
                throw new CraftPayerCustodyCheckpointBlockedException();
            return merged;
        }

        /// <summary>
        /// Reads the section for a checkpoint candidate. A normal unreadable source keeps the previous fallback behavior and
        /// carries the existing head; a custody refund interrupted after player mutation blocks publication instead.
        /// </summary>
        public static bool TryMerge(CraftPayerCustodyLedger head,
            out CraftPayerCustodyLedger merged)
        {
            merged = head;
            Func<Guid, CraftPayerCustodyLedger> read = source;
            if (read == null || head == null) return true;
            try
            {
                CraftPayerCustodyLedger live = read(head.CampaignId);
                if (live != null && live.CampaignId == head.CampaignId)
                    merged = live;
                return true;
            }
            catch (CraftPayerCustodyCheckpointBlockedException)
            {
                merged = null;
                return false;
            }
            catch (Exception)
            {
                // A failing source must not fail the checkpoint: the head's section is carried.
            }
            return true;
        }
    }

    /// <summary>A live custody refund is interrupted after credit mutation began, so publishing a checkpoint is unsafe.</summary>
    internal sealed class CraftPayerCustodyCheckpointBlockedException : InvalidOperationException
    {
        internal CraftPayerCustodyCheckpointBlockedException()
            : base("A craft custody refund is interrupted after credit mutation began.") { }
    }

    /// <summary>
    /// The host's live custody set of one campaign (Phase A WP-6 stage 1: the materials the HOST paid for a craft).
    /// Every change is made under one lock, and <see cref="Snapshot"/> reads under the same lock, so an obligations
    /// tip never sees a change half made. A record moves Held to RefundOwed (a settlement was ordered) and is removed
    /// when its refund is credited, or when its craft has ended; a RefundOwed record whose order never ran goes back
    /// to Held. A set past the ledger's bounds refuses the add, so <see cref="Snapshot"/> cannot fail.
    /// </summary>
    public sealed class CraftPayerCustodyLiveSet
    {
        private readonly object gate = new object();
        private readonly Guid campaignId;
        private readonly List<CraftPayerCustodyRecord> records;
        private readonly HashSet<Guid> refundsInFlight = new HashSet<Guid>();
        private readonly HashSet<Guid> interruptedRefunds = new HashSet<Guid>();
        private long totalDocumentBytes;

        private CraftPayerCustodyLiveSet(Guid campaignId, List<CraftPayerCustodyRecord> records, long totalDocumentBytes)
        {
            this.campaignId = campaignId;
            this.records = records;
            this.totalDocumentBytes = totalDocumentBytes;
        }

        public Guid CampaignId => campaignId;

        public int Count
        {
            get { lock (gate) return records.Count; }
        }

        /// <summary>Builds the set from a seed ledger of the same campaign; a foreign or null seed is refused.</summary>
        public static bool TryCreate(Guid campaignId, CraftPayerCustodyLedger seed, out CraftPayerCustodyLiveSet set)
        {
            set = null;
            if (campaignId == Guid.Empty || seed == null || seed.CampaignId != campaignId) return false;
            var copy = new List<CraftPayerCustodyRecord>(seed.Count);
            for (int i = 0; i < seed.Count; i++) copy.Add(seed.GetRecord(i));
            set = new CraftPayerCustodyLiveSet(campaignId, copy, seed.TotalDocumentBytes);
            return true;
        }

        /// <summary>The records in ascending custody id order, as a copy.</summary>
        public IList<CraftPayerCustodyRecord> Entries()
        {
            lock (gate) return new List<CraftPayerCustodyRecord>(records);
        }

        public bool TryGet(Guid custodyId, out CraftPayerCustodyRecord record)
        {
            lock (gate)
            {
                int index = IndexOf(custodyId);
                record = index < 0 ? null : records[index];
                return index >= 0;
            }
        }

        /// <summary>The record of the craft that runs at this station, if one is held.</summary>
        public bool TryGetByStation(long stationUniqueId, out CraftPayerCustodyRecord record)
        {
            lock (gate)
            {
                for (int i = 0; i < records.Count; i++)
                {
                    if (records[i].StationUniqueId != stationUniqueId) continue;
                    record = records[i];
                    return true;
                }
                record = null;
                return false;
            }
        }

        /// <summary>Adds a Held record. The same id with the same content is already present; a different content is refused.</summary>
        public bool TryAdd(CraftPayerCustodyRecord record)
        {
            if (record == null || record.State != CraftPayerCustodyState.Held) return false;
            lock (gate)
            {
                int index = IndexOf(record.CustodyId);
                if (index >= 0) return records[index].SameContent(record);
                if (records.Count >= CraftPayerCustodyLedger.MaximumRecords ||
                    totalDocumentBytes + record.TotalDocumentBytes > CraftPayerCustodyLedger.MaximumTotalDocumentBytes)
                    return false;
                records.Add(record);
                totalDocumentBytes += record.TotalDocumentBytes;
                return true;
            }
        }

        /// <summary>
        /// Lowers the remaining amount of a held record to what the station still makes. The amount only goes down, and
        /// a value above the current remaining or below one is refused.
        /// </summary>
        public bool TryLowerRemaining(Guid custodyId, int remaining)
        {
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId) || remaining < 1 ||
                    remaining > records[index].RemainingAmount) return false;
                if (remaining == records[index].RemainingAmount) return true;
                records[index] = records[index].WithRemaining(remaining);
                return true;
            }
        }

        /// <summary>Held becomes RefundOwed for this canceller. The same canceller asking again is already true.</summary>
        public bool TryMarkRefundOwed(Guid custodyId, ulong canceller)
        {
            if (canceller == 0UL) return false;
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId)) return false;
                CraftPayerCustodyRecord current = records[index];
                if (current.State == CraftPayerCustodyState.OwedToAway || current.IsStationHeld) return false;
                if (current.State == CraftPayerCustodyState.RefundOwed) return current.Canceller == canceller;
                records[index] = current.WithState(CraftPayerCustodyState.RefundOwed, canceller);
                return true;
            }
        }

        /// <summary>
        /// Held becomes OwedToAway for this canceller, when another player cancelled while the payer was away (note DV).
        /// The record must still be the one the caller judged: Held, of this payer, this station and this recipe, and
        /// the canceller is never the payer. Any other record, or a refused check, changes nothing.
        /// </summary>
        public bool TryMarkOwedToAway(Guid custodyId, ulong canceller, ulong payer, long stationUniqueId, string recipe)
        {
            if (canceller == 0UL || payer == 0UL || canceller == payer) return false;
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId)) return false;
                CraftPayerCustodyRecord current = records[index];
                if (current.State != CraftPayerCustodyState.Held || current.Payer != payer ||
                    current.StationUniqueId != stationUniqueId || !string.Equals(current.Recipe, recipe, StringComparison.Ordinal))
                    return false;
                records[index] = current.WithState(CraftPayerCustodyState.OwedToAway, canceller);
                return true;
            }
        }

        /// <summary>RefundOwed goes back to Held: its order never ran, so nothing was credited.</summary>
        public bool TryRevert(Guid custodyId)
        {
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId) ||
                    records[index].State != CraftPayerCustodyState.RefundOwed) return false;
                records[index] = records[index].WithState(CraftPayerCustodyState.Held, 0UL);
                return true;
            }
        }

        /// <summary>
        /// Credits a RefundOwed record and retires it in one step under the lock: the credit runs first, and the
        /// record is removed only when it reports success. Use <see cref="TryRefundWithOutcome"/> when a callback
        /// can fail after it has started mutating the payer's inventory.
        /// </summary>
        public bool TryRefund(Guid custodyId, Func<CraftPayerCustodyRecord, bool> credit)
        {
            if (credit == null) return false;
            return TryRefundCore(custodyId, record =>
                credit(record) ? CraftPayerCustodyRefundOutcome.Credited :
                    CraftPayerCustodyRefundOutcome.Refused);
        }

        /// <summary>
        /// Runs a refund callback that can distinguish a refusal before mutation from a native callback interruption
        /// after mutation began. The latter keeps the exact RefundOwed record available for recovery and is never
        /// silently returned to Held.
        /// </summary>
        public bool TryRefundWithOutcome(Guid custodyId,
            Func<CraftPayerCustodyRecord, CraftPayerCustodyRefundOutcome> credit)
        {
            if (credit == null) return false;
            return TryRefundCore(custodyId, credit);
        }

        private bool TryRefundCore(Guid custodyId,
            Func<CraftPayerCustodyRecord, CraftPayerCustodyRefundOutcome> credit)
        {
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId) ||
                    records[index].State != CraftPayerCustodyState.RefundOwed) return false;
                CraftPayerCustodyRecord captured = records[index];
                refundsInFlight.Add(custodyId);
                try
                {
                    CraftPayerCustodyRefundOutcome outcome;
                    try { outcome = credit(captured); }
                    catch (Exception) { outcome = CraftPayerCustodyRefundOutcome.Refused; }

                    index = IndexOf(custodyId);
                    if (index < 0 || !ReferenceEquals(records[index], captured))
                        return false;
                    if (outcome == CraftPayerCustodyRefundOutcome.Credited)
                    {
                        Remove(index);
                        return true;
                    }
                    if (outcome == CraftPayerCustodyRefundOutcome.InterruptedAfterMutation)
                        interruptedRefunds.Add(custodyId);
                    else
                        records[index] = captured.WithState(CraftPayerCustodyState.Held, 0UL);
                    return false;
                }
                finally
                {
                    refundsInFlight.Remove(custodyId);
                }
            }
        }

        /// <summary>
        /// Credits a station-held record into the station (K-Q4) and retires it in one step under the lock. The record is
        /// removed only when the credit reports success, so a second call finds nothing and is refused: one refund per
        /// start. A payer's record, or a record that is not Held, is refused and changes nothing. Use
        /// <see cref="TryRefundStationWithOutcome"/> when a callback can fail after it starts mutating shared inventory.
        /// </summary>
        public bool TryRefundStation(Guid custodyId, Func<CraftPayerCustodyRecord, bool> credit)
        {
            if (credit == null) return false;
            return TryRefundStationWithOutcome(custodyId, record =>
                credit(record) ? CraftPayerCustodyRefundOutcome.Credited :
                    CraftPayerCustodyRefundOutcome.Refused);
        }

        /// <summary>
        /// Runs a station-held refund with explicit mutation outcome. An ambiguous mutation keeps the exact Held receipt
        /// in the live set, marks it interrupted, and blocks checkpoint publication so a restart cannot auto-refund it.
        /// </summary>
        public bool TryRefundStationWithOutcome(Guid custodyId,
            Func<CraftPayerCustodyRecord, CraftPayerCustodyRefundOutcome> credit)
        {
            if (credit == null) return false;
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId) ||
                    !records[index].IsStationHeld ||
                    records[index].State != CraftPayerCustodyState.Held) return false;
                CraftPayerCustodyRecord captured = records[index];
                refundsInFlight.Add(custodyId);
                try
                {
                    CraftPayerCustodyRefundOutcome outcome;
                    try { outcome = credit(captured); }
                    catch (Exception) { outcome = CraftPayerCustodyRefundOutcome.Refused; }
                    index = IndexOf(custodyId);
                    if (index < 0 || !ReferenceEquals(records[index], captured)) return false;
                    if (outcome == CraftPayerCustodyRefundOutcome.Credited)
                    {
                        Remove(index);
                        return true;
                    }
                    if (outcome == CraftPayerCustodyRefundOutcome.InterruptedAfterMutation)
                        interruptedRefunds.Add(custodyId);
                    return false;
                }
                finally
                {
                    refundsInFlight.Remove(custodyId);
                }
            }
        }

        /// <summary>
        /// True when a native callback interrupted a custody refund after credit mutation began. Its record is retained as a
        /// recovery receipt; ordinary ticks and new cancellation requests must not release or credit it again.
        /// </summary>
        public bool IsRefundInterrupted(Guid custodyId)
        {
            lock (gate) return interruptedRefunds.Contains(custodyId);
        }

        /// <summary>Removes a record whose craft has ended, or whose refund was credited by its caller.</summary>
        public bool TryRetire(Guid custodyId)
        {
            lock (gate)
            {
                int index = IndexOf(custodyId);
                if (index < 0 || refundsInFlight.Contains(custodyId) || interruptedRefunds.Contains(custodyId)) return false;
                Remove(index);
                return true;
            }
        }

        /// <summary>The set as a ledger for the obligations tip. The bounds were checked on every add.</summary>
        public CraftPayerCustodyLedger Snapshot()
        {
            lock (gate)
            {
                // A same-thread native callback can re-enter this monitor. It must not publish a receipt alongside
                // a partially applied personal or shared-world credit. Other threads wait for the callback to finish
                // before reaching this check.
                if (refundsInFlight.Count > 0 || interruptedRefunds.Count > 0)
                    throw new CraftPayerCustodyCheckpointBlockedException();
                if (!CraftPayerCustodyLedger.TryCreate(campaignId, records, out CraftPayerCustodyLedger ledger,
                        out CraftPayerCustodyFailure failure))
                    throw new InvalidOperationException("The live craft custody set is not encodable: " + failure);
                return ledger;
            }
        }

        private int IndexOf(Guid custodyId)
        {
            for (int i = 0; i < records.Count; i++)
                if (records[i].CustodyId == custodyId) return i;
            return -1;
        }

        private void Remove(int index)
        {
            totalDocumentBytes -= records[index].TotalDocumentBytes;
            records.RemoveAt(index);
        }
    }

    /// <summary>
    /// The pure rules of station custody (K-Q4). A host-run automatic or worker craft that took materials has no
    /// personal payer, so the host keeps its materials as a station-held record (payer zero) until the craft completes
    /// (retired), is cancelled by the host (refunded into the station), is found idle on a loaded station (refunded
    /// once, a reload that lost the craft), or its station is removed (refunded as ground drops). A member never
    /// cancels such a craft. Every rule is false for a payer's record, so member-paid custody (decision CE, S11, R8,
    /// R3) is unchanged.
    /// </summary>
    public static class CraftStationCustody
    {
        /// <summary>
        /// A host start whose materials belong to the station: no personal actor ran it, and it is an automatic recipe
        /// or runs on a linked worker. Dynamic mob crafts are never custody (they are the mob's own lifetime).
        /// </summary>
        public static bool StartRecordApplies(bool personalStart, bool automaticRecipe, bool hasLinkedWorker, bool dynamicMobCraft) =>
            !personalStart && (automaticRecipe || hasLinkedWorker) && !dynamicMobCraft;

        /// <summary>
        /// Whether a completed unit ends the record: the station is still on the record's recipe and the unit is the
        /// last one (the game's own completion lowers the amount after its output is made). Earlier units keep the record,
        /// and the host's tick lowers its remaining amount.
        /// </summary>
        public static bool RetiresOnLastUnit(CraftPayerCustodyRecord record, string runningRecipeId, int craftAmount) =>
            record != null && record.IsStationHeld && record.Recipe == runningRecipeId && craftAmount <= 1;

        /// <summary>
        /// Whether the host's own cancel refunds the record into the station before the game's cancel runs. A member's
        /// cancel never does (the host is the only canceller of a station-held craft).
        /// </summary>
        public static bool RefundsOnHostCancel(CraftPayerCustodyRecord record, bool isHost, string runningRecipeId) =>
            record != null && record.IsStationHeld && isHost && record.Recipe == runningRecipeId;

        /// <summary>
        /// Whether a loaded station that no longer runs the record's recipe refunds it. An unloaded station keeps it: the
        /// station's state is unknown until it loads again.
        /// </summary>
        public static bool RefundsWhenIdle(CraftPayerCustodyRecord record, bool stationLoaded, bool stationRunsRecipe) =>
            record != null && record.IsStationHeld && stationLoaded && !stationRunsRecipe;

        /// <summary>
        /// Whether a settlement request from this canceller may be judged for a station-held record. Only the host cancels a
        /// station-held craft; a request from any other player is refused and never reaches the station.
        /// </summary>
        public static bool AdmitsCanceller(CraftPayerCustodyRecord record, ulong canceller, ulong hostSteamId) =>
            record == null || !record.IsStationHeld || canceller == hostSteamId;

        /// <summary>
        /// Whether a station's destruction refunds its record. Only a removal does: the game's own removal of a station
        /// (build-mode removal, <c>WorldGameObject.is_removing</c>) ends the station and its materials are not in the save
        /// any more. Every other destruction (a floor redraw, a save repair, a remote apply, a scripted replace) leaves the
        /// station in the native save, so its record stays and its materials are not refunded twice.
        /// </summary>
        public static bool RefundsOnDestroy(CraftPayerCustodyRecord record, bool isRemoval) =>
            record != null && record.IsStationHeld && isRemoval;
    }

    /// <summary>
    /// The process's registration of the host's live custody set. <see cref="Bind"/> is called only with a seed that
    /// was read from the admitted head, so the source is registered only after a successful seed; an unbound process
    /// registers nothing and the tip carries the head's section, as before.
    /// </summary>
    public static class CraftPayerCustodyLiveRegistry
    {
        private static readonly object gate = new object();
        private static CraftPayerCustodyLiveSet live;

        /// <summary>The live set of the bound campaign, or null.</summary>
        public static CraftPayerCustodyLiveSet Current
        {
            get { lock (gate) return live; }
        }

        /// <summary>Seeds and registers the set of a campaign. A refused seed leaves the previous registration as it was.</summary>
        public static bool Bind(Guid campaignId, CraftPayerCustodyLedger seed)
        {
            if (!CraftPayerCustodyLiveSet.TryCreate(campaignId, seed, out CraftPayerCustodyLiveSet set)) return false;
            lock (gate)
            {
                live = set;
                CraftPayerCustodyTipSource.Register(id => id == campaignId ? set.Snapshot() : null);
            }
            return true;
        }

        /// <summary>Unregisters the source and drops the live set. Used on unbind and on a change of game.</summary>
        public static void Unbind()
        {
            lock (gate)
            {
                live = null;
                CraftPayerCustodyTipSource.Register(null);
            }
        }
    }
}
