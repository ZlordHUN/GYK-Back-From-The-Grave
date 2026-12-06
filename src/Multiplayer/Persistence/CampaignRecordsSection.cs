using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>One removal the host recorded: a wire key, the campaign revision it applies at, and its class.</summary>
    public readonly struct CampaignTombstone
    {
        public CampaignTombstone(string key, ulong revision, byte recordClass)
        {
            Key = key;
            Revision = revision;
            RecordClass = recordClass;
        }

        public string Key { get; }
        public ulong Revision { get; }
        public byte RecordClass { get; }
    }

    /// <summary>One personal death penalty the host applied: the victim, its death number and nonce, and the verdict.</summary>
    public readonly struct CampaignDeathVerdict
    {
        public CampaignDeathVerdict(ulong victimSteamId, uint deathCounter, ulong nonce, byte verdict)
        {
            VictimSteamId = victimSteamId;
            DeathCounter = deathCounter;
            Nonce = nonce;
            Verdict = verdict;
        }

        public ulong VictimSteamId { get; }
        public uint DeathCounter { get; }
        public ulong Nonce { get; }
        public byte Verdict { get; }
    }

    /// <summary>
    /// One drop the host collected: the drop id (printable ASCII, at most 128 bytes), the drop ordinal, the winner
    /// Steam ID, the outcome (1 for collected) and the campaign revision the host applied it at.
    /// </summary>
    public readonly struct CampaignDropReceipt
    {
        public CampaignDropReceipt(string dropId, uint ordinal, ulong winnerSteamId, byte outcome, ulong revision)
            : this(dropId, ordinal, winnerSteamId, outcome, revision, string.Empty, 0)
        {
        }

        /// <summary>
        /// Phase D d-drop3. A reservation row also names the item and its value, so a restored reservation can still judge
        /// the winner's collect. Other rows carry an empty item and zero value.
        /// </summary>
        public CampaignDropReceipt(string dropId, uint ordinal, ulong winnerSteamId, byte outcome, ulong revision,
            string itemId, int itemValue)
            : this(dropId, ordinal, winnerSteamId, outcome, revision, itemId, itemValue, 0UL)
        {
        }

        /// <summary>
        /// d-wgo7b. A partially collected row also names the attempt it was granted in; its item value is the count taken.
        /// Other rows carry attempt zero.
        /// </summary>
        public CampaignDropReceipt(string dropId, uint ordinal, ulong winnerSteamId, byte outcome, ulong revision,
            string itemId, int itemValue, ulong attempt)
            : this(dropId, ordinal, winnerSteamId, outcome, revision, itemId, itemValue, attempt, 0)
        {
        }

        /// <summary>
        /// d-wgo7c. A partially collected row also states the remainder left on the ground after its collect. Other rows
        /// carry zero.
        /// </summary>
        public CampaignDropReceipt(string dropId, uint ordinal, ulong winnerSteamId, byte outcome, ulong revision,
            string itemId, int itemValue, ulong attempt, int remaining)
        {
            DropId = dropId;
            Ordinal = ordinal;
            WinnerSteamId = winnerSteamId;
            Outcome = outcome;
            Revision = revision;
            ItemId = itemId ?? string.Empty;
            ItemValue = itemValue;
            Attempt = attempt;
            Remaining = remaining;
        }

        public string DropId { get; }
        public uint Ordinal { get; }
        public ulong WinnerSteamId { get; }
        public byte Outcome { get; }
        public ulong Revision { get; }
        public string ItemId { get; }
        public int ItemValue { get; }
        /// <summary>d-wgo7b: the attempt of a partially collected row; zero for every other row.</summary>
        public ulong Attempt { get; }
        /// <summary>d-wgo7c: the remainder of a partially collected row after its collect; zero for every other row.</summary>
        public int Remaining { get; }
    }

    /// <summary>
    /// One autopsy part move: the body's unique ID, the 32-byte part digest, the craft job and the state (1 Running,
    /// 2 Applied, 3 Unknown, 4 Abandoned). A part leaves a body once: Running reads as Unknown after a restart and is never re-run.
    /// </summary>
    public readonly struct CampaignCraftEffect
    {
        public CampaignCraftEffect(ulong jobId, byte[] partDigest, ulong bodyUniqueId, byte state)
        {
            JobId = jobId;
            PartDigest = partDigest;
            BodyUniqueId = bodyUniqueId;
            State = state;
        }

        public ulong JobId { get; }
        public byte[] PartDigest { get; }
        public ulong BodyUniqueId { get; }
        public byte State { get; }
    }

    /// <summary>
    /// One build placement receipt: the builder's Steam ID, the operation ID, the reservation state (1 Reserved, 2 Placed,
    /// 3 Refused), the canonical object ID (printable ASCII, empty unless Placed) and the refusal code (zero unless
    /// Refused). The host decides any refund from this receipt.
    /// </summary>
    public readonly struct CampaignBuildPlacement
    {
        public CampaignBuildPlacement(ulong builderSteamId, ulong operationId, byte state, string objectId, ushort refusalCode)
        {
            BuilderSteamId = builderSteamId;
            OperationId = operationId;
            State = state;
            ObjectId = objectId;
            RefusalCode = refusalCode;
        }

        public ulong BuilderSteamId { get; }
        public ulong OperationId { get; }
        public byte State { get; }
        public string ObjectId { get; }
        public ushort RefusalCode { get; }
    }

    /// <summary>
    /// The host-owned records of a campaign that the checkpoint carries in the <c>GKRS</c> section of the
    /// obligations bundle (section 3.2 of the save design: floor, tombstones, death ledger and watermark, and the
    /// protective lists: drop receipts, craft effects and build placements). The section has its own version byte,
    /// so a later record list adds to it without a bundle bump. Version 1 holds the first four lists only and is
    /// written whenever the protective lists are empty, so every earlier section keeps its exact bytes.
    /// <para>
    /// The records are campaign state the host owns. They are immutable and canonical: every list is sorted
    /// (tombstones by key, death verdicts by victim, death number, then nonce; drop receipts by drop id; craft
    /// effects by job then digest; build placements by builder Steam ID then operation), duplicates are refused, and every
    /// count has a bound. Non-empty content needs a <see cref="Floor"/>, the first campaign revision that carries
    /// records; a record set with no content and no floor is empty and is not written. Below the floor an absent
    /// record means "unknown", not "not removed" (a save from before the records existed).
    /// </para>
    /// <para>
    /// Layout (all integers little-endian): magic <c>GKRS</c>, the section version byte (1, or 2 when a protective
    /// list is non-empty), the campaign GUID, the floor (UInt64), the tombstone truncation flag (one byte, 0 or 1)
    /// and mark (UInt64, zero when the flag is 0), the tombstone count (UInt32) and entries (key length byte, the key
    /// as printable ASCII, revision UInt64, class byte), the death verdict count (UInt32) and entries (victim UInt64,
    /// death number UInt32 from 1 to Int32.MaxValue, nonce UInt64, verdict byte), the applied-day watermark (Int32,
    /// zero when nothing has been applied), the partial-day count (one byte) and the partial days (Int32, ascending,
    /// each below the watermark). Version 2 then carries the drop receipt count (UInt32) and entries (key length
    /// byte, drop id as printable ASCII, ordinal UInt32, winner UInt64, outcome byte, revision UInt64), the craft
    /// effect count (UInt32) and entries (job UInt64, part digest 32 bytes, body UInt64, state byte), and the build
    /// placement count (UInt32) and entries (builder Steam ID UInt64, operation UInt64, state byte, object ID length byte,
    /// object ID as printable ASCII, refusal code UInt16). The bundle's checksum covers the section.
    /// </para>
    /// </summary>
    public sealed class CampaignRecords
    {
        /// <summary>The version a section with only the first four lists is written with.</summary>
        public const byte SectionVersion = 1;

        /// <summary>The version a section with any protective list is written with.</summary>
        public const byte ProtectiveSectionVersion = 2;

        public const int MaximumTombstones = 4096;
        public const int MaximumDeathVerdicts = 4096;
        public const int MaximumPartialDays = 8;
        public const int MaximumTombstoneKeyBytes = 64;
        public const int MaximumDropReceipts = 4096;
        public const int MaximumCraftEffects = 512;
        // The codec bound on the whole build placement list: awaiting rows plus settled rows that the published head does
        // not hold yet. It equals the drop receipt bound.
        public const int MaximumBuildPlacements = 4096;
        // The behaviour bound: at most this many reservations may await their outcome at once. Settled rows never count.
        public const int MaximumAwaitingBuildPlacements = 64;
        public const int MaximumDropIdBytes = 128;
        public const int MaximumObjectIdBytes = 64;
        public const int CraftDigestBytes = 32;
        public const int MaximumEncodedBytes = 1024 * 1024;
        public const byte TombstoneClassRemoval = 1;
        public const byte DeathVerdictApplied = 1;
        public const byte DropOutcomeCollected = 1;
        /// <summary>Phase D d-drop3: the host granted the drop to the winner; a reservation survives the winner's departure.</summary>
        public const byte DropOutcomeReserved = 2;
        /// <summary>Phase D d-drop3: an unawarded grant was retired; the drop is claimable again.</summary>
        public const byte DropOutcomeReleased = 3;
        /// <summary>d-wgo7b: the drop was partly collected in one attempt; the drop stays with its remainder. Never a collected drop.</summary>
        public const byte DropOutcomePartial = 4;
        public const int MaximumDropItemIdBytes = 128;
        public const byte CraftStateRunning = 1;
        public const byte CraftStateApplied = 2;
        public const byte CraftStateUnknown = 3;
        public const byte CraftStateAbandoned = 4;
        public const byte PlacementStateReserved = 1;
        public const byte PlacementStatePlaced = 2;
        public const byte PlacementStateRefused = 3;
        private static readonly byte[] SectionMagic = { (byte)'G', (byte)'K', (byte)'R', (byte)'S' };
        private const int FixedOverhead = 4 + 1 + 16 + 8 + 1 + 8 + 4 + 4 + 4 + 1;
        private const int ProtectiveCountOverhead = 3 * 4;

        private readonly IReadOnlyList<CampaignTombstone> tombstones;
        private readonly IReadOnlyList<CampaignDeathVerdict> deathVerdicts;
        private readonly IReadOnlyList<int> partialDays;
        private readonly IReadOnlyList<CampaignDropReceipt> dropReceipts;
        private readonly IReadOnlyList<CampaignCraftEffect> craftEffects;
        private readonly IReadOnlyList<CampaignBuildPlacement> buildPlacements;

        private CampaignRecords(Guid campaignId, ulong floor, bool hasTombstoneTruncation,
            ulong tombstoneTruncatedBeforeRevision, IReadOnlyList<CampaignTombstone> tombstones,
            IReadOnlyList<CampaignDeathVerdict> deathVerdicts, int watermarkDay,
            IReadOnlyList<int> partialDays, IReadOnlyList<CampaignDropReceipt> dropReceipts,
            IReadOnlyList<CampaignCraftEffect> craftEffects,
            IReadOnlyList<CampaignBuildPlacement> buildPlacements)
        {
            CampaignId = campaignId;
            Floor = floor;
            HasTombstoneTruncation = hasTombstoneTruncation;
            TombstoneTruncatedBeforeRevision = tombstoneTruncatedBeforeRevision;
            this.tombstones = tombstones;
            this.deathVerdicts = deathVerdicts;
            WatermarkDay = watermarkDay;
            this.partialDays = partialDays;
            this.dropReceipts = dropReceipts;
            this.craftEffects = craftEffects;
            this.buildPlacements = buildPlacements;
        }

        public Guid CampaignId { get; }

        /// <summary>The first campaign revision that carries records. Zero only while the set is empty.</summary>
        public ulong Floor { get; }

        /// <summary>True once the host's removal ledger has dropped a record to make room.</summary>
        public bool HasTombstoneTruncation { get; }

        /// <summary>The ledger's truncation mark: no complete removal list can be given below it. Zero when none.</summary>
        public ulong TombstoneTruncatedBeforeRevision { get; }

        public IReadOnlyList<CampaignTombstone> Tombstones => tombstones;
        public IReadOnlyList<CampaignDeathVerdict> DeathVerdicts => deathVerdicts;

        /// <summary>The host's applied-day watermark: every day below it has had its transition recorded. Zero when none.</summary>
        public int WatermarkDay { get; }

        /// <summary>Days below the watermark whose transition ended partway. They are never retried.</summary>
        public IReadOnlyList<int> PartialDays => partialDays;

        /// <summary>The drops the host collected, sorted by drop id.</summary>
        public IReadOnlyList<CampaignDropReceipt> DropReceipts => dropReceipts;

        /// <summary>The autopsy part moves the host recorded, sorted by job then digest.</summary>
        public IReadOnlyList<CampaignCraftEffect> CraftEffects => craftEffects;

        /// <summary>The build placement receipts the host recorded, sorted by builder Steam ID then operation.</summary>
        public IReadOnlyList<CampaignBuildPlacement> BuildPlacements => buildPlacements;

        /// <summary>True when any protective list (version 2) is non-empty.</summary>
        public bool HasProtective => dropReceipts.Count > 0 || craftEffects.Count > 0 || buildPlacements.Count > 0;

        public bool IsEmpty => Floor == 0UL && !HasTombstoneTruncation && tombstones.Count == 0 &&
            deathVerdicts.Count == 0 && WatermarkDay == 0 && partialDays.Count == 0 && !HasProtective;

        public static CampaignRecords Empty(Guid campaignId) =>
            new CampaignRecords(campaignId, 0UL, false, 0UL, new CampaignTombstone[0],
                new CampaignDeathVerdict[0], 0, new int[0], new CampaignDropReceipt[0],
                new CampaignCraftEffect[0], new CampaignBuildPlacement[0]);

        /// <summary>
        /// Creates a canonical record set with the first four lists. Protective lists are empty.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong floor, bool hasTombstoneTruncation,
            ulong tombstoneTruncatedBeforeRevision, IReadOnlyList<CampaignTombstone> tombstones,
            IReadOnlyList<CampaignDeathVerdict> deathVerdicts, int watermarkDay,
            IReadOnlyList<int> partialDays, out CampaignRecords records,
            out CampaignObligationsFailure failure)
            => TryCreate(campaignId, floor, hasTombstoneTruncation, tombstoneTruncatedBeforeRevision,
                tombstones, deathVerdicts, watermarkDay, partialDays, new CampaignDropReceipt[0],
                new CampaignCraftEffect[0], new CampaignBuildPlacement[0], out records, out failure);

        /// <summary>
        /// Creates a canonical record set. Every list must already be in canonical order; an unsorted or
        /// duplicate entry is refused rather than repaired, so the caller sees exactly what it wrote.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong floor, bool hasTombstoneTruncation,
            ulong tombstoneTruncatedBeforeRevision, IReadOnlyList<CampaignTombstone> tombstones,
            IReadOnlyList<CampaignDeathVerdict> deathVerdicts, int watermarkDay,
            IReadOnlyList<int> partialDays, IReadOnlyList<CampaignDropReceipt> dropReceipts,
            IReadOnlyList<CampaignCraftEffect> craftEffects,
            IReadOnlyList<CampaignBuildPlacement> buildPlacements,
            out CampaignRecords records, out CampaignObligationsFailure failure)
        {
            records = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (campaignId == Guid.Empty || tombstones == null || deathVerdicts == null || partialDays == null ||
                dropReceipts == null || craftEffects == null || buildPlacements == null)
                return false;
            if (!hasTombstoneTruncation && tombstoneTruncatedBeforeRevision != 0UL) return false;
            if (watermarkDay < 0) return false;
            if (tombstones.Count > MaximumTombstones || deathVerdicts.Count > MaximumDeathVerdicts ||
                partialDays.Count > MaximumPartialDays || dropReceipts.Count > MaximumDropReceipts ||
                craftEffects.Count > MaximumCraftEffects || buildPlacements.Count > MaximumBuildPlacements)
            {
                failure = CampaignObligationsFailure.TooManyRecords;
                return false;
            }
            for (int i = 0; i < tombstones.Count; i++)
            {
                CampaignTombstone entry = tombstones[i];
                if (!IsAsciiKey(entry.Key, MaximumTombstoneKeyBytes) || entry.RecordClass != TombstoneClassRemoval) return false;
                if (i > 0 && string.CompareOrdinal(tombstones[i - 1].Key, entry.Key) >= 0) return false;
            }
            for (int i = 0; i < deathVerdicts.Count; i++)
            {
                CampaignDeathVerdict entry = deathVerdicts[i];
                if (entry.VictimSteamId == 0UL || entry.DeathCounter < 1U ||
                    entry.DeathCounter > int.MaxValue || entry.Verdict != DeathVerdictApplied) return false;
                if (i > 0 && CompareDeath(deathVerdicts[i - 1], entry) >= 0) return false;
            }
            int previousDay = -1;
            for (int i = 0; i < partialDays.Count; i++)
            {
                int day = partialDays[i];
                if (day < 0 || day >= watermarkDay || day <= previousDay) return false;
                previousDay = day;
            }
            for (int i = 0; i < dropReceipts.Count; i++)
            {
                CampaignDropReceipt entry = dropReceipts[i];
                if (!IsAsciiKey(entry.DropId, MaximumDropIdBytes) || entry.Ordinal < 1U ||
                    entry.Outcome < DropOutcomeCollected || entry.Outcome > DropOutcomePartial) return false;
                if (entry.Outcome == DropOutcomeReserved || entry.Outcome == DropOutcomePartial)
                {
                    if (!IsAsciiKey(entry.ItemId, MaximumDropItemIdBytes) || entry.ItemValue <= 0) return false;
                    if (entry.Outcome == DropOutcomePartial ? entry.Attempt == 0UL : entry.Attempt != 0UL) return false;
                    if (entry.Outcome == DropOutcomePartial ? entry.Remaining <= 0 : entry.Remaining != 0) return false;
                }
                else if (entry.ItemId.Length != 0 || entry.ItemValue != 0 || entry.Attempt != 0UL || entry.Remaining != 0) return false;
                if (i > 0 && string.CompareOrdinal(dropReceipts[i - 1].DropId, entry.DropId) >= 0) return false;
            }
            for (int i = 0; i < craftEffects.Count; i++)
            {
                CampaignCraftEffect entry = craftEffects[i];
                if (entry.JobId == 0UL || entry.PartDigest == null || entry.PartDigest.Length != CraftDigestBytes ||
                    entry.State < CraftStateRunning || entry.State > CraftStateAbandoned) return false;
                if (i > 0 && CompareCraft(craftEffects[i - 1], entry) >= 0) return false;
            }
            for (int i = 0; i < buildPlacements.Count; i++)
            {
                CampaignBuildPlacement entry = buildPlacements[i];
                if (entry.BuilderSteamId == 0UL || entry.OperationId == 0UL || !PlacementShapeIsValid(entry)) return false;
                if (i > 0 && ComparePlacement(buildPlacements[i - 1], entry) >= 0) return false;
            }
            // Content with no floor has no revision that carries it. A floor with no content is allowed.
            bool hasContent = hasTombstoneTruncation || tombstones.Count > 0 || deathVerdicts.Count > 0 ||
                watermarkDay > 0 || partialDays.Count > 0 || dropReceipts.Count > 0 ||
                craftEffects.Count > 0 || buildPlacements.Count > 0;
            if (floor == 0UL && hasContent)
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            records = new CampaignRecords(campaignId, floor, hasTombstoneTruncation,
                tombstoneTruncatedBeforeRevision, new List<CampaignTombstone>(tombstones).AsReadOnly(),
                new List<CampaignDeathVerdict>(deathVerdicts).AsReadOnly(), watermarkDay,
                new List<int>(partialDays).AsReadOnly(),
                new List<CampaignDropReceipt>(dropReceipts).AsReadOnly(),
                new List<CampaignCraftEffect>(craftEffects).AsReadOnly(),
                new List<CampaignBuildPlacement>(buildPlacements).AsReadOnly());
            failure = CampaignObligationsFailure.None;
            return true;
        }

        /// <summary>The same records, for a fork that keeps them under its own campaign.</summary>
        public CampaignRecords WithCampaign(Guid campaignId)
        {
            if (campaignId == CampaignId) return this;
            return new CampaignRecords(campaignId, Floor, HasTombstoneTruncation,
                TombstoneTruncatedBeforeRevision, tombstones, deathVerdicts, WatermarkDay, partialDays,
                dropReceipts, craftEffects, buildPlacements);
        }

        /// <summary>
        /// The same tombstones at the new session base: the oldest keeps the base and each later one is one
        /// higher, so the order that eviction uses survives. Every other record is unchanged. The truncation
        /// mark becomes the base when a record was ever dropped, because removals below the base are no longer
        /// known to this session.
        /// </summary>
        public bool TryRestampTombstones(ulong sessionBase, out CampaignRecords restamped,
            out CampaignObligationsFailure failure)
        {
            restamped = null;
            failure = CampaignObligationsFailure.TooManyRecords;
            if (tombstones.Count > 0 && sessionBase > ulong.MaxValue - (ulong)(tombstones.Count - 1)) return false;
            // Eviction order is the order of revisions, ties broken by key. Ranks keep that order exactly.
            var byRevision = new List<CampaignTombstone>(tombstones);
            byRevision.Sort((a, b) => a.Revision != b.Revision
                ? a.Revision.CompareTo(b.Revision)
                : string.CompareOrdinal(a.Key, b.Key));
            var moved = new List<CampaignTombstone>(byRevision.Count);
            for (int i = 0; i < byRevision.Count; i++)
                moved.Add(new CampaignTombstone(byRevision[i].Key, sessionBase + (ulong)i,
                    byRevision[i].RecordClass));
            // The canonical order on disk is by key.
            moved.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            ulong mark = HasTombstoneTruncation ? sessionBase : 0UL;
            return TryCreate(CampaignId, Floor, HasTombstoneTruncation, mark, moved, deathVerdicts, WatermarkDay,
                partialDays, dropReceipts, craftEffects, buildPlacements, out restamped, out failure);
        }

        /// <summary>Whether a removal recorded at <paramref name="revision"/> is known to a set with this floor.</summary>
        public bool KnowsRevision(ulong revision) => Floor != 0UL && revision >= Floor;

        /// <summary>
        /// Phase D d-drop3. The drop-row moves the fold accepts over an existing row: a Reserved row ends as Collected or
        /// Released, a Released row is reserved again or collected by the host's own pickup. Anything else is refused.
        /// </summary>
        internal static bool IsDropForward(byte from, byte to)
        {
            if (from == DropOutcomeReserved) return to == DropOutcomeCollected || to == DropOutcomeReleased;
            if (from == DropOutcomeReleased) return to == DropOutcomeReserved || to == DropOutcomeCollected;
            return false;
        }

        /// <summary>
        /// Whether this set holds every protective entry of <paramref name="pending"/> at its state or later.
        /// Used by the retirement proof: a pending record is retired only once a published head holds it.
        /// </summary>
        public bool CoversProtective(CampaignRecords pending)
        {
            if (pending == null || !pending.TrySingleEntry(out byte kind, out string key, out byte state)) return false;
            switch (kind)
            {
                case 1:
                    // Covered when the head holds the same drop from the same winner at this row's state or later, at a
                    // revision no earlier than the pending row's. A Reserved row is covered by its Collected or Released
                    // end; a Collected or Released row only by its own outcome.
                    CampaignDropReceipt row = pending.dropReceipts[0];
                    foreach (CampaignDropReceipt entry in dropReceipts)
                    {
                        if (entry.DropId != key || entry.WinnerSteamId != row.WinnerSteamId) continue;
                        if (entry.Revision >= row.Revision &&
                            (entry.Outcome == row.Outcome ||
                             (row.Outcome == DropOutcomeReserved && entry.Outcome != DropOutcomeReserved)))
                            return true;
                    }
                    return false;
                case 2:
                    foreach (CampaignCraftEffect entry in craftEffects)
                        if (CraftKey(entry) == key && entry.State >= state) return true;
                    return false;
                case 3:
                    foreach (CampaignBuildPlacement entry in buildPlacements)
                        if (PlacementKey(entry) == key && entry.State >= state) return true;
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Wraps one protective entry as a single-entry set, the body of a pending protective append. The floor is a
        /// placeholder; <see cref="TryFold"/> sets the real floor from the head.
        /// </summary>
        public static bool TryWrapDrop(Guid campaignId, CampaignDropReceipt entry, out CampaignRecords wrapped)
            => TryWrap(campaignId, new[] { entry }, new CampaignCraftEffect[0], new CampaignBuildPlacement[0], out wrapped);

        public static bool TryWrapCraft(Guid campaignId, CampaignCraftEffect entry, out CampaignRecords wrapped)
            => TryWrap(campaignId, new CampaignDropReceipt[0], new[] { entry }, new CampaignBuildPlacement[0], out wrapped);

        public static bool TryWrapPlacement(Guid campaignId, CampaignBuildPlacement entry, out CampaignRecords wrapped)
            => TryWrap(campaignId, new CampaignDropReceipt[0], new CampaignCraftEffect[0], new[] { entry }, out wrapped);

        private static bool TryWrap(Guid campaignId, IReadOnlyList<CampaignDropReceipt> drops,
            IReadOnlyList<CampaignCraftEffect> crafts, IReadOnlyList<CampaignBuildPlacement> placements,
            out CampaignRecords wrapped)
        {
            wrapped = null;
            return TryCreate(campaignId, 1UL, false, 0UL, new CampaignTombstone[0], new CampaignDeathVerdict[0],
                0, new int[0], drops, crafts, placements, out wrapped, out _) && wrapped != null;
        }

        /// <summary>
        /// The one protective entry of a single-entry set: 1 drop, 2 craft effect or 3 build placement. False for any
        /// set with other content or with two entries.
        /// </summary>
        public bool TrySingleEntry(out byte kind, out string key, out byte state)
        {
            kind = 0;
            key = null;
            state = 0;
            int total = dropReceipts.Count + craftEffects.Count + buildPlacements.Count;
            if (total != 1 || tombstones.Count != 0 || deathVerdicts.Count != 0 || partialDays.Count != 0 ||
                WatermarkDay != 0 || HasTombstoneTruncation) return false;
            if (dropReceipts.Count == 1)
            {
                kind = 1;
                key = dropReceipts[0].DropId;
                state = dropReceipts[0].Outcome;
            }
            else if (craftEffects.Count == 1)
            {
                kind = 2;
                key = CraftKey(craftEffects[0]);
                state = craftEffects[0].State;
            }
            else
            {
                kind = 3;
                key = PlacementKey(buildPlacements[0]);
                state = buildPlacements[0].State;
            }
            return true;
        }

        /// <summary>
        /// The protective lists of <paramref name="head"/> with every pending single-entry set folded in, in order.
        /// A pending entry is accepted only when its key is new, or when it moves the state of an existing key
        /// forward (craft Running to Applied, placement Reserved to Placed or Refused). A drop collected twice,
        /// a repeated state or a backward move is refused. Every other list is the head's. A head with no floor
        /// takes <paramref name="nextRevision"/> as its floor once a pending entry is folded in.
        /// </summary>
        public static bool TryFold(CampaignRecords head, IReadOnlyList<CampaignRecords> pending, ulong nextRevision,
            out CampaignRecords folded, out CampaignObligationsFailure failure)
            => TryFoldCore(head, pending, nextRevision, null, out folded, out failure);

        /// <summary>
        /// Folds records while allowing a key to be reused only when the old receipt is an exact member of the
        /// current load's receipt snapshot. The snapshot is process-local lifetime evidence and does not alter the
        /// persisted revision or codec semantics.
        /// </summary>
        public static bool TryFold(CampaignRecords head, IReadOnlyList<CampaignRecords> pending, ulong nextRevision,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            out CampaignRecords folded, out CampaignObligationsFailure failure)
            => TryFoldCore(head, pending, nextRevision,
                (previous, next) => ContainsExactDropReceipt(expiredDropReceipts, previous),
                out folded, out failure);

        private static bool TryFoldCore(CampaignRecords head, IReadOnlyList<CampaignRecords> pending, ulong nextRevision,
            Func<CampaignDropReceipt, CampaignDropReceipt, bool> mayReplaceDrop,
            out CampaignRecords folded, out CampaignObligationsFailure failure)
        {
            folded = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (head == null || pending == null) return false;
            if (pending.Count == 0)
            {
                folded = head;
                failure = CampaignObligationsFailure.None;
                return true;
            }
            var drops = new List<CampaignDropReceipt>(head.dropReceipts);
            var crafts = new List<CampaignCraftEffect>(head.craftEffects);
            var placements = new List<CampaignBuildPlacement>(head.buildPlacements);
            foreach (CampaignRecords entry in pending)
            {
                if (entry == null || entry.CampaignId != head.CampaignId ||
                    !entry.TrySingleEntry(out byte kind, out string key, out byte state)) return false;
                if (kind == 1)
                {
                    CampaignDropReceipt row = entry.dropReceipts[0];
                    int index = drops.FindIndex(d => d.DropId == key);
                    if (index < 0) drops.Add(row);
                    else if (mayReplaceDrop != null && mayReplaceDrop(drops[index], row)) drops[index] = row;
                    else if (!IsDropForward(drops[index].Outcome, row.Outcome)) { failure = CampaignObligationsFailure.InvalidContainer; return false; }
                    else drops[index] = row;
                }
                else if (kind == 2)
                {
                    int index = crafts.FindIndex(c => CraftKey(c) == key);
                    if (index < 0) crafts.Add(entry.craftEffects[0]);
                    else if (!IsForward(2, crafts[index].State, state)) return false;
                    else crafts[index] = entry.craftEffects[0];
                }
                else
                {
                    int index = placements.FindIndex(p => PlacementKey(p) == key);
                    if (index < 0) placements.Add(entry.buildPlacements[0]);
                    else if (!IsForward(3, placements[index].State, state)) return false;
                    else placements[index] = entry.buildPlacements[0];
                }
            }
            drops.Sort((a, b) => string.CompareOrdinal(a.DropId, b.DropId));
            crafts.Sort(CompareCraft);
            placements.Sort(ComparePlacement);
            ulong floor = head.Floor != 0UL ? head.Floor : nextRevision;
            if (floor == 0UL) return false;
            if (!TryCreate(head.CampaignId, floor, head.HasTombstoneTruncation, head.TombstoneTruncatedBeforeRevision,
                    head.tombstones, head.deathVerdicts, head.WatermarkDay, head.partialDays,
                    drops, crafts, placements, out folded, out failure)) return false;
            return true;
        }

        internal static bool ContainsExactDropReceipt(IReadOnlyCollection<CampaignDropReceipt> rows,
            CampaignDropReceipt candidate)
        {
            if (rows == null) return false;
            foreach (CampaignDropReceipt row in rows)
                if (SameDropReceipt(row, candidate)) return true;
            return false;
        }

        internal static bool SameDropReceipt(CampaignDropReceipt left, CampaignDropReceipt right) =>
            left.DropId == right.DropId && left.Ordinal == right.Ordinal && left.WinnerSteamId == right.WinnerSteamId &&
            left.Outcome == right.Outcome && left.Revision == right.Revision && left.ItemId == right.ItemId &&
            left.ItemValue == right.ItemValue && left.Attempt == right.Attempt && left.Remaining == right.Remaining;

        private static bool IsForward(byte kind, byte before, byte after)
        {
            if (before != CraftStateRunning && before != PlacementStateReserved) return false;
            if (kind == 2) return after == CraftStateApplied || after == CraftStateAbandoned;
            return after == PlacementStatePlaced || after == PlacementStateRefused;
        }

        private static bool PlacementShapeIsValid(CampaignBuildPlacement entry)
        {
            if (!IsAsciiKey(entry.ObjectId ?? string.Empty, MaximumObjectIdBytes, allowEmpty: true)) return false;
            bool hasObject = !string.IsNullOrEmpty(entry.ObjectId);
            switch (entry.State)
            {
                case PlacementStateReserved: return !hasObject && entry.RefusalCode == 0;
                case PlacementStatePlaced: return hasObject && entry.RefusalCode == 0;
                case PlacementStateRefused: return !hasObject && entry.RefusalCode != 0;
                default: return false;
            }
        }

        internal static string CraftKey(CampaignCraftEffect entry) =>
            entry.JobId.ToString("X16", System.Globalization.CultureInfo.InvariantCulture) + ":" +
            BitConverter.ToString(entry.PartDigest ?? new byte[0]);

        internal static string PlacementKey(CampaignBuildPlacement entry) =>
            entry.BuilderSteamId.ToString("X16", System.Globalization.CultureInfo.InvariantCulture) + ":" +
            entry.OperationId.ToString("X16", System.Globalization.CultureInfo.InvariantCulture);

        public static bool TryEncode(CampaignRecords records, out byte[] bytes, out CampaignObligationsFailure failure)
        {
            bytes = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (records == null || records.IsEmpty) return false;
            if (!TryMeasure(records, out int expected)) return false;
            try
            {
                using (var stream = new MemoryStream(expected))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(SectionMagic);
                    writer.Write(records.HasProtective ? ProtectiveSectionVersion : SectionVersion);
                    DurableOperationEncoding.WriteGuid(writer, records.CampaignId);
                    writer.Write(records.Floor);
                    writer.Write((byte)(records.HasTombstoneTruncation ? 1 : 0));
                    writer.Write(records.TombstoneTruncatedBeforeRevision);
                    writer.Write((uint)records.tombstones.Count);
                    foreach (CampaignTombstone entry in records.tombstones)
                    {
                        byte[] key = Encoding.ASCII.GetBytes(entry.Key);
                        writer.Write((byte)key.Length);
                        writer.Write(key);
                        writer.Write(entry.Revision);
                        writer.Write(entry.RecordClass);
                    }
                    writer.Write((uint)records.deathVerdicts.Count);
                    foreach (CampaignDeathVerdict entry in records.deathVerdicts)
                    {
                        writer.Write(entry.VictimSteamId);
                        writer.Write(entry.DeathCounter);
                        writer.Write(entry.Nonce);
                        writer.Write(entry.Verdict);
                    }
                    writer.Write(records.WatermarkDay);
                    writer.Write((byte)records.partialDays.Count);
                    foreach (int day in records.partialDays) writer.Write(day);
                    if (records.HasProtective)
                    {
                        writer.Write((uint)records.dropReceipts.Count);
                        foreach (CampaignDropReceipt entry in records.dropReceipts)
                        {
                            byte[] id = Encoding.ASCII.GetBytes(entry.DropId);
                            writer.Write((byte)id.Length);
                            writer.Write(id);
                            writer.Write(entry.Ordinal);
                            writer.Write(entry.WinnerSteamId);
                            writer.Write(entry.Outcome);
                            if (entry.Outcome == DropOutcomeReserved || entry.Outcome == DropOutcomePartial)
                            {
                                byte[] item = Encoding.ASCII.GetBytes(entry.ItemId);
                                writer.Write((byte)item.Length);
                                writer.Write(item);
                                writer.Write(entry.ItemValue);
                            }
                            if (entry.Outcome == DropOutcomePartial) writer.Write(entry.Remaining);
                            if (entry.Outcome == DropOutcomePartial) writer.Write(entry.Attempt);
                            writer.Write(entry.Revision);
                        }
                        writer.Write((uint)records.craftEffects.Count);
                        foreach (CampaignCraftEffect entry in records.craftEffects)
                        {
                            writer.Write(entry.JobId);
                            writer.Write(entry.PartDigest);
                            writer.Write(entry.BodyUniqueId);
                            writer.Write(entry.State);
                        }
                        writer.Write((uint)records.buildPlacements.Count);
                        foreach (CampaignBuildPlacement entry in records.buildPlacements)
                        {
                            byte[] object_ = Encoding.ASCII.GetBytes(entry.ObjectId ?? string.Empty);
                            writer.Write(entry.BuilderSteamId);
                            writer.Write(entry.OperationId);
                            writer.Write(entry.State);
                            writer.Write((byte)object_.Length);
                            writer.Write(object_);
                            writer.Write(entry.RefusalCode);
                        }
                    }
                    writer.Flush();
                    bytes = stream.ToArray();
                }
                if (bytes.Length != expected || bytes.Length > MaximumEncodedBytes)
                {
                    bytes = null;
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
                failure = CampaignObligationsFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
        }

        /// <summary>The encoded length of a non-empty set, or zero when it cannot be encoded.</summary>
        internal static bool TryMeasure(CampaignRecords records, out int encodedLength)
        {
            encodedLength = 0;
            if (records == null || records.IsEmpty) return false;
            long total = FixedOverhead + (long)records.partialDays.Count * 4;
            foreach (CampaignTombstone entry in records.tombstones)
                total += 1 + Encoding.ASCII.GetByteCount(entry.Key) + 8 + 1;
            total += (long)records.deathVerdicts.Count * (8 + 4 + 8 + 1);
            if (records.HasProtective)
            {
                total += ProtectiveCountOverhead;
                foreach (CampaignDropReceipt entry in records.dropReceipts)
                    total += 1 + Encoding.ASCII.GetByteCount(entry.DropId) + 4 + 8 + 1 + 8 +
                        (entry.Outcome == DropOutcomeReserved || entry.Outcome == DropOutcomePartial
                            ? 1 + Encoding.ASCII.GetByteCount(entry.ItemId) + 4 : 0) +
                        (entry.Outcome == DropOutcomePartial ? 4 + 8 : 0);
                total += (long)records.craftEffects.Count * (8 + CraftDigestBytes + 8 + 1);
                foreach (CampaignBuildPlacement entry in records.buildPlacements)
                    total += 8 + 8 + 1 + 1 + Encoding.ASCII.GetByteCount(entry.ObjectId ?? string.Empty) + 2;
            }
            if (total > MaximumEncodedBytes) return false;
            encodedLength = (int)total;
            return true;
        }

        /// <summary>The encoded length of the section for this set, or zero when it is empty or unencodable.</summary>
        public static int EncodedLength(CampaignRecords records) =>
            TryMeasure(records, out int length) ? length : 0;

        public static bool TryDecode(byte[] bytes, out CampaignRecords records,
            out CampaignObligationsFailure failure)
        {
            records = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            if (bytes == null || bytes.Length < FixedOverhead || bytes.Length > MaximumEncodedBytes)
            {
                failure = bytes != null && bytes.Length > MaximumEncodedBytes
                    ? CampaignObligationsFailure.TooManyBytes
                    : CampaignObligationsFailure.MalformedPayload;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    byte[] magic = reader.ReadBytes(SectionMagic.Length);
                    if (!BytesEqual(magic, SectionMagic)) return false;
                    byte version = reader.ReadByte();
                    if (version != SectionVersion && version != ProtectiveSectionVersion)
                    {
                        failure = CampaignObligationsFailure.UnsupportedVersion;
                        return false;
                    }
                    Guid campaignId = DurableOperationEncoding.ReadGuid(reader);
                    ulong floor = reader.ReadUInt64();
                    byte truncationFlag = reader.ReadByte();
                    ulong truncationMark = reader.ReadUInt64();
                    if (truncationFlag > 1) return false;
                    uint tombstoneCount = reader.ReadUInt32();
                    if (tombstoneCount > MaximumTombstones)
                    {
                        failure = CampaignObligationsFailure.TooManyRecords;
                        return false;
                    }
                    var tombstones = new CampaignTombstone[tombstoneCount];
                    for (int i = 0; i < tombstones.Length; i++)
                    {
                        int keyLength = reader.ReadByte();
                        if (keyLength < 1 || keyLength > MaximumTombstoneKeyBytes) return false;
                        byte[] key = reader.ReadBytes(keyLength);
                        if (key.Length != keyLength) return false;
                        tombstones[i] = new CampaignTombstone(Encoding.ASCII.GetString(key),
                            reader.ReadUInt64(), reader.ReadByte());
                    }
                    uint deathCount = reader.ReadUInt32();
                    if (deathCount > MaximumDeathVerdicts)
                    {
                        failure = CampaignObligationsFailure.TooManyRecords;
                        return false;
                    }
                    var deaths = new CampaignDeathVerdict[deathCount];
                    for (int i = 0; i < deaths.Length; i++)
                    {
                        deaths[i] = new CampaignDeathVerdict(reader.ReadUInt64(), reader.ReadUInt32(),
                            reader.ReadUInt64(), reader.ReadByte());
                    }
                    int watermark = reader.ReadInt32();
                    int dayCount = reader.ReadByte();
                    if (dayCount > MaximumPartialDays) return false;
                    var days = new int[dayCount];
                    for (int i = 0; i < days.Length; i++) days[i] = reader.ReadInt32();
                    var drops = new CampaignDropReceipt[0];
                    var crafts = new CampaignCraftEffect[0];
                    var placements = new CampaignBuildPlacement[0];
                    if (version == ProtectiveSectionVersion)
                    {
                        uint dropCount = reader.ReadUInt32();
                        if (dropCount > MaximumDropReceipts)
                        {
                            failure = CampaignObligationsFailure.TooManyRecords;
                            return false;
                        }
                        drops = new CampaignDropReceipt[dropCount];
                        for (int i = 0; i < drops.Length; i++)
                        {
                            int idLength = reader.ReadByte();
                            if (idLength < 1 || idLength > MaximumDropIdBytes) return false;
                            byte[] id = reader.ReadBytes(idLength);
                            if (id.Length != idLength) return false;
                            string dropId = Encoding.ASCII.GetString(id);
                            uint ordinal = reader.ReadUInt32();
                            ulong winner = reader.ReadUInt64();
                            byte outcome = reader.ReadByte();
                            string itemId = string.Empty;
                            int itemValue = 0;
                            ulong attempt = 0UL;
                            int remaining = 0;
                            if (outcome == DropOutcomeReserved || outcome == DropOutcomePartial)
                            {
                                int itemLength = reader.ReadByte();
                                if (itemLength < 1 || itemLength > MaximumDropItemIdBytes) return false;
                                byte[] item = reader.ReadBytes(itemLength);
                                if (item.Length != itemLength) return false;
                                itemId = Encoding.ASCII.GetString(item);
                                itemValue = reader.ReadInt32();
                            }
                            if (outcome == DropOutcomePartial) remaining = reader.ReadInt32();
                            if (outcome == DropOutcomePartial) attempt = reader.ReadUInt64();
                            drops[i] = new CampaignDropReceipt(dropId, ordinal, winner, outcome, reader.ReadUInt64(),
                                itemId, itemValue, attempt, remaining);
                        }
                        uint craftCount = reader.ReadUInt32();
                        if (craftCount > MaximumCraftEffects)
                        {
                            failure = CampaignObligationsFailure.TooManyRecords;
                            return false;
                        }
                        crafts = new CampaignCraftEffect[craftCount];
                        for (int i = 0; i < crafts.Length; i++)
                        {
                            ulong job = reader.ReadUInt64();
                            byte[] digest = reader.ReadBytes(CraftDigestBytes);
                            if (digest.Length != CraftDigestBytes) return false;
                            crafts[i] = new CampaignCraftEffect(job, digest, reader.ReadUInt64(), reader.ReadByte());
                        }
                        uint placementCount = reader.ReadUInt32();
                        if (placementCount > MaximumBuildPlacements)
                        {
                            failure = CampaignObligationsFailure.TooManyRecords;
                            return false;
                        }
                        placements = new CampaignBuildPlacement[placementCount];
                        for (int i = 0; i < placements.Length; i++)
                        {
                            ulong builderSteamId = reader.ReadUInt64();
                            ulong operation = reader.ReadUInt64();
                            byte state = reader.ReadByte();
                            int objectLength = reader.ReadByte();
                            if (objectLength > MaximumObjectIdBytes) return false;
                            byte[] object_ = reader.ReadBytes(objectLength);
                            if (object_.Length != objectLength) return false;
                            placements[i] = new CampaignBuildPlacement(builderSteamId, operation, state,
                                Encoding.ASCII.GetString(object_), reader.ReadUInt16());
                        }
                    }
                    if (stream.Position != stream.Length) return false;
                    if (!TryCreate(campaignId, floor, truncationFlag == 1, truncationMark, tombstones, deaths,
                            watermark, days, drops, crafts, placements, out records, out failure))
                    {
                        records = null;
                        return false;
                    }
                    if (!TryEncode(records, out byte[] canonical, out _) || !BytesEqual(bytes, canonical))
                    {
                        records = null;
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    failure = CampaignObligationsFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                records = null;
                failure = CampaignObligationsFailure.MalformedPayload;
                return false;
            }
        }

        private static int CompareDeath(CampaignDeathVerdict left, CampaignDeathVerdict right)
        {
            if (left.VictimSteamId != right.VictimSteamId)
                return left.VictimSteamId < right.VictimSteamId ? -1 : 1;
            if (left.DeathCounter != right.DeathCounter)
                return left.DeathCounter < right.DeathCounter ? -1 : 1;
            if (left.Nonce != right.Nonce) return left.Nonce < right.Nonce ? -1 : 1;
            return 0;
        }

        private static int CompareCraft(CampaignCraftEffect left, CampaignCraftEffect right)
        {
            if (left.JobId != right.JobId) return left.JobId < right.JobId ? -1 : 1;
            for (int i = 0; i < CraftDigestBytes; i++)
                if (left.PartDigest[i] != right.PartDigest[i]) return left.PartDigest[i] < right.PartDigest[i] ? -1 : 1;
            return 0;
        }

        private static int ComparePlacement(CampaignBuildPlacement left, CampaignBuildPlacement right)
        {
            if (left.BuilderSteamId != right.BuilderSteamId) return left.BuilderSteamId < right.BuilderSteamId ? -1 : 1;
            if (left.OperationId != right.OperationId) return left.OperationId < right.OperationId ? -1 : 1;
            return 0;
        }

        private static bool IsAsciiKey(string key, int maximumBytes, bool allowEmpty = false)
        {
            if (key == null) return false;
            if (key.Length == 0) return allowEmpty;
            if (Encoding.ASCII.GetByteCount(key) != key.Length || key.Length > maximumBytes) return false;
            foreach (char c in key)
                if (c < 0x21 || c > 0x7E) return false;
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right) =>
            DurableOperationEncoding.BytesEqual(left, right);
    }

    /// <summary>
    /// The host's live records of this process. A tip built while a live source is registered carries the live
    /// lists in place of the head's. Nothing is registered by this build, so a tip carries the head's records
    /// unchanged.
    /// </summary>
    public static class CampaignRecordsTipSource
    {
        private static volatile Func<Guid, CampaignRecords> source;

        /// <summary>Registers the live record source of this process; null removes it.</summary>
        public static void Register(Func<Guid, CampaignRecords> liveRecords) => source = liveRecords;

        public static bool IsRegistered => source != null;

        /// <summary>
        /// The records a tip whose parent is the head at <paramref name="nextRevision"/> - 1 carries. The live
        /// set's own floor is not used: the floor is the head's, or the first revision with live content. The floor
        /// stays the head's when it has one; otherwise it becomes <paramref name="nextRevision"/> the first time
        /// live content is written. A failing source keeps the head's records.
        /// </summary>
        public static CampaignRecords Merge(CampaignRecords head, ulong nextRevision)
        {
            Func<Guid, CampaignRecords> read = source;
            if (read == null || head == null || nextRevision == 0UL) return head;
            try
            {
                CampaignRecords live = read(head.CampaignId);
                if (live == null || live.CampaignId != head.CampaignId) return head;
                ulong floor = head.Floor != 0UL ? head.Floor : (live.IsEmpty ? 0UL : nextRevision);
                if (floor == 0UL) return head;
                // The protective lists are the head's, already folded with the pending appends. The live
                // source does not supply them.
                if (!CampaignRecords.TryCreate(head.CampaignId, floor, live.HasTombstoneTruncation,
                        live.TombstoneTruncatedBeforeRevision, live.Tombstones, live.DeathVerdicts,
                        live.WatermarkDay, live.PartialDays, head.DropReceipts, head.CraftEffects,
                        head.BuildPlacements, out CampaignRecords merged,
                        out CampaignObligationsFailure failure)) return head;
                return merged;
            }
            catch (Exception)
            {
                return head;
            }
        }
    }
}

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Gathers the host's live lists into a canonical record set for one checkpoint. The lists may arrive in any
    /// order; they are sorted here, and a repeated entry or an out-of-range value refuses the whole set, so a
    /// checkpoint never carries a partial list. The floor is a placeholder: <see cref="CampaignRecordsTipSource.Merge"/>
    /// sets the real floor from the head.
    /// </summary>
    public static class CampaignRecordsLiveSnapshot
    {
        private const ulong FloorPlaceholder = 1UL;

        public static bool TryBuild(Guid campaignId,
            IReadOnlyList<KeyValuePair<string, ulong>> removals, bool removalsTruncated, ulong removalMark,
            IReadOnlyList<AppliedDeathRecord> deaths,
            int watermarkDay, IReadOnlyList<int> partialDays,
            out CampaignRecords records, out CampaignObligationsFailure failure)
        {
            records = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (removals == null || deaths == null || partialDays == null) return false;
            var tombstones = new List<CampaignTombstone>(removals.Count);
            foreach (KeyValuePair<string, ulong> removal in removals)
                tombstones.Add(new CampaignTombstone(removal.Key, removal.Value, CampaignRecords.TombstoneClassRemoval));
            tombstones.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            var verdicts = new List<CampaignDeathVerdict>(deaths.Count);
            foreach (AppliedDeathRecord death in deaths)
            {
                if (death.DeathCounter < 1) return false;
                verdicts.Add(new CampaignDeathVerdict(death.VictimSteamId, (uint)death.DeathCounter, death.Nonce,
                    CampaignRecords.DeathVerdictApplied));
            }
            verdicts.Sort((a, b) =>
            {
                if (a.VictimSteamId != b.VictimSteamId) return a.VictimSteamId.CompareTo(b.VictimSteamId);
                if (a.DeathCounter != b.DeathCounter) return a.DeathCounter.CompareTo(b.DeathCounter);
                return a.Nonce.CompareTo(b.Nonce);
            });
            var days = new List<int>(partialDays);
            days.Sort();
            return CampaignRecords.TryCreate(campaignId, FloorPlaceholder, removalsTruncated, removalMark,
                tombstones, verdicts, watermarkDay, days, out records, out failure);
        }
    }

    /// <summary>
    /// Plans a load of saved records into a fresh session. Each plan is pure: it reads the loaded set and returns
    /// the values one restore takes. A refused plan means the caller changes nothing and logs the cause.
    /// </summary>
    public static class CampaignRecordsRestore
    {
        /// <summary>
        /// The floor rule (save design 3.6 and 5.9 default a). A save with no records floor predates the records,
        /// so members' removal knowledge is unknown below it. The host then sends a full world-object snapshot.
        /// </summary>
        public static bool RequiresFullWorldSnapshot(CampaignRecords loaded) => loaded == null || loaded.Floor == 0UL;

        /// <summary>
        /// The removals re-stamped to <paramref name="sessionBase"/>, oldest first, the order
        /// <c>TombstoneLedger.TryRestore</c> takes. The truncation mark follows the restamp.
        /// </summary>
        public static bool TryPlanRemovals(CampaignRecords loaded, ulong sessionBase,
            out List<KeyValuePair<string, ulong>> ascendingRevision, out bool truncated, out ulong truncatedBefore)
        {
            ascendingRevision = null;
            truncated = false;
            truncatedBefore = 0UL;
            if (loaded == null ||
                !loaded.TryRestampTombstones(sessionBase, out CampaignRecords moved, out _)) return false;
            var list = new List<KeyValuePair<string, ulong>>(moved.Tombstones.Count);
            foreach (CampaignTombstone entry in moved.Tombstones)
                list.Add(new KeyValuePair<string, ulong>(entry.Key, entry.Revision));
            list.Sort((a, b) => a.Value.CompareTo(b.Value));
            ascendingRevision = list;
            truncated = moved.HasTombstoneTruncation;
            truncatedBefore = moved.TombstoneTruncatedBeforeRevision;
            return true;
        }

        /// <summary>The applied deaths, for <c>PlayerDeathLedger.TryRestoreApplied</c>.</summary>
        public static bool TryPlanDeaths(CampaignRecords loaded,
            out List<AppliedDeathRecord> keys)
        {
            keys = null;
            if (loaded == null) return false;
            keys = new List<AppliedDeathRecord>(loaded.DeathVerdicts.Count);
            foreach (CampaignDeathVerdict verdict in loaded.DeathVerdicts)
                keys.Add(new AppliedDeathRecord(verdict.VictimSteamId, (int)verdict.DeathCounter, verdict.Nonce));
            return true;
        }

        /// <summary>The watermark and partial days, for <c>AuthoritativeClockCatchUp.TryRestoreDailyWatermark</c>.</summary>
        public static bool TryPlanWatermark(CampaignRecords loaded, out int watermark, out List<int> partialDays)
        {
            watermark = 0;
            partialDays = null;
            if (loaded == null) return false;
            watermark = loaded.WatermarkDay;
            partialDays = new List<int>(loaded.PartialDays);
            return true;
        }
    }
}
