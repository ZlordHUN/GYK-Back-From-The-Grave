using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Why a member's machine-local state was refused or could not be stored.</summary>
    internal enum MemberLocalStateFailure : byte
    {
        None = 0,
        Unbound = 1,
        InvalidIdentity = 2,
        InvalidWatermark = 3,
        TooManyPartialDays = 4,
        InvalidPartialDays = 5,
        InvalidReceipt = 6,
        DuplicateReceipt = 7,
        ReceiptsFull = 8,
        InvalidFish = 9,
        DuplicateFish = 10,
        FishFull = 11,
        Malformed = 12,
        UnsupportedVersion = 13,
        ChecksumMismatch = 14,
        NonCanonical = 15,
        StorageFailure = 16,
        AwardFull = 17,
        InvalidAward = 18,
        DuplicateAward = 19,
        /// <summary>The file on disk was written by another version of the mod. It is kept as it is and never written.</summary>
        NewerFormat = 20,
        InvalidKillOutcome = 21,
        DuplicateKillOutcome = 22,
        KillOutcomesFull = 23
    }

    /// <summary>
    /// Phase D d-drop3. A member's applied award of one granted claim: written before the award is applied, and kept until
    /// the host answers that the collect is settled. Its identity is the drop and the attempt. P2A-S30: it also names the
    /// host session (the session epoch) it was written in. Drop ids and attempts restart with a new host session, so a
    /// receipt of another session must never be matched against a claim of this one: only a receipt of the current epoch
    /// is visible to the member's claim code. An epoch of zero is a receipt of a build that did not stamp it.
    /// </summary>
    internal readonly struct MemberAppliedAwardEntry
    {
        public MemberAppliedAwardEntry(string dropId, ulong attempt, string itemId, int value, ulong sessionEpoch = 0UL)
        {
            DropId = dropId;
            Attempt = attempt;
            ItemId = itemId;
            Value = value;
            SessionEpoch = sessionEpoch;
        }

        public string DropId { get; }
        public ulong Attempt { get; }
        public string ItemId { get; }
        public int Value { get; }
        public ulong SessionEpoch { get; }

        // Attempt zero is an award offered at a session bind: the host's reservation row carries no attempt.
        public bool IsWellFormed => MemberLocalStateCodec.IsIdText(DropId) && MemberLocalStateCodec.IsIdText(ItemId) &&
            Value > 0;
    }

    /// <summary>
    /// One death receipt a member has stated and not yet seen answered (CB). It holds the same fields as the
    /// wire payload, so a resend after a restart is byte-identical. Its identity is the victim, the death number
    /// and the nonce.
    /// </summary>
    internal readonly struct MemberDeathReceiptEntry
    {
        public MemberDeathReceiptEntry(ulong victimSteamId, uint deathNumber, ulong nonce,
            int penaltyRed, int penaltyGreen, int penaltyBlue, int restoredHp)
        {
            VictimSteamId = victimSteamId;
            DeathNumber = deathNumber;
            Nonce = nonce;
            PenaltyRed = penaltyRed;
            PenaltyGreen = penaltyGreen;
            PenaltyBlue = penaltyBlue;
            RestoredHp = restoredHp;
        }

        public ulong VictimSteamId { get; }
        public uint DeathNumber { get; }
        public ulong Nonce { get; }
        public int PenaltyRed { get; }
        public int PenaltyGreen { get; }
        public int PenaltyBlue { get; }
        public int RestoredHp { get; }

        public bool SameIdentity(MemberDeathReceiptEntry other) =>
            VictimSteamId == other.VictimSteamId && DeathNumber == other.DeathNumber && Nonce == other.Nonce;

        public bool IsWellFormed =>
            VictimSteamId != 0UL && DeathNumber >= 1U && DeathNumber <= int.MaxValue && Nonce != 0UL &&
            PenaltyRed >= 0 && PenaltyGreen >= 0 && PenaltyBlue >= 0 && RestoredHp >= 0;
    }

    /// <summary>One pending fish outcome: the native catch's fish and its craft ID, not yet confirmed by the host.</summary>
    internal readonly struct MemberFishOutcomeEntry
    {
        public MemberFishOutcomeEntry(string fishId, string craftId)
        {
            FishId = fishId;
            CraftId = craftId;
        }

        public string FishId { get; }
        public string CraftId { get; }
    }

    /// <summary>
    /// The content of one member store, as the codec reads and writes it. The store owns one of these per bound
    /// campaign and local player. It is copied before each change, so a failed write leaves the old content.
    /// </summary>
    internal sealed class MemberLocalStateRecord
    {
        public Guid CampaignId = Guid.Empty;
        public ulong LocalSteamId;
        public int Watermark;
        public readonly List<int> PartialDays = new List<int>();
        public readonly List<MemberDeathReceiptEntry> Receipts = new List<MemberDeathReceiptEntry>();
        public ulong FishHostSteamId;
        public readonly List<MemberFishOutcomeEntry> Fish = new List<MemberFishOutcomeEntry>();
        public readonly List<MemberAppliedAwardEntry> Awards = new List<MemberAppliedAwardEntry>();

        public MemberLocalStateRecord Clone()
        {
            var copy = new MemberLocalStateRecord
            {
                CampaignId = CampaignId, LocalSteamId = LocalSteamId, Watermark = Watermark,
                FishHostSteamId = FishHostSteamId
            };
            copy.PartialDays.AddRange(PartialDays);
            copy.Receipts.AddRange(Receipts);
            copy.Fish.AddRange(Fish);
            copy.Awards.AddRange(Awards);
            return copy;
        }
    }

    /// <summary>
    /// The exact byte form of a member's machine-local store (decision CE, CB, CM). Magic "GKMS", a one-byte format
    /// version, the campaign ID, the local Steam ID, the applied-day watermark and its partial days, the death
    /// receipts, the fish host and the pending fish outcomes, the applied awards, then an FNV-1a checksum of everything
    /// before it. Integers are little endian. Decoding is strict: a bad magic, version, checksum, range, duplicate or
    /// non-canonical frame is refused, never repaired.
    /// </summary>
    internal static class MemberLocalStateCodec
    {
        /// <summary>The format version of this store. It is separate from the campaign save and the profile.</summary>
        // Phase D d-drop3: version 2 adds the applied-award list after the fish. P2A-S30: version 3 gives each award the
        // session epoch it was written in. Versions 2 and 1 are still read from this version's filename. A missing
        // version-3 file may migrate only the durable lanes from the exact version-2 filename; its unstamped awards are
        // omitted and the old file is left untouched.
        internal const byte FormatVersion = 3;
        internal const byte PreviousFormatVersion = 2;
        internal const byte FirstFormatVersion = 1;
        // P2A-S30: 64 receipts (the size of the kill table and of the host's session ledger), up from 16, so a member that
        // keeps its receipts until the host settles them is not stopped by a few unsettled pickups.
        internal const int MaximumAwards = 64;

        internal const int MaximumPartialDays = 8;
        internal const int MaximumReceipts = 8;
        internal const int MaximumFish = 64;
        internal const int MaximumIdBytes = 64;
        internal const int ReceiptBytes = 36;

        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'M', (byte)'S' };
        private const uint ChecksumOffset = 2166136261u;
        private const uint ChecksumPrime = 16777619u;

        internal static bool TryEncode(MemberLocalStateRecord record, out byte[] bytes) =>
            TryEncodeAs(record, FormatVersion, out bytes);

        internal static bool TryEncodeAs(MemberLocalStateRecord record, byte version, out byte[] bytes)
        {
            bytes = null;
            if (record == null || !IsRecordCanonical(record)) return false;
            if (version != FirstFormatVersion && version != PreviousFormatVersion && version != FormatVersion) return false;
            if (version == FirstFormatVersion && record.Awards.Count != 0) return false;
            if (version == PreviousFormatVersion)
                foreach (MemberAppliedAwardEntry award in record.Awards)
                    if (award.SessionEpoch != 0UL) return false;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(version);
                writer.Write(record.CampaignId.ToByteArray());
                writer.Write(record.LocalSteamId);
                writer.Write(record.Watermark);
                writer.Write((byte)record.PartialDays.Count);
                foreach (int day in record.PartialDays) writer.Write(day);
                writer.Write((byte)record.Receipts.Count);
                foreach (MemberDeathReceiptEntry receipt in record.Receipts)
                {
                    writer.Write(receipt.VictimSteamId);
                    writer.Write(receipt.DeathNumber);
                    writer.Write(receipt.Nonce);
                    writer.Write(receipt.PenaltyRed);
                    writer.Write(receipt.PenaltyGreen);
                    writer.Write(receipt.PenaltyBlue);
                    writer.Write(receipt.RestoredHp);
                }
                writer.Write(record.FishHostSteamId);
                writer.Write((byte)record.Fish.Count);
                foreach (MemberFishOutcomeEntry fish in record.Fish)
                {
                    WriteId(writer, fish.FishId);
                    WriteId(writer, fish.CraftId);
                }
                if (version != FirstFormatVersion)
                {
                    writer.Write((byte)record.Awards.Count);
                    foreach (MemberAppliedAwardEntry award in record.Awards)
                    {
                        WriteId(writer, award.DropId);
                        writer.Write(award.Attempt);
                        WriteId(writer, award.ItemId);
                        writer.Write(award.Value);
                        if (version == FormatVersion) writer.Write(award.SessionEpoch);
                    }
                }
                writer.Flush();
                byte[] body = stream.ToArray();
                uint checksum = Checksum(body);
                bytes = new byte[body.Length + 4];
                Buffer.BlockCopy(body, 0, bytes, 0, body.Length);
                bytes[body.Length] = (byte)(checksum & 0xFF);
                bytes[body.Length + 1] = (byte)((checksum >> 8) & 0xFF);
                bytes[body.Length + 2] = (byte)((checksum >> 16) & 0xFF);
                bytes[body.Length + 3] = (byte)((checksum >> 24) & 0xFF);
                return true;
            }
        }

        internal static bool TryDecode(byte[] bytes, out MemberLocalStateRecord record, out MemberLocalStateFailure failure)
        {
            record = null;
            failure = MemberLocalStateFailure.Malformed;
            // Magic, version, the fixed fields and the trailing checksum are the smallest possible frame.
            if (bytes == null || bytes.Length < Magic.Length + 1 + 16 + 8 + 4 + 1 + 1 + 8 + 1 + 4) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (bytes[i] != Magic[i]) return false;
            byte version = bytes[Magic.Length];
            if (version != FormatVersion && version != PreviousFormatVersion && version != FirstFormatVersion)
            {
                failure = MemberLocalStateFailure.UnsupportedVersion;
                return false;
            }
            int bodyLength = bytes.Length - 4;
            byte[] body = new byte[bodyLength];
            Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            uint stored = (uint)(bytes[bodyLength] | (bytes[bodyLength + 1] << 8) |
                (bytes[bodyLength + 2] << 16) | (bytes[bodyLength + 3] << 24));
            if (Checksum(body) != stored)
            {
                failure = MemberLocalStateFailure.ChecksumMismatch;
                return false;
            }

            var parsed = new MemberLocalStateRecord();
            try
            {
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream))
                {
                    reader.ReadBytes(Magic.Length + 1);
                    parsed.CampaignId = new Guid(reader.ReadBytes(16));
                    parsed.LocalSteamId = reader.ReadUInt64();
                    parsed.Watermark = reader.ReadInt32();
                    int partialCount = reader.ReadByte();
                    if (partialCount > MaximumPartialDays) { failure = MemberLocalStateFailure.TooManyPartialDays; return false; }
                    for (int i = 0; i < partialCount; i++) parsed.PartialDays.Add(reader.ReadInt32());
                    int receiptCount = reader.ReadByte();
                    if (receiptCount > MaximumReceipts) { failure = MemberLocalStateFailure.ReceiptsFull; return false; }
                    for (int i = 0; i < receiptCount; i++)
                    {
                        parsed.Receipts.Add(new MemberDeathReceiptEntry(reader.ReadUInt64(), reader.ReadUInt32(),
                            reader.ReadUInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                            reader.ReadInt32()));
                    }
                    parsed.FishHostSteamId = reader.ReadUInt64();
                    int fishCount = reader.ReadByte();
                    if (fishCount > MaximumFish) { failure = MemberLocalStateFailure.FishFull; return false; }
                    for (int i = 0; i < fishCount; i++)
                    {
                        string fishId = ReadId(reader);
                        string craftId = ReadId(reader);
                        parsed.Fish.Add(new MemberFishOutcomeEntry(fishId, craftId));
                    }
                    if (version != FirstFormatVersion)
                    {
                        int awardCount = reader.ReadByte();
                        if (awardCount > MaximumAwards) { failure = MemberLocalStateFailure.AwardFull; return false; }
                        for (int i = 0; i < awardCount; i++)
                        {
                            string dropId = ReadId(reader);
                            ulong attempt = reader.ReadUInt64();
                            string itemId = ReadId(reader);
                            int value = reader.ReadInt32();
                            ulong sessionEpoch = version == FormatVersion ? reader.ReadUInt64() : 0UL;
                            parsed.Awards.Add(new MemberAppliedAwardEntry(dropId, attempt, itemId, value, sessionEpoch));
                        }
                    }
                    if (stream.Position != stream.Length) return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            if (!IsRecordCanonical(parsed))
            {
                failure = MemberLocalStateFailure.Malformed;
                return false;
            }
            // The content must re-encode to the same bytes, so no alternative spelling of a store is accepted.
            if (!TryEncodeAs(parsed, version, out byte[] again) || again.Length != bytes.Length)
            {
                failure = MemberLocalStateFailure.NonCanonical;
                return false;
            }
            for (int i = 0; i < again.Length; i++)
            {
                if (again[i] == bytes[i]) continue;
                failure = MemberLocalStateFailure.NonCanonical;
                return false;
            }
            record = parsed;
            failure = MemberLocalStateFailure.None;
            return true;
        }

        /// <summary>The content rules: identity, watermark, partial days, receipts and fish, each within its bound.</summary>
        internal static bool IsRecordCanonical(MemberLocalStateRecord record)
        {
            if (record == null || record.CampaignId == Guid.Empty || record.LocalSteamId == 0UL) return false;
            if (record.Watermark < 0) return false;
            if (record.PartialDays.Count > MaximumPartialDays) return false;
            int previous = -1;
            foreach (int day in record.PartialDays)
            {
                if (day < 0 || day >= record.Watermark || day <= previous) return false;
                previous = day;
            }
            if (record.Watermark == 0 && record.PartialDays.Count != 0) return false;
            if (record.Receipts.Count > MaximumReceipts) return false;
            for (int i = 0; i < record.Receipts.Count; i++)
            {
                if (!record.Receipts[i].IsWellFormed) return false;
                for (int j = 0; j < i; j++)
                    if (record.Receipts[i].SameIdentity(record.Receipts[j])) return false;
            }
            if (record.Fish.Count > MaximumFish) return false;
            if (record.Awards.Count > MaximumAwards) return false;
            for (int i = 0; i < record.Awards.Count; i++)
            {
                if (!record.Awards[i].IsWellFormed) return false;
                // One session at a time: a write of the current session drops the receipts of every other one.
                if (record.Awards[i].SessionEpoch != record.Awards[0].SessionEpoch) return false;
                for (int j = 0; j < i; j++)
                    if (record.Awards[i].DropId == record.Awards[j].DropId && record.Awards[i].Attempt == record.Awards[j].Attempt)
                        return false;
            }
            if (record.Fish.Count == 0 && record.FishHostSteamId != 0UL) return false;
            if (record.Fish.Count > 0 && record.FishHostSteamId == 0UL) return false;
            for (int i = 0; i < record.Fish.Count; i++)
            {
                if (!IsIdText(record.Fish[i].FishId) || !IsIdText(record.Fish[i].CraftId)) return false;
                for (int j = 0; j < i; j++)
                    if (record.Fish[i].CraftId == record.Fish[j].CraftId) return false;
            }
            return true;
        }

        /// <summary>A short ASCII identifier: one to <see cref="MaximumIdBytes"/> printable characters, no spaces.</summary>
        internal static bool IsIdText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaximumIdBytes) return false;
            foreach (char c in text)
                if (c < '!' || c > '~') return false;
            return true;
        }

        private static void WriteId(BinaryWriter writer, string text)
        {
            byte[] bytes = new byte[text.Length];
            for (int i = 0; i < text.Length; i++) bytes[i] = (byte)text[i];
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadId(BinaryReader reader)
        {
            int length = reader.ReadByte();
            if (length < 1 || length > MaximumIdBytes) throw new InvalidDataException("identifier length");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            var chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = (char)bytes[i];
            return new string(chars);
        }

        internal static uint Checksum(byte[] bytes)
        {
            uint hash = ChecksumOffset;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= ChecksumPrime;
            }
            return hash;
        }
    }

    /// <summary>The campaign state from which an applied-award store may be selected.</summary>
    internal enum MemberAwardStoreBindingKind : byte
    {
        Refused,
        TypedCampaign,
        NoTypedCampaign
    }

    /// <summary>
    /// Chooses which applied-award store may be exposed after the glue has
    /// revalidated its current actor session and campaign binding. This seam is
    /// intentionally small so the refusal and raw-save branches are portable-tested.
    /// </summary>
    internal static class MemberAwardStoreSelector
    {
        internal static bool TrySelect(MemberLocalStateStore typed,
            MemberLocalStateStore sessionOnly, MemberAwardStoreBindingKind bindingKind,
            bool currentMemberSession, bool currentCampaignBinding,
            bool currentMemorySession, Guid campaignId, ulong actorSteamId,
            ulong epoch, out MemberLocalStateStore store, out ulong sessionEpoch)
        {
            store = null;
            sessionEpoch = 0UL;
            if (!currentMemberSession || actorSteamId == 0UL || epoch == 0UL)
                return false;

            if (bindingKind == MemberAwardStoreBindingKind.TypedCampaign)
            {
                if (!currentCampaignBinding || campaignId == Guid.Empty || typed == null ||
                    !typed.IsBound || typed.IsSessionOnly || typed.CampaignId != campaignId ||
                    typed.LocalSteamId != actorSteamId)
                    return false;
                store = typed;
                sessionEpoch = epoch;
                return true;
            }

            if (bindingKind != MemberAwardStoreBindingKind.NoTypedCampaign ||
                !currentMemorySession || sessionOnly == null || !sessionOnly.IsBound ||
                !sessionOnly.IsSessionOnly || sessionOnly.LocalSteamId != actorSteamId)
                return false;
            store = sessionOnly;
            sessionEpoch = epoch;
            return true;
        }
    }

    /// <summary>
    /// Reads a member's award list without confusing an unavailable binding with a confirmed empty store. The production
    /// hook uses this seam so a transient actor/head/store refusal remains retryable by the join recovery path.
    /// </summary>
    internal static class MemberAwardListReader
    {
        internal static List<T> Read<T>(Func<bool> bind, Func<IEnumerable<T>> read)
        {
            try
            {
                if (bind == null || !bind() || read == null) return null;
                IEnumerable<T> source = read();
                if (source == null) return null;
                var rows = new List<T>();
                foreach (T row in source) rows.Add(row);
                return rows;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A member's machine-local store (decision CE, CB, CM, following <see cref="LocalPayerCreditMarkerStore"/>). It
    /// keeps four lists for one campaign and one local player: the applied-day watermark with its partial days, the
    /// member's own unanswered death receipts, the pending fish outcomes with the host they were sent to, and the applied
    /// awards of the current host session. It is bound by campaign ID and local Steam ID, and each binding has its own
    /// file. Another campaign or player never reads it. Every change is copied, encoded and written atomically before it
    /// takes effect in memory. A refused or corrupt file is ignored and reported once through the log action; it never
    /// blocks a join.
    /// <para>
    /// When the v3 file is missing, a valid v2 file at its exact versioned path for the same identity seeds the durable
    /// watermark, death receipts and fish outcomes. Its unstamped awards are omitted. The old file is never altered or
    /// deleted, and the first v3 write is create-only so a destination that appears after binding wins.
    /// </para>
    /// <para>
    /// P2A-S30. A session with no typed campaign binds a second instance of this class with no file at all
    /// (<see cref="BindSessionOnly"/>): the same rules and bounds, kept in memory for that host session only, like the
    /// host's in-session ledger. A file of a format version this build does not know binds read-only: every write is
    /// refused, so a member whose store is kept that way declines every shared drop award (nothing is applied or lost:
    /// the item stays on the ground).
    /// </para>
    /// </summary>
    internal sealed class MemberLocalStateStore
    {
        /// <summary>The store of the running game. Portable suites construct their own.</summary>
        internal static readonly MemberLocalStateStore Local = new MemberLocalStateStore();

        private static readonly int[] NoDays = new int[0];

        private MemberLocalStateRecord record;
        private string path;
        private bool keptNewer;
        private bool sessionOnly;
        private bool createOnlyFirstWrite;
        private bool currentFileUnreadable;
        private Action<string> log;
        private readonly HashSet<string> reported = new HashSet<string>();

        internal MemberLocalStateStore() { }

        /// <summary>The in-memory store of a session with no typed campaign. Portable suites construct their own.</summary>
        internal static readonly MemberLocalStateStore SessionOnly = new MemberLocalStateStore();

        public bool IsBound => record != null;

        /// <summary>True for a store that keeps its content in memory only, with no file (<see cref="BindSessionOnly"/>).</summary>
        public bool IsSessionOnly => record != null && sessionOnly;

        /// <summary>True when the file of this binding has a format version this build does not know and is left untouched.</summary>
        public bool IsKeptUntouched => keptNewer;
        public Guid CampaignId => record == null ? Guid.Empty : record.CampaignId;
        public ulong LocalSteamId => record == null ? 0UL : record.LocalSteamId;
        public int Watermark => record == null ? 0 : record.Watermark;
        public ulong FishHostSteamId => record == null ? 0UL : record.FishHostSteamId;
        public int ReceiptCount => record == null ? 0 : record.Receipts.Count;
        public int FishCount => record == null ? 0 : record.Fish.Count;

        /// <summary>The receipts held, of every session (P2A-S30: only the current session's are ever matched).</summary>
        public int AwardCount => record == null ? 0 : record.Awards.Count;

        public List<int> CopyPartialDays()
        {
            var days = new List<int>();
            if (record != null) days.AddRange(record.PartialDays);
            return days;
        }

        public List<MemberDeathReceiptEntry> CopyReceipts()
        {
            var receipts = new List<MemberDeathReceiptEntry>();
            if (record != null) receipts.AddRange(record.Receipts);
            return receipts;
        }

        public List<MemberFishOutcomeEntry> CopyFish()
        {
            var fish = new List<MemberFishOutcomeEntry>();
            if (record != null) fish.AddRange(record.Fish);
            return fish;
        }

        /// <summary>
        /// Binds the store to one campaign and local player, loading its file when one exists. A binding to the same
        /// campaign and player keeps the loaded content. A binding to another one drops the old content from memory
        /// and reads only the file of the new pair. Returns false, and binds nothing, for an empty ID or an unusable
        /// root. If the version-3 file is genuinely missing, a valid version-2 file for the same identity seeds a
        /// migration of its durable lanes; its unstamped awards are omitted and the old file stays untouched. A
        /// corrupt or unreadable file binds an empty store and is reported once.
        /// </summary>
        public bool Bind(string root, Guid campaignId, ulong localSteamId, Action<string> reporter,
            out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            log = reporter ?? (_ => { });
            if (campaignId == Guid.Empty || localSteamId == 0UL)
            {
                Clear();
                failure = MemberLocalStateFailure.InvalidIdentity;
                return false;
            }
            if (string.IsNullOrEmpty(root))
            {
                Clear();
                failure = MemberLocalStateFailure.Unbound;
                return false;
            }

            string candidatePath = Path.Combine(root, FileNameFor(campaignId, localSteamId));
            if (record != null && record.CampaignId == campaignId && record.LocalSteamId == localSteamId &&
                string.Equals(path, candidatePath, StringComparison.Ordinal)) return true;

            Clear();
            path = candidatePath;
            record = new MemberLocalStateRecord { CampaignId = campaignId, LocalSteamId = localSteamId };

            byte[] bytes;
            Exception readError;
            MemberStoreFileReadStatus status = ReadMemberStoreFile(path, out bytes, out readError);
            if (status == MemberStoreFileReadStatus.Unreadable)
            {
                currentFileUnreadable = true;
                failure = MemberLocalStateFailure.StorageFailure;
                Report("unreadable", "Ignored an unreadable member store: " + readError.Message);
                return true;
            }

            if (status == MemberStoreFileReadStatus.Missing)
            {
                createOnlyFirstWrite = true;
                string previousPath = Path.Combine(root, FileNameForVersion(campaignId, localSteamId,
                    MemberLocalStateCodec.PreviousFormatVersion));
                MemberStoreFileReadStatus previousStatus = ReadMemberStoreFile(previousPath,
                    out byte[] previousBytes, out Exception previousError);
                if (previousStatus == MemberStoreFileReadStatus.Unreadable)
                {
                    failure = MemberLocalStateFailure.StorageFailure;
                    Report("legacy-unreadable", "Could not read the earlier member store; it was left untouched: " +
                        previousError.Message);
                    return true;
                }
                if (previousStatus == MemberStoreFileReadStatus.Readable)
                {
                    MemberLocalStateRecord previous = null;
                    MemberLocalStateFailure previousFailure = MemberLocalStateFailure.None;
                    if (previousBytes.Length <= 4 || previousBytes[4] != MemberLocalStateCodec.PreviousFormatVersion ||
                        !MemberLocalStateCodec.TryDecode(previousBytes, out previous, out previousFailure))
                    {
                        failure = previousBytes.Length > 4 && previousBytes[4] > MemberLocalStateCodec.FormatVersion
                            ? MemberLocalStateFailure.NewerFormat
                            : previousFailure == MemberLocalStateFailure.None
                                ? MemberLocalStateFailure.Malformed
                                : previousFailure;
                        Report("legacy-refused", "Ignored an invalid or unsupported earlier member store; it was left " +
                            "untouched: " + failure);
                        return true;
                    }
                    if (previous.CampaignId != campaignId || previous.LocalSteamId != localSteamId)
                    {
                        failure = MemberLocalStateFailure.InvalidIdentity;
                        Report("legacy-identity", "Ignored an earlier member store for another campaign or player; it was " +
                            "left untouched");
                        return true;
                    }

                    // Recheck after reading the legacy file. If a version-3 store
                    // appeared, it wins. The first migrated commit is also
                    // create-only, so a later arrival cannot be overwritten.
                    status = ReadMemberStoreFile(path, out bytes, out readError);
                    if (status == MemberStoreFileReadStatus.Unreadable)
                    {
                        currentFileUnreadable = true;
                        failure = MemberLocalStateFailure.StorageFailure;
                        Report("unreadable", "Ignored an unreadable member store: " + readError.Message);
                        return true;
                    }
                    if (status == MemberStoreFileReadStatus.Missing)
                    {
                        previous.Awards.Clear(); // Version-2 awards have no session epoch and cannot be matched safely.
                        record = previous;
                        return true;
                    }
                    createOnlyFirstWrite = false;
                }
                else
                {
                    return true;
                }
            }

            MemberLocalStateRecord loaded;
            MemberLocalStateFailure refusal;
            if (!MemberLocalStateCodec.TryDecode(bytes, out loaded, out refusal) ||
                loaded.CampaignId != campaignId || loaded.LocalSteamId != localSteamId)
            {
                if (refusal == MemberLocalStateFailure.UnsupportedVersion)
                {
                    // A file of a version this build does not know was written by another build. It is not corrupt:
                    // keep it byte for byte, read nothing from it and refuse every write that would replace it.
                    keptNewer = true;
                    failure = MemberLocalStateFailure.NewerFormat;
                    Report("newer", "Left a member store of another format version untouched: nothing is read from it " +
                        "and nothing is written to it");
                    return true;
                }
                failure = refusal == MemberLocalStateFailure.None ? MemberLocalStateFailure.Malformed : refusal;
                Report("corrupt", "Ignored a corrupt member store: " + failure);
                return true;
            }
            record = loaded;
            return true;
        }

        /// <summary>
        /// P2A-S30. Binds an in-memory store for a session with no typed campaign (a raw legacy save, or a new game): the
        /// same lists, rules and bounds as a file-backed store, with no file, so a restart starts empty. The content is
        /// kept under a fresh random campaign id that is never written anywhere. A second call for the same player keeps
        /// the content; the caller clears the store when the session changes. Returns false, and binds nothing, for an
        /// empty player id.
        /// </summary>
        public bool BindSessionOnly(ulong localSteamId, Action<string> reporter, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            log = reporter ?? (_ => { });
            if (localSteamId == 0UL)
            {
                Clear();
                failure = MemberLocalStateFailure.InvalidIdentity;
                return false;
            }
            if (record != null && sessionOnly && record.LocalSteamId == localSteamId) return true;
            Clear();
            sessionOnly = true;
            record = new MemberLocalStateRecord { CampaignId = Guid.NewGuid(), LocalSteamId = localSteamId };
            return true;
        }

        /// <summary>Forgets the binding and the loaded content in memory. The files are not touched.</summary>
        public void Clear()
        {
            record = null;
            path = null;
            keptNewer = false;
            sessionOnly = false;
            createOnlyFirstWrite = false;
            currentFileUnreadable = false;
            reported.Clear();
        }

        /// <summary>
        /// Stores the applied-day watermark and its partial days. The watermark never moves backward in one binding:
        /// a lower value is refused, so a stale write cannot make a loaded store run a day again.
        /// </summary>
        public bool TrySetWatermark(int watermark, IList<int> partialDays, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (watermark < 0 || watermark < record.Watermark) return Refuse(MemberLocalStateFailure.InvalidWatermark, out failure);
            if (partialDays == null) return Refuse(MemberLocalStateFailure.TooManyPartialDays, out failure);
            if (partialDays.Count > MemberLocalStateCodec.MaximumPartialDays)
            {
                Report("partial-bound", "the watermark was not stored: " + partialDays.Count + " partial days, the bound is " +
                    MemberLocalStateCodec.MaximumPartialDays);
                return Refuse(MemberLocalStateFailure.TooManyPartialDays, out failure);
            }
            int previous = -1;
            foreach (int day in partialDays)
            {
                if (day < 0 || day >= watermark || day <= previous) return Refuse(MemberLocalStateFailure.InvalidPartialDays, out failure);
                previous = day;
            }
            if (watermark == 0 && partialDays.Count != 0) return Refuse(MemberLocalStateFailure.InvalidPartialDays, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Watermark = watermark;
            candidate.PartialDays.Clear();
            candidate.PartialDays.AddRange(partialDays);
            return Commit(candidate, out failure);
        }

        /// <summary>
        /// Adds one death receipt, written before the penalty's resend loop starts. A receipt that is already held is
        /// refused as a duplicate, so one death keeps one entry.
        /// </summary>
        public bool TryAddReceipt(MemberDeathReceiptEntry receipt, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (!receipt.IsWellFormed) return Refuse(MemberLocalStateFailure.InvalidReceipt, out failure);
            foreach (MemberDeathReceiptEntry held in record.Receipts)
                if (held.SameIdentity(receipt)) return Refuse(MemberLocalStateFailure.DuplicateReceipt, out failure);
            if (record.Receipts.Count >= MemberLocalStateCodec.MaximumReceipts)
                return Refuse(MemberLocalStateFailure.ReceiptsFull, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Receipts.Add(receipt);
            return Commit(candidate, out failure);
        }

        /// <summary>Removes the receipt once the host has answered it. A receipt that is not held changes nothing.</summary>
        public bool TryRemoveReceipt(ulong victimSteamId, uint deathNumber, ulong nonce, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            var probe = new MemberDeathReceiptEntry(victimSteamId, deathNumber, nonce, 0, 0, 0, 0);
            int index = -1;
            for (int i = 0; i < record.Receipts.Count; i++)
                if (record.Receipts[i].SameIdentity(probe)) { index = i; break; }
            if (index < 0) return Refuse(MemberLocalStateFailure.InvalidReceipt, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Receipts.RemoveAt(index);
            return Commit(candidate, out failure);
        }

        /// <summary>
        /// Phase D d-drop3. Records a member's applied award before the award is applied. The same drop, attempt and session
        /// again writes nothing and succeeds. P2A-S30: the award names the host session it is written in (an epoch of
        /// zero is refused), and the write drops every receipt of another session in the same atomic step, because a drop
        /// id and an attempt restart with a new host session and an old receipt could otherwise be taken for a new claim
        /// (a collect sent without the item applied). Dropping an old receipt can at worst allow one duplicate pickup.
        /// A full list refuses (AwardFull) and evicts nothing of the current session.
        /// </summary>
        public bool TryAddAward(MemberAppliedAwardEntry award, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (!award.IsWellFormed || award.SessionEpoch == 0UL) return Refuse(MemberLocalStateFailure.InvalidAward, out failure);
            foreach (MemberAppliedAwardEntry held in record.Awards)
                if (held.SessionEpoch == award.SessionEpoch && held.DropId == award.DropId && held.Attempt == award.Attempt)
                    return held.ItemId == award.ItemId && held.Value == award.Value ? true
                        : Refuse(MemberLocalStateFailure.DuplicateAward, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Awards.RemoveAll(held => held.SessionEpoch != award.SessionEpoch);
            if (candidate.Awards.Count >= MemberLocalStateCodec.MaximumAwards)
                return Refuse(MemberLocalStateFailure.AwardFull, out failure);
            candidate.Awards.Add(award);
            return Commit(candidate, out failure);
        }

        /// <summary>
        /// P2A-S30. Forgets every receipt that was written in another host session than <paramref name="sessionEpoch"/>.
        /// Nothing can settle such a receipt: the host of this session never held its drop. A store with none changes
        /// nothing.
        /// </summary>
        public bool TryForgetAwardsOutsideSession(ulong sessionEpoch, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            bool any = false;
            foreach (MemberAppliedAwardEntry held in record.Awards)
                if (held.SessionEpoch != sessionEpoch) { any = true; break; }
            if (!any) return true;
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Awards.RemoveAll(held => held.SessionEpoch != sessionEpoch);
            return Commit(candidate, out failure);
        }

        /// <summary>Removes one applied award once the host has settled its collect. An award not held changes nothing.</summary>
        public bool TryRemoveAward(string dropId, ulong attempt, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            int index = -1;
            for (int i = 0; i < record.Awards.Count; i++)
                if (record.Awards[i].DropId == dropId && record.Awards[i].Attempt == attempt) { index = i; break; }
            if (index < 0) return true;
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Awards.RemoveAt(index);
            return Commit(candidate, out failure);
        }

        /// <summary>True when this drop and attempt hold a receipt written in the session <paramref name="sessionEpoch"/>.</summary>
        public bool HasAward(string dropId, ulong attempt, ulong sessionEpoch)
        {
            if (record == null || sessionEpoch == 0UL) return false;
            foreach (MemberAppliedAwardEntry held in record.Awards)
                if (held.SessionEpoch == sessionEpoch && held.DropId == dropId && held.Attempt == attempt) return true;
            return false;
        }

        /// <summary>The receipts written in the session <paramref name="sessionEpoch"/>. Those of any other session are not listed.</summary>
        public List<MemberAppliedAwardEntry> CopyAwards(ulong sessionEpoch)
        {
            var awards = new List<MemberAppliedAwardEntry>();
            if (record == null || sessionEpoch == 0UL) return awards;
            foreach (MemberAppliedAwardEntry held in record.Awards)
                if (held.SessionEpoch == sessionEpoch) awards.Add(held);
            return awards;
        }

        /// <summary>The receipts of every session, for diagnostics and tests. The claim code never reads this.</summary>
        public List<MemberAppliedAwardEntry> CopyAllAwards() =>
            record == null ? new List<MemberAppliedAwardEntry>() : new List<MemberAppliedAwardEntry>(record.Awards);

        /// <summary>
        /// Adds one pending fish outcome, written when it is queued. The list belongs to one host: an outcome for a
        /// different host drops the old list first, because those outcomes were addressed to that host.
        /// </summary>
        public bool TryRecordFish(ulong hostSteamId, string fishId, string craftId, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (hostSteamId == 0UL || !MemberLocalStateCodec.IsIdText(fishId) || !MemberLocalStateCodec.IsIdText(craftId))
                return Refuse(MemberLocalStateFailure.InvalidFish, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            if (candidate.FishHostSteamId != hostSteamId)
            {
                candidate.Fish.Clear();
                candidate.FishHostSteamId = hostSteamId;
            }
            foreach (MemberFishOutcomeEntry held in candidate.Fish)
                if (held.CraftId == craftId) return Refuse(MemberLocalStateFailure.DuplicateFish, out failure);
            if (candidate.Fish.Count >= MemberLocalStateCodec.MaximumFish)
                return Refuse(MemberLocalStateFailure.FishFull, out failure);
            candidate.Fish.Add(new MemberFishOutcomeEntry(fishId, craftId));
            return Commit(candidate, out failure);
        }

        /// <summary>Removes the pending outcome once a host snapshot confirms its craft. An unknown craft changes nothing.</summary>
        public bool TryRemoveFish(string craftId, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            int index = -1;
            for (int i = 0; i < record.Fish.Count; i++)
                if (record.Fish[i].CraftId == craftId) { index = i; break; }
            if (index < 0) return Refuse(MemberLocalStateFailure.InvalidFish, out failure);
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Fish.RemoveAt(index);
            if (candidate.Fish.Count == 0) candidate.FishHostSteamId = 0UL;
            return Commit(candidate, out failure);
        }

        /// <summary>Drops every pending outcome, for a host that is not the one they were sent to.</summary>
        public bool TryClearFish(out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (record.Fish.Count == 0 && record.FishHostSteamId == 0UL) return true;
            MemberLocalStateRecord candidate = record.Clone();
            candidate.Fish.Clear();
            candidate.FishHostSteamId = 0UL;
            return Commit(candidate, out failure);
        }

        /// <summary>The file name of one campaign and player. The pair is in the name, so each pair has its own file.</summary>
        internal static string FileNameFor(Guid campaignId, ulong localSteamId) =>
            FileNameForVersion(campaignId, localSteamId, MemberLocalStateCodec.FormatVersion);

        internal static string FileNameForVersion(Guid campaignId, ulong localSteamId, byte version) =>
            "gkcoop_member_state_v" + version.ToString(CultureInfo.InvariantCulture) + "_" +
            campaignId.ToString("N") + "_" + localSteamId.ToString(CultureInfo.InvariantCulture) + ".bin";

        private enum MemberStoreFileReadStatus
        {
            Missing,
            Readable,
            Unreadable
        }

        private static MemberStoreFileReadStatus ReadMemberStoreFile(string filePath, out byte[] bytes,
            out Exception error)
        {
            bytes = null;
            error = null;
            try
            {
                bytes = File.ReadAllBytes(filePath);
                return MemberStoreFileReadStatus.Readable;
            }
            catch (FileNotFoundException)
            {
                return MemberStoreFileReadStatus.Missing;
            }
            catch (DirectoryNotFoundException)
            {
                return MemberStoreFileReadStatus.Missing;
            }
            catch (Exception ex)
            {
                error = ex;
                return MemberStoreFileReadStatus.Unreadable;
            }
        }

        private bool Commit(MemberLocalStateRecord candidate, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (currentFileUnreadable)
            {
                failure = MemberLocalStateFailure.StorageFailure;
                Report("unreadable-write", "Member store not written: the current file could not be read and is left untouched");
                return false;
            }
            if (keptNewer)
            {
                failure = MemberLocalStateFailure.NewerFormat;
                Report("newer-write", "Member store not written: its file has another format version and is left untouched");
                return false;
            }
            byte[] bytes;
            if (!MemberLocalStateCodec.TryEncode(candidate, out bytes))
            {
                failure = MemberLocalStateFailure.Malformed;
                return false;
            }
            if (!sessionOnly)
            {
                try
                {
                    if (createOnlyFirstWrite)
                    {
                        WriteAtomicNew(path, bytes);
                        createOnlyFirstWrite = false;
                    }
                    else
                    {
                        WriteAtomic(path, bytes);
                    }
                }
                catch (Exception ex)
                {
                    failure = MemberLocalStateFailure.StorageFailure;
                    Report(createOnlyFirstWrite ? "create-write" : "write", createOnlyFirstWrite
                        ? "The member store was not created; any current version-3 file was left untouched: " + ex.Message
                        : "Member store was not written: " + ex.Message);
                    return false;
                }
            }
            record = candidate;
            return true;
        }

        private bool Refuse(MemberLocalStateFailure reason, out MemberLocalStateFailure failure)
        {
            failure = reason;
            return false;
        }

        private void Report(string key, string message)
        {
            if (!TakeReport(key)) return;
            if (log != null) log(message);
        }

        /// <summary>
        /// Once per session and reason: true the first time a key is taken, false after that. A binding to another
        /// campaign or player starts a new session, and so does a clear, which forgets the taken keys.
        /// </summary>
        internal bool TakeReport(string key)
        {
            if (!reported.Add(key)) return false;
            return true;
        }

        /// <summary>Writes a complete temporary file, then replaces the target. A crash leaves the old file or the new one.</summary>
        internal static void WriteAtomic(string target, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temporary = target + ".new";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(target)) File.Replace(temporary, target, null, true);
            else File.Move(temporary, target);
        }

        /// <summary>
        /// Creates a file atomically only if it is still absent. Used for first
        /// materialization of migrated v2 data, so a v3 file that arrives after
        /// bind is never replaced by the older snapshot.
        /// </summary>
        private static void WriteAtomicNew(string target, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temporary = target + ".migration-" + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                File.Move(temporary, target);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Where a granted <c>/kill</c> stood on this member's machine. Started is written before the native death runs, so a
    /// crash between the two leaves it behind; the other two are the terminal answers.
    /// </summary>
    internal enum MemberKillStage : byte
    {
        None = 0,
        Started = 1,
        Executed = 2,
        TargetRefused = 3
    }

    /// <summary>What the member kill store found for the current session.</summary>
    internal enum MemberKillStoreBinding : byte
    {
        /// <summary>A typed campaign is bound and the store is open for it.</summary>
        Bound = 0,

        /// <summary>The session has no typed campaign. The kill keeps its session memory alone.</summary>
        NoTypedCampaign = 1,

        /// <summary>
        /// A typed campaign is bound, or the session cannot be told, and the store could not be opened for it. This is
        /// never "no campaign": a kill must be refused, not applied with no stored row.
        /// </summary>
        Refused = 2
    }

    /// <summary>
    /// P2D-S6. The first outcome of one granted <c>/kill</c> this member decided: the session epoch of the grant, the
    /// issuer and the intent, with the stage. It lets a repeat of the grant, after this game restarted or rejoined in the
    /// same epoch, be answered with the first outcome and never be applied to the respawned character.
    /// </summary>
    internal readonly struct MemberKillOutcomeEntry
    {
        public MemberKillOutcomeEntry(ulong epoch, ulong issuer, ulong intent, MemberKillStage stage)
        {
            Epoch = epoch;
            Issuer = issuer;
            Intent = intent;
            Stage = stage;
        }

        public ulong Epoch { get; }
        public ulong Issuer { get; }
        public ulong Intent { get; }
        public MemberKillStage Stage { get; }

        public bool SameIdentity(ulong epoch, ulong issuer, ulong intent) =>
            Epoch == epoch && Issuer == issuer && Intent == intent;

        public bool IsWellFormed =>
            Epoch != 0UL && Issuer != 0UL && Intent != 0UL &&
            (Stage == MemberKillStage.Started || Stage == MemberKillStage.Executed || Stage == MemberKillStage.TargetRefused);
    }

    /// <summary>The content of one member kill file: the outcomes of one session epoch, for one campaign and player.</summary>
    internal sealed class MemberKillRecord
    {
        public Guid CampaignId = Guid.Empty;
        public ulong LocalSteamId;
        public readonly List<MemberKillOutcomeEntry> Outcomes = new List<MemberKillOutcomeEntry>();

        public MemberKillRecord Clone()
        {
            var copy = new MemberKillRecord { CampaignId = CampaignId, LocalSteamId = LocalSteamId };
            copy.Outcomes.AddRange(Outcomes);
            return copy;
        }
    }

    /// <summary>
    /// The exact byte form of a member's kill outcome file (P2D-S6), a file of its own next to the member store, so the
    /// member store keeps its version-2 bytes and a build that does not know this file never opens it. Magic "GKMK", a
    /// one-byte format version, the campaign ID, the local Steam ID, a count byte, the rows (session epoch u64, issuer
    /// u64, intent u64, stage byte), then the same FNV-1a checksum as the member store. Integers are little endian.
    /// Decoding is strict, like the member store's: a bad magic, version, checksum, range, duplicate or non-canonical
    /// frame is refused, never repaired. A version this build does not know is kept untouched by the store.
    /// </summary>
    internal static class MemberKillCodec
    {
        internal const byte FormatVersion = 1;
        internal const int MaximumOutcomes = 64;
        internal const int OutcomeBytes = 25;

        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'M', (byte)'K' };

        internal static bool TryEncode(MemberKillRecord record, out byte[] bytes)
        {
            bytes = null;
            if (record == null || !IsRecordCanonical(record)) return false;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(record.CampaignId.ToByteArray());
                writer.Write(record.LocalSteamId);
                writer.Write((byte)record.Outcomes.Count);
                foreach (MemberKillOutcomeEntry outcome in record.Outcomes)
                {
                    writer.Write(outcome.Epoch);
                    writer.Write(outcome.Issuer);
                    writer.Write(outcome.Intent);
                    writer.Write((byte)outcome.Stage);
                }
                writer.Flush();
                byte[] body = stream.ToArray();
                uint checksum = MemberLocalStateCodec.Checksum(body);
                bytes = new byte[body.Length + 4];
                Buffer.BlockCopy(body, 0, bytes, 0, body.Length);
                bytes[body.Length] = (byte)(checksum & 0xFF);
                bytes[body.Length + 1] = (byte)((checksum >> 8) & 0xFF);
                bytes[body.Length + 2] = (byte)((checksum >> 16) & 0xFF);
                bytes[body.Length + 3] = (byte)((checksum >> 24) & 0xFF);
                return true;
            }
        }

        internal static bool TryDecode(byte[] bytes, out MemberKillRecord record, out MemberLocalStateFailure failure)
        {
            record = null;
            failure = MemberLocalStateFailure.Malformed;
            // Magic, version, campaign, player, count and the checksum are the smallest possible frame.
            if (bytes == null || bytes.Length < Magic.Length + 1 + 16 + 8 + 1 + 4) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (bytes[i] != Magic[i]) return false;
            if (bytes[Magic.Length] != FormatVersion)
            {
                failure = MemberLocalStateFailure.UnsupportedVersion;
                return false;
            }
            int bodyLength = bytes.Length - 4;
            byte[] body = new byte[bodyLength];
            Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            uint stored = (uint)(bytes[bodyLength] | (bytes[bodyLength + 1] << 8) |
                (bytes[bodyLength + 2] << 16) | (bytes[bodyLength + 3] << 24));
            if (MemberLocalStateCodec.Checksum(body) != stored)
            {
                failure = MemberLocalStateFailure.ChecksumMismatch;
                return false;
            }

            var parsed = new MemberKillRecord();
            try
            {
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream))
                {
                    reader.ReadBytes(Magic.Length + 1);
                    parsed.CampaignId = new Guid(reader.ReadBytes(16));
                    parsed.LocalSteamId = reader.ReadUInt64();
                    int count = reader.ReadByte();
                    if (count > MaximumOutcomes) { failure = MemberLocalStateFailure.KillOutcomesFull; return false; }
                    for (int i = 0; i < count; i++)
                    {
                        ulong epoch = reader.ReadUInt64();
                        ulong issuer = reader.ReadUInt64();
                        ulong intent = reader.ReadUInt64();
                        parsed.Outcomes.Add(new MemberKillOutcomeEntry(epoch, issuer, intent, (MemberKillStage)reader.ReadByte()));
                    }
                    if (stream.Position != stream.Length) return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            if (!IsRecordCanonical(parsed))
            {
                failure = MemberLocalStateFailure.Malformed;
                return false;
            }
            // The content must re-encode to the same bytes, so no alternative spelling of a file is accepted.
            if (!TryEncode(parsed, out byte[] again) || again.Length != bytes.Length)
            {
                failure = MemberLocalStateFailure.NonCanonical;
                return false;
            }
            for (int i = 0; i < again.Length; i++)
            {
                if (again[i] == bytes[i]) continue;
                failure = MemberLocalStateFailure.NonCanonical;
                return false;
            }
            record = parsed;
            failure = MemberLocalStateFailure.None;
            return true;
        }

        /// <summary>The content rules: identity, at most 64 well-formed rows of one epoch, no repeated intent.</summary>
        internal static bool IsRecordCanonical(MemberKillRecord record)
        {
            if (record == null || record.CampaignId == Guid.Empty || record.LocalSteamId == 0UL) return false;
            if (record.Outcomes.Count > MaximumOutcomes) return false;
            for (int i = 0; i < record.Outcomes.Count; i++)
            {
                if (!record.Outcomes[i].IsWellFormed) return false;
                // One epoch at a time: a write drops the rows of every other epoch.
                if (record.Outcomes[i].Epoch != record.Outcomes[0].Epoch) return false;
                for (int j = 0; j < i; j++)
                    if (record.Outcomes[i].SameIdentity(record.Outcomes[j].Epoch, record.Outcomes[j].Issuer,
                            record.Outcomes[j].Intent)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// P2D-S6. A member's kill outcome file (see <see cref="MemberKillCodec"/>), bound by campaign ID and local Steam ID
    /// like <see cref="MemberLocalStateStore"/>, in a file of its own. Every change is copied, encoded and written
    /// atomically before it takes effect in memory. A corrupt file is ignored, reported once and replaced by the next
    /// write. A file of a format version this build does not know is never read, replaced or deleted: it is reported
    /// once and every write is refused (<see cref="MemberLocalStateFailure.NewerFormat"/>).
    /// </summary>
    internal sealed class MemberKillOutcomeStore
    {
        /// <summary>The store of the running game. Portable suites construct their own.</summary>
        internal static readonly MemberKillOutcomeStore Local = new MemberKillOutcomeStore();

        private MemberKillRecord record;
        private string path;
        private bool keptNewer;
        private Action<string> log;
        private readonly HashSet<string> reported = new HashSet<string>();

        internal MemberKillOutcomeStore() { }

        public bool IsBound => record != null;
        public Guid CampaignId => record == null ? Guid.Empty : record.CampaignId;
        public ulong LocalSteamId => record == null ? 0UL : record.LocalSteamId;
        public int Count => record == null ? 0 : record.Outcomes.Count;

        /// <summary>True when the file of this binding has a format version this build does not know and is left untouched.</summary>
        public bool IsKeptUntouched => keptNewer;

        public List<MemberKillOutcomeEntry> Copy() =>
            record == null ? new List<MemberKillOutcomeEntry>() : new List<MemberKillOutcomeEntry>(record.Outcomes);

        /// <summary>The file name of one campaign and player; the pair is in the name.</summary>
        internal static string FileNameFor(Guid campaignId, ulong localSteamId) =>
            "gkcoop_member_kills_v" + MemberKillCodec.FormatVersion.ToString(CultureInfo.InvariantCulture) + "_" +
            campaignId.ToString("N") + "_" + localSteamId.ToString(CultureInfo.InvariantCulture) + ".bin";

        /// <summary>
        /// Binds the store to one campaign and local player, loading its file when one exists. A binding to the same
        /// campaign and player keeps the loaded content. Returns false, and binds nothing, for an empty ID or an unusable
        /// root. A corrupt or unreadable file binds an empty store and is reported once; a file of a format version this
        /// build does not know binds an empty store that refuses every write.
        /// </summary>
        public bool Bind(string root, Guid campaignId, ulong localSteamId, Action<string> reporter,
            out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            log = reporter ?? (_ => { });
            if (campaignId == Guid.Empty || localSteamId == 0UL)
            {
                Clear();
                failure = MemberLocalStateFailure.InvalidIdentity;
                return false;
            }
            if (string.IsNullOrEmpty(root))
            {
                Clear();
                failure = MemberLocalStateFailure.Unbound;
                return false;
            }

            string candidatePath = Path.Combine(root, FileNameFor(campaignId, localSteamId));
            if (record != null && record.CampaignId == campaignId && record.LocalSteamId == localSteamId &&
                string.Equals(path, candidatePath, StringComparison.Ordinal)) return true;

            Clear();
            path = candidatePath;
            record = new MemberKillRecord { CampaignId = campaignId, LocalSteamId = localSteamId };
            try
            {
                if (!File.Exists(path)) return true;
                byte[] bytes = File.ReadAllBytes(path);
                MemberKillRecord loaded;
                MemberLocalStateFailure refusal;
                if (!MemberKillCodec.TryDecode(bytes, out loaded, out refusal) ||
                    loaded.CampaignId != campaignId || loaded.LocalSteamId != localSteamId)
                {
                    if (refusal == MemberLocalStateFailure.UnsupportedVersion)
                    {
                        keptNewer = true;
                        failure = MemberLocalStateFailure.NewerFormat;
                        Report("newer", "Left a member kill file of another format version untouched: nothing is read from " +
                            "it and nothing is written to it");
                        return true;
                    }
                    failure = refusal == MemberLocalStateFailure.None ? MemberLocalStateFailure.Malformed : refusal;
                    Report("corrupt", "Ignored a corrupt member kill file: " + failure);
                    return true;
                }
                record = loaded;
                return true;
            }
            catch (Exception ex)
            {
                failure = MemberLocalStateFailure.StorageFailure;
                Report("unreadable", "Ignored an unreadable member kill file: " + ex.Message);
                return true;
            }
        }

        /// <summary>Forgets the binding and the loaded content in memory. The file is not touched.</summary>
        public void Clear()
        {
            record = null;
            path = null;
            keptNewer = false;
            reported.Clear();
        }

        /// <summary>The stage a granted kill reached, by the grant's epoch, issuer and intent. False when none is stored.</summary>
        public bool TryGet(ulong epoch, ulong issuer, ulong intent, out MemberKillStage stage)
        {
            stage = MemberKillStage.None;
            if (record == null) return false;
            foreach (MemberKillOutcomeEntry held in record.Outcomes)
            {
                if (!held.SameIdentity(epoch, issuer, intent)) continue;
                stage = held.Stage;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Records a stage of one granted kill, written and flushed before the next step runs. A new intent may start as
        /// Started (the death is about to run) or as TargetRefused (nothing will run); Started moves once to Executed or
        /// TargetRefused; a terminal stage never changes. The write drops every row of another epoch. A full table
        /// refuses and evicts nothing, so a decided intent is never forgotten to make room.
        /// </summary>
        public bool TryRecord(ulong epoch, ulong issuer, ulong intent, MemberKillStage stage, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            if (record == null) return Refuse(MemberLocalStateFailure.Unbound, out failure);
            if (keptNewer) return Refuse(MemberLocalStateFailure.NewerFormat, out failure);
            var entry = new MemberKillOutcomeEntry(epoch, issuer, intent, stage);
            if (!entry.IsWellFormed) return Refuse(MemberLocalStateFailure.InvalidKillOutcome, out failure);
            MemberKillRecord candidate = record.Clone();
            candidate.Outcomes.RemoveAll(held => held.Epoch != epoch);
            int index = -1;
            for (int i = 0; i < candidate.Outcomes.Count; i++)
                if (candidate.Outcomes[i].SameIdentity(epoch, issuer, intent)) { index = i; break; }
            if (index < 0)
            {
                if (stage == MemberKillStage.Executed) return Refuse(MemberLocalStateFailure.InvalidKillOutcome, out failure);
                if (candidate.Outcomes.Count >= MemberKillCodec.MaximumOutcomes)
                    return Refuse(MemberLocalStateFailure.KillOutcomesFull, out failure);
                candidate.Outcomes.Add(entry);
            }
            else
            {
                if (candidate.Outcomes[index].Stage != MemberKillStage.Started || stage == MemberKillStage.Started)
                    return Refuse(MemberLocalStateFailure.DuplicateKillOutcome, out failure);
                candidate.Outcomes[index] = entry;
            }
            return Commit(candidate, out failure);
        }

        private bool Commit(MemberKillRecord candidate, out MemberLocalStateFailure failure)
        {
            failure = MemberLocalStateFailure.None;
            byte[] bytes;
            if (!MemberKillCodec.TryEncode(candidate, out bytes))
            {
                failure = MemberLocalStateFailure.Malformed;
                return false;
            }
            try
            {
                MemberLocalStateStore.WriteAtomic(path, bytes);
            }
            catch (Exception ex)
            {
                failure = MemberLocalStateFailure.StorageFailure;
                Report("write", "Member kill file was not written: " + ex.Message);
                return false;
            }
            record = candidate;
            return true;
        }

        private bool Refuse(MemberLocalStateFailure reason, out MemberLocalStateFailure failure)
        {
            failure = reason;
            if (reason == MemberLocalStateFailure.NewerFormat)
                Report("newer-write", "Member kill file not written: its file has another format version and is left untouched");
            return false;
        }

        private void Report(string key, string message)
        {
            if (!reported.Add(key)) return;
            if (log != null) log(message);
        }
    }
}
