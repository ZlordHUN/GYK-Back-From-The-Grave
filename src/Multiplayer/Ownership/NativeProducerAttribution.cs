using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The native operation classes whose concrete items are attributed to the
    /// operation that ran. The vocabulary is local: it names a seam, not a
    /// producer kind of the custody policy (see
    /// <see cref="NativeProducerSites"/> for how each maps to the registry).
    /// </summary>
    internal enum NativeProducerKind : byte
    {
        None = 0,

        /// <summary>A craft completion (<c>CraftComponent.ProcessFinishedCraft</c>).</summary>
        CraftOutput = 1,

        /// <summary>The completion of a body-part extraction craft at an autopsy table.</summary>
        AutopsyOutput = 2,

        /// <summary>A craft cancellation: refund of the used items plus resource parameters.</summary>
        CraftCancel = 3,

        /// <summary>An item use (<c>WorldGameObject.UseItemFromInventory</c>).</summary>
        ItemUse = 4,

        /// <summary>A world drop created outside any attributed operation.</summary>
        WorldDrop = 5
    }

    /// <summary>How an attributed native operation ended.</summary>
    internal enum NativeProducerOutcome : byte
    {
        /// <summary>The operation is still running.</summary>
        Open = 0,

        /// <summary>The native operation ran to its end.</summary>
        Completed = 1,

        /// <summary>
        /// The native operation returned without finishing (a blocked worker that
        /// paused instead of completing, for example).
        /// </summary>
        Incomplete = 2,

        /// <summary>The native operation threw.</summary>
        Aborted = 3
    }

    /// <summary>
    /// Whether one concrete output of a closed operation belongs to that
    /// operation, and if not, the first reason it cannot be called bound. The
    /// vocabulary is closed and observe-only: a verdict is counted and logged,
    /// never used to refuse, delay or change anything.
    /// <para>
    /// The reasons are checked in this order, so one output gets exactly one
    /// verdict and an operation-wide gap is never hidden behind an output-wide
    /// one: <see cref="Incomplete"/>, <see cref="NoAuthority"/>,
    /// <see cref="StartUnlinked"/>, <see cref="InputOnly"/>, an unread content
    /// digest (<see cref="Incomplete"/>), then the worker custody status
    /// (<see cref="NoAuthority"/> or <see cref="WorkerUnproven"/>). The reason
    /// that decided it is its <see cref="NativeProducerVerdictCause"/>, which
    /// splits the causes a verdict can have (an unfinished run and an unread
    /// digest are both <see cref="Incomplete"/>).
    /// </para>
    /// </summary>
    internal enum NativeProducerVerdict : byte
    {
        /// <summary>Not a verdict: the default value, and the answer for no operation.</summary>
        None = 0,

        /// <summary>
        /// The output is a concrete result of an operation that ran to its end, under
        /// an authority built for it, with its worker custody proven or absent and,
        /// for a player-started craft completion, an exact start link. This says
        /// the ledger saw the output belong to the operation; it is not custody.
        /// </summary>
        Bound = 1,

        /// <summary>
        /// The operation did not run to its end (it paused, or the native call
        /// threw), or the output's exact content (its digest) was not read.
        /// </summary>
        Incomplete = 2,

        /// <summary>
        /// No authority covers the output: none was built for the operation (budget,
        /// session or admission absent), or the output's own worker custody was
        /// recorded without one (a standalone world drop does so on purpose).
        /// </summary>
        NoAuthority = 3,

        /// <summary>
        /// The ledger holds only the Item argument handed to an insertion, never the
        /// stored result, so what the inventory now holds is unknown.
        /// </summary>
        InputOnly = 4,

        /// <summary>
        /// The output references workers the registry did not resolve under the
        /// admitted head (unresolved, stale head, refused registry, a truncated worker
        /// set, or a claim read that was refused or failed).
        /// </summary>
        WorkerUnproven = 5,

        /// <summary>
        /// A craft completion that the local player ran carries no exact
        /// <see cref="NativeProducerStartLink"/> to a start this machine recorded.
        /// A worker's, an automatic recipe's and a gratitude job's completion is the
        /// campaign's work and is never this verdict. Neither is a cancel (the seam
        /// marks every cancel as player-initiated, so one cannot be told from a
        /// worker's), nor an autopsy extraction (the start path records no start for
        /// one, so none is ever expected and it is judged on its outputs alone).
        /// </summary>
        StartUnlinked = 6
    }

    /// <summary>
    /// The one reason that decided an output's <see cref="NativeProducerVerdict"/>.
    /// Each cause belongs to exactly one verdict, so counting by cause also counts
    /// by verdict, and a log line or a counter can say <i>why</i> where two causes
    /// share a verdict. Closed vocabulary: <see cref="NativeProducerAttribution.CauseToken"/>.
    /// </summary>
    internal enum NativeProducerVerdictCause : byte
    {
        /// <summary>No operation, so nothing was judged.</summary>
        None = 0,

        /// <summary>Verdict Bound: nothing is missing.</summary>
        Bound = 1,

        /// <summary>Verdict Incomplete: the call returned without finishing (a paused worker).</summary>
        RunPaused = 2,

        /// <summary>Verdict Incomplete: the native call threw.</summary>
        RunAborted = 3,

        /// <summary>Verdict Incomplete: the operation had no outcome yet.</summary>
        RunOpen = 4,

        /// <summary>Verdict Incomplete: the output's content digest was not read.</summary>
        DigestUnread = 5,

        /// <summary>Verdict NoAuthority: no authority was built for the operation.</summary>
        NoAuthorityBuilt = 6,

        /// <summary>Verdict NoAuthority: a world drop was recorded with worker custody NoAuthority.</summary>
        DropCustody = 7,

        /// <summary>Verdict NoAuthority: an inventory output's workers were recorded with no authority to ask.</summary>
        WorkerCustody = 8,

        /// <summary>Verdict StartUnlinked: a player's craft completion with no exact start link.</summary>
        NoStartLink = 9,

        /// <summary>Verdict InputOnly: only the insertion's argument was read.</summary>
        InputArgument = 10,

        /// <summary>Verdict WorkerUnproven: a referenced worker did not resolve.</summary>
        WorkerUnresolved = 11,

        /// <summary>Verdict WorkerUnproven: the admitted head is no longer current.</summary>
        WorkerHeadStale = 12,

        /// <summary>Verdict WorkerUnproven: the registry or the claim read refused.</summary>
        WorkerRegistryRefused = 13,

        /// <summary>Verdict WorkerUnproven: a worker custody status this build does not know.</summary>
        WorkerStatusUnknown = 14,

        /// <summary>Verdict WorkerUnproven: the native claim read was refused.</summary>
        ClaimRefused = 15,

        /// <summary>Verdict WorkerUnproven: the native claim read failed.</summary>
        ClaimUnreadable = 16,

        /// <summary>Verdict WorkerUnproven: more workers than the record's bound.</summary>
        WorkersTruncated = 17
    }

    /// <summary>
    /// The registry sites and definition tables the seams name. The site names are
    /// rows of <c>ItemProducerRegistryPolicy</c> and the table names are its
    /// derived definition tables; the producer-registry tests pin both, so a seam
    /// cannot cite a site the audit does not know.
    /// </summary>
    internal static class NativeProducerSites
    {
        internal const string CraftTable = "craft_data";
        internal const string ItemTable = "items_data";
        internal const string ObjectTable = "objs_data";

        internal const string CraftCompletion = "CraftCompletionOutput";
        internal const string AutopsyExtraction = "AutopsyExtractionOutput";
        internal const string CraftCancel = "CraftCancelRefund";
        internal const string ItemUse = "ItemUseDropOutput";
        internal const string WorldDrop = "WorldDropCreation";

        /// <summary>The registry site that classifies where this operation hands items on.</summary>
        internal static string SiteOf(NativeProducerKind kind)
        {
            switch (kind)
            {
                case NativeProducerKind.CraftOutput: return CraftCompletion;
                case NativeProducerKind.AutopsyOutput: return AutopsyExtraction;
                case NativeProducerKind.CraftCancel: return CraftCancel;
                case NativeProducerKind.ItemUse: return ItemUse;
                case NativeProducerKind.WorldDrop: return WorldDrop;
                default: return string.Empty;
            }
        }

        /// <summary>
        /// The definition table the operation's definition id names: the craft for a
        /// craft completion, an autopsy extraction or a cancellation, and the item
        /// for a use or a drop (the dropped item's own definition).
        /// </summary>
        internal static string TableOf(NativeProducerKind kind)
        {
            switch (kind)
            {
                case NativeProducerKind.CraftOutput:
                case NativeProducerKind.AutopsyOutput:
                case NativeProducerKind.CraftCancel:
                    return CraftTable;
                case NativeProducerKind.ItemUse:
                case NativeProducerKind.WorldDrop:
                    return ItemTable;
                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>The native world object whose drop call produced a world drop.</summary>
    internal readonly struct NativeProducerDropSource
    {
        internal NativeProducerDropSource(string id, long uniqueId)
        {
            Id = NativeProducerAttribution.SanitizeId(id);
            UniqueId = uniqueId;
        }

        internal string Id { get; }
        internal long UniqueId { get; }
        internal bool IsPresent => Id.Length != 0;
    }

    /// <summary>
    /// Bounded source and destination evidence for one concrete world drop. The
    /// source table is always the derived objs_data table; the source id/unique id
    /// name the object whose DropItem/DropItemAndFly call ran. The destination is
    /// the drop's zone and finite world position. A direct DropResGameObject.Drop
    /// call has an empty source and is still recorded as a world drop.
    /// </summary>
    internal readonly struct NativeProducerDropContext
    {
        internal const string SourceTable = "objs_data";

        internal NativeProducerDropContext(string sourceId, long sourceUniqueId,
            string destinationZoneId, float x, float y, float z)
        {
            SourceId = NativeProducerAttribution.SanitizeId(sourceId);
            SourceUniqueId = sourceUniqueId;
            DestinationZoneId = NativeProducerAttribution.SanitizeId(destinationZoneId);
            X = IsFinite(x) ? x : 0f;
            Y = IsFinite(y) ? y : 0f;
            Z = IsFinite(z) ? z : 0f;
        }

        internal string SourceTableName => SourceTable;
        internal string SourceId { get; }
        internal long SourceUniqueId { get; }
        internal string DestinationZoneId { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// The object an operation ran at, named by the objs_data id and unique id the
    /// game gives it: the station a craft or a cancel ran at, the object that used
    /// an item. Ids only, sanitized and bounded: the record never holds the game
    /// object. A source with no id is empty (no table, no unique id): a seam that
    /// cannot name its object leaves the source empty and nothing is guessed.
    /// </summary>
    internal readonly struct NativeProducerOperationSource
    {
        internal const string SourceTable = NativeProducerDropContext.SourceTable;

        private readonly string id;

        internal NativeProducerOperationSource(string sourceId, long sourceUniqueId)
        {
            string sanitized = NativeProducerAttribution.SanitizeId(sourceId);
            id = sanitized;
            UniqueId = sanitized.Length == 0 || sourceUniqueId <= 0L ? 0L : sourceUniqueId;
        }

        /// <summary>The objs_data id of the object, or empty when the source is absent.</summary>
        internal string Id => id ?? string.Empty;

        /// <summary>The object's unique id; zero when the game gave none or the source is absent.</summary>
        internal long UniqueId { get; }

        internal bool IsPresent => Id.Length != 0;

        /// <summary>The table the id belongs to; empty when the source is absent.</summary>
        internal string TableName => IsPresent ? SourceTable : string.Empty;
    }

    /// <summary>
    /// The link from a craft-family record to the start this machine itself
    /// recorded for the same job: the lease revision the start held and, where the
    /// lane knows it, the player who paid for it. Present only when the seam found
    /// an exact match (the same recipe and the same lease revision); a record with
    /// no exact match carries the default value, which is not present and names
    /// nobody. The ledger is local: a link never says anything about another
    /// machine's start.
    /// </summary>
    internal readonly struct NativeProducerStartLink
    {
        internal NativeProducerStartLink(uint leaseRevision, ulong payerSteamId)
        {
            // uint.MaxValue is the exhausted tombstone of the lease counter, never
            // a version that was granted: it cannot name a start.
            bool valid = leaseRevision != uint.MaxValue;
            IsPresent = valid;
            LeaseRevision = valid ? leaseRevision : 0U;
            PayerSteamId = valid ? payerSteamId : 0UL;
        }

        /// <summary>True only for a link built from an exact match.</summary>
        internal bool IsPresent { get; }

        /// <summary>The lease revision the linked start held. Zero is a legal revision, so read <see cref="IsPresent"/> first.</summary>
        internal uint LeaseRevision { get; }

        /// <summary>The player who paid for the job, or zero when the lane does not know.</summary>
        internal ulong PayerSteamId { get; }
    }

    /// <summary>One item id and the count of it an operation took or produced.</summary>
    internal readonly struct NativeProducerStack
    {
        internal NativeProducerStack(string itemId, int count)
            : this(itemId, count, default(NativeProducerDropContext),
                NativeProducerWorkerCustodyStatus.NoClaim)
        {
        }

        internal NativeProducerStack(string itemId, int count,
            NativeProducerDropContext dropContext)
            : this(itemId, count, dropContext,
                NativeProducerWorkerCustodyStatus.NoClaim)
        {
        }

        internal NativeProducerStack(string itemId, int count,
            NativeProducerDropContext dropContext,
            NativeProducerWorkerCustodyStatus workerCustodyStatus)
        {
            ItemId = itemId;
            Count = count;
            DropContext = dropContext;
            WorkerCustodyStatus = workerCustodyStatus;
        }

        internal string ItemId { get; }
        internal int Count { get; }

        /// <summary>Source/destination evidence for a world-drop output; default otherwise.</summary>
        internal NativeProducerDropContext DropContext { get; }

        /// <summary>Registry/authority result for worker ids on this output.</summary>
        internal NativeProducerWorkerCustodyStatus WorkerCustodyStatus { get; }
    }

    /// <summary>Whether the output's native producer claim was read, absent, refused or unreadable.</summary>
    internal enum NativeProducerClaimReadStatus : byte
    {
        /// <summary>The claim read succeeded and the tree carries no producer claim.</summary>
        None = 0,

        /// <summary>The claim read succeeded and the tree carries producer evidence.</summary>
        Claimed,

        /// <summary>The bounded claim read refused the native tree.</summary>
        Refused,

        /// <summary>The bounded claim read failed with an exception.</summary>
        Unreadable
    }

    /// <summary>The registry/authority status of worker references in one output.</summary>
    internal enum NativeProducerWorkerCustodyStatus : byte
    {
        /// <summary>The observed tree carries no worker reference.</summary>
        NoClaim = 0,

        /// <summary>The registry resolved every referenced worker under the admitted campaign head.</summary>
        Resolved,

        /// <summary>A worker reference exists but is not covered by resolved registry custody.</summary>
        Unresolved,

        /// <summary>No current operation authority exists (budget, session or admission absent).</summary>
        NoAuthority,

        /// <summary>The admitted campaign head is no longer current.</summary>
        HeadStale,

        /// <summary>The bounded claim read or the live worker-registry read refused.</summary>
        RegistryRefused
    }

    /// <summary>
    /// Worker custody evidence retained from resolution until one exact observed
    /// inventory output is recorded. The authority reader runs after the last
    /// callback-capable output source; the final predicate is callback-free and
    /// rechecks the authority lifetime, item claim/digest and captured registry.
    /// </summary>
    internal sealed class NativeProducerWorkerCustodyEvidence
    {
        private readonly NativeProducerScope scope;
        private readonly NativeProducerOperation operation;
        private readonly object authority;
        private readonly Item item;
        private readonly NativeProducerOutput output;
        private readonly Func<bool> authorityCurrent;
        private readonly Func<bool> passiveCurrent;

        internal NativeProducerWorkerCustodyEvidence(
            NativeProducerWorkerCustodyStatus status,
            NativeProducerScope scope, NativeProducerOperation operation,
            object authority, Item item, NativeProducerOutput output,
            Func<bool> authorityCurrent, Func<bool> passiveCurrent)
        {
            Status = status;
            this.scope = scope;
            this.operation = operation;
            this.authority = authority;
            this.item = item;
            this.output = output.Copy();
            this.authorityCurrent = authorityCurrent;
            this.passiveCurrent = passiveCurrent;
        }

        internal NativeProducerWorkerCustodyStatus Status { get; }

        internal bool IsBoundTo(NativeProducerScope expectedScope,
            NativeProducerOperation expectedOperation, object expectedAuthority,
            Item expectedItem, NativeProducerOutput expectedOutput) =>
            ReferenceEquals(scope, expectedScope) &&
            ReferenceEquals(operation, expectedOperation) &&
            ReferenceEquals(authority, expectedAuthority) &&
            ReferenceEquals(item, expectedItem) &&
            output.HasSameObservation(expectedOutput);

        internal bool RevalidateAuthority()
        {
            try { return authorityCurrent != null && authorityCurrent(); }
            catch (Exception) { return false; }
        }

        internal bool IsPassivelyCurrent()
        {
            try { return passiveCurrent != null && passiveCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Whether an inventory output describes the input argument or a stored result.</summary>
    internal enum NativeProducerOutputBasis : byte
    {
        /// <summary>The Item argument handed to the insertion; the stored result is unknown.</summary>
        InputArgument = 0,

        /// <summary>A concrete item read back from the inventory after the insertion.</summary>
        StoredResult
    }

    /// <summary>Kind of outer owner observed for an Item.AddItem argument.</summary>
    internal enum NativeProducerDestinationKind : byte
    {
        Unknown = 0,

        /// <summary>The local player's own character inventory.</summary>
        Character,

        /// <summary>A world object's own inventory (a worker, the barman, a depot, a station).</summary>
        WorldObject,

        /// <summary>Another player's character inventory, not the local player's.</summary>
        RemoteCharacter,

        /// <summary>A nested Item inventory (a bag or a container item).</summary>
        ItemInventory
    }

    /// <summary>
    /// A bounded description of the outer owner observed for an Item.AddItem
    /// argument. The id is the native object/item id, sanitized; it is evidence, never an
    /// authority or ownership token.
    /// </summary>
    internal readonly struct NativeProducerDestination
    {
        internal NativeProducerDestination(NativeProducerDestinationKind kind, string id, long uniqueId)
        {
            Kind = kind;
            Id = NativeProducerAttribution.SanitizeId(id);
            UniqueId = uniqueId;
        }

        internal NativeProducerDestinationKind Kind { get; }
        internal string Id { get; }
        internal long UniqueId { get; }

        /// <summary>True for a character or world-object owner, not a nested Item.</summary>
        internal bool IsWorldOwner =>
            Kind == NativeProducerDestinationKind.Character ||
            Kind == NativeProducerDestinationKind.RemoteCharacter ||
            Kind == NativeProducerDestinationKind.WorldObject;
    }

    /// <summary>
    /// One inventory-bound output observed at an operation's Item.AddItem call.
    /// Unlike the id/count <see cref="NativeProducerStack"/> used for drops, it
    /// retains the content digest and worker references of the exact observed
    /// item tree, a bounded destination owner, and whether it describes the input
    /// argument or a concrete stored result read back after copying, splitting or
    /// merging. Recording it never validates, refuses, delays, or mutates the
    /// insertion.
    /// </summary>
    internal readonly struct NativeProducerOutput
    {
        internal const int MaxContentDigestBytes = 64;
        internal const int MaxWorkerIds = 64;

        internal NativeProducerOutput(string itemId, int count, byte[] contentDigest,
            long[] workerIds, bool hasClaim, NativeProducerDestination destination)
            : this(itemId, count, contentDigest, workerIds,
                hasClaim ? NativeProducerClaimReadStatus.Claimed
                    : NativeProducerClaimReadStatus.None,
                destination)
        {
        }

        internal NativeProducerOutput(string itemId, int count, byte[] contentDigest,
            long[] workerIds, NativeProducerClaimReadStatus claimStatus,
            NativeProducerDestination destination)
        {
            ItemId = NativeProducerAttribution.SanitizeId(itemId);
            Count = count;
            ContentDigest = BoundDigest(contentDigest);
            WorkerIds = BoundWorkerIds(workerIds, out bool truncated);
            WorkersTruncated = truncated;
            ClaimStatus = claimStatus;
            Destination = destination;
            Basis = NativeProducerOutputBasis.InputArgument;
            PriorCount = 0;
            WorkerCustodyStatus = NativeProducerWorkerCustodyStatus.NoClaim;
        }

        private NativeProducerOutput(string itemId, int count, byte[] contentDigest,
            long[] workerIds, bool workersTruncated, NativeProducerClaimReadStatus claimStatus,
            NativeProducerDestination destination, int priorCount,
            NativeProducerOutputBasis basis,
            NativeProducerWorkerCustodyStatus workerCustodyStatus)
        {
            ItemId = itemId;
            Count = count;
            ContentDigest = contentDigest;
            WorkerIds = workerIds;
            WorkersTruncated = workersTruncated;
            ClaimStatus = claimStatus;
            Destination = destination;
            PriorCount = Math.Max(0, priorCount);
            Basis = basis;
            WorkerCustodyStatus = workerCustodyStatus;
        }

        internal string ItemId { get; }

        /// <summary>Value on the observed input or stored item.</summary>
        internal int Count { get; }

        /// <summary>The bounded content digest of the observed item tree, or null when unreadable.</summary>
        internal byte[] ContentDigest { get; }

        /// <summary>Distinct positive worker ids referenced by the observed item, or null.</summary>
        internal long[] WorkerIds { get; }

        /// <summary>True when more worker ids existed than this record's bound.</summary>
        internal bool WorkersTruncated { get; }

        /// <summary>The outcome of the bounded native claim read.</summary>
        internal NativeProducerClaimReadStatus ClaimStatus { get; }

        /// <summary>True when the observed Item argument carried a producer claim.</summary>
        internal bool HasClaim => ClaimStatus == NativeProducerClaimReadStatus.Claimed;

        /// <summary>The registry/authority result for worker ids on this output.</summary>
        internal NativeProducerWorkerCustodyStatus WorkerCustodyStatus { get; }

        internal NativeProducerDestination Destination { get; }

        /// <summary>How this record was obtained: input argument or stored result.</summary>
        internal NativeProducerOutputBasis Basis { get; }

        /// <summary>The stored item's value before this insertion, or 0 for a new/input record.</summary>
        internal int PriorCount { get; }

        /// <summary>How many units this insertion added, or Count for an input record.</summary>
        internal int InsertedCount => Basis == NativeProducerOutputBasis.StoredResult
            ? Math.Max(0, Count - PriorCount)
            : Count;

        internal byte[] GetContentDigest() =>
            ContentDigest == null ? null : (byte[])ContentDigest.Clone();

        internal long[] GetWorkerIds() =>
            WorkerIds == null ? null : (long[])WorkerIds.Clone();

        internal NativeProducerOutput WithDestination(NativeProducerDestination destination) =>
            new NativeProducerOutput(ItemId, Count, ContentDigest, WorkerIds,
                WorkersTruncated, ClaimStatus, destination, PriorCount, Basis,
                WorkerCustodyStatus);

        internal NativeProducerOutput WithStoredResult(int priorCount) =>
            new NativeProducerOutput(ItemId, Count, ContentDigest, WorkerIds,
                WorkersTruncated, ClaimStatus, Destination, priorCount,
                NativeProducerOutputBasis.StoredResult, WorkerCustodyStatus);

        internal NativeProducerOutput WithWorkerCustody(
            NativeProducerWorkerCustodyStatus status) =>
            new NativeProducerOutput(ItemId, Count, ContentDigest, WorkerIds,
                WorkersTruncated, ClaimStatus, Destination, PriorCount, Basis, status);

        internal bool HasSameObservation(NativeProducerOutput other)
        {
            if (!string.Equals(ItemId, other.ItemId, StringComparison.Ordinal) ||
                Count != other.Count || ClaimStatus != other.ClaimStatus ||
                WorkersTruncated != other.WorkersTruncated ||
                Destination.Kind != other.Destination.Kind ||
                !string.Equals(Destination.Id, other.Destination.Id, StringComparison.Ordinal) ||
                Destination.UniqueId != other.Destination.UniqueId ||
                !SameBytes(ContentDigest, other.ContentDigest))
                return false;
            long[] left = WorkerIds ?? new long[0];
            long[] right = other.WorkerIds ?? new long[0];
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        internal NativeProducerOutput Copy() =>
            new NativeProducerOutput(ItemId, Count,
                ContentDigest == null ? null : (byte[])ContentDigest.Clone(),
                WorkerIds == null ? null : (long[])WorkerIds.Clone(),
                WorkersTruncated, ClaimStatus, Destination, PriorCount, Basis,
                WorkerCustodyStatus);

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null) return left == null && right == null;
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        private static byte[] BoundDigest(byte[] digest)
        {
            if (digest == null || digest.Length == 0) return null;
            int length = Math.Min(digest.Length, MaxContentDigestBytes);
            var copy = new byte[length];
            Array.Copy(digest, copy, length);
            return copy;
        }

        private static long[] BoundWorkerIds(long[] workerIds, out bool truncated)
        {
            truncated = false;
            if (workerIds == null || workerIds.Length == 0) return null;
            var sorted = (long[])workerIds.Clone();
            Array.Sort(sorted);
            var kept = new System.Collections.Generic.List<long>(
                Math.Min(sorted.Length, MaxWorkerIds));
            long previous = 0L;
            for (int i = 0; i < sorted.Length; i++)
            {
                long id = sorted[i];
                if (id <= 0L || id == previous) continue;
                previous = id;
                if (kept.Count >= MaxWorkerIds)
                {
                    truncated = true;
                    continue;
                }
                kept.Add(id);
            }
            return kept.Count == 0 ? null : kept.ToArray();
        }
    }

    /// <summary>
    /// What a seam asks the identity source to resolve for one operation. It carries
    /// no game object and no peer-controlled text.
    /// </summary>
    internal sealed class NativeProducerRequest
    {
        internal NativeProducerRequest(NativeProducerKind kind, string definitionId,
            bool playerInitiated, bool buildAuthority)
        {
            Kind = kind;
            DefinitionId = definitionId;
            PlayerInitiated = playerInitiated;
            BuildAuthority = buildAuthority;
        }

        internal NativeProducerKind Kind { get; }

        /// <summary>The definition id as the game's balance names it, sanitized.</summary>
        internal string DefinitionId { get; }

        /// <summary>
        /// True when the local player's own action ran the operation (so the
        /// attribution is character-scoped to that actor); false for work the
        /// machine runs for the campaign (a worker or an automatic craft).
        /// </summary>
        internal bool PlayerInitiated { get; }

        /// <summary>
        /// False when the per-second authority budget is spent: the source then
        /// resolves the actor and session only and builds no authority.
        /// </summary>
        internal bool BuildAuthority { get; }
    }

    /// <summary>
    /// The authenticated identity an identity source resolved for one operation: the
    /// acting account, the application session and, when it could be built, the
    /// producer authority for this operation. A source that finds no session leaves
    /// the actor at zero and the operation is not attributed.
    /// </summary>
    internal sealed class NativeProducerIdentity
    {
        internal ulong ActorSteamId;
        internal ulong SessionEpoch;
        internal ulong LobbyId;
        internal bool ActorIsHost;

        /// <summary>
        /// The <c>ItemProducerOperationAuthority</c> built for this operation, or
        /// null. It is typed as an object so the seams compile without the session
        /// and character-registry closure the authority needs.
        /// </summary>
        internal object Authority;

        /// <summary>A closed token: <c>constructed</c> or the reason none exists.</summary>
        internal string AuthorityStatus = NativeProducerAttribution.StatusNotBuilt;
    }

    /// <summary>
    /// One attributed native operation: who ran it, under which session, against
    /// which definition, which items it took, which drops it produced, and which
    /// Item arguments were observed at inventory AddItem calls.
    /// It is built by <see cref="NativeProducerAttribution.Begin"/> and frozen when
    /// its scope closes. The record keeps no game object and, once closed, not the
    /// authority either: only the closed token that says whether one was built.
    /// </summary>
    internal sealed class NativeProducerOperation
    {
        private readonly List<NativeProducerStack> outputs = new List<NativeProducerStack>();
        private NativeProducerStack[] frozenOutputs;
        private readonly List<NativeProducerOutput> inventoryOutputs =
            new List<NativeProducerOutput>();
        private NativeProducerOutput[] frozenInventoryOutputs;

        internal NativeProducerOperation(ulong operationId, NativeProducerKind kind,
            NativeProducerIdentity identity, string definitionId, bool playerInitiated,
            NativeProducerStack[] consumed, string[] parameterEffects,
            NativeProducerOperationSource source = default(NativeProducerOperationSource),
            NativeProducerStartLink startLink = default(NativeProducerStartLink))
        {
            OperationId = operationId;
            Kind = kind;
            ActorSteamId = identity.ActorSteamId;
            SessionEpoch = identity.SessionEpoch;
            LobbyId = identity.LobbyId;
            ActorIsHost = identity.ActorIsHost;
            DefinitionTable = NativeProducerSites.TableOf(kind);
            DefinitionId = definitionId ?? string.Empty;
            Site = NativeProducerSites.SiteOf(kind);
            PlayerInitiated = playerInitiated;
            Consumed = consumed ?? new NativeProducerStack[0];
            ParameterEffects = parameterEffects ?? new string[0];
            Source = source;
            StartLink = startLink;
            AuthorityStatus = identity.AuthorityStatus ?? NativeProducerAttribution.StatusNotBuilt;
            Authority = identity.Authority;
            AuthorityConstructed = identity.Authority != null;
        }

        /// <summary>Strictly increasing per actor inside one application session epoch.</summary>
        internal ulong OperationId { get; }

        internal NativeProducerKind Kind { get; }
        internal ulong ActorSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong LobbyId { get; }
        internal bool ActorIsHost { get; }

        /// <summary>The registry definition table the definition id belongs to.</summary>
        internal string DefinitionTable { get; }

        /// <summary>The craft, item or object id the game's own balance names.</summary>
        internal string DefinitionId { get; }

        /// <summary>The registry site that classifies where this operation hands items on.</summary>
        internal string Site { get; }

        internal bool PlayerInitiated { get; }

        /// <summary>
        /// The items the operation took out of the craft's or the user's custody (a
        /// craft's <c>_cur_craft_items_used</c>, the used item, the extracted body
        /// part). Resource parameters are never in this list.
        /// </summary>
        internal NativeProducerStack[] Consumed { get; }

        /// <summary>
        /// The resource parameters the operation changed (the cancellation
        /// <c>set_when_cancelled</c> effects). Names only: a parameter is not an
        /// item, so these never mix with <see cref="Consumed"/> or the outputs.
        /// </summary>
        internal string[] ParameterEffects { get; }

        /// <summary>
        /// The object the operation ran at (the craft's station, the object that
        /// used the item) as ids, or an empty source when the seam named none.
        /// </summary>
        internal NativeProducerOperationSource Source { get; }

        /// <summary>
        /// The start this machine recorded for the same job, when the seam found an
        /// exact match; otherwise not present. Never says anything about another
        /// machine's start.
        /// </summary>
        internal NativeProducerStartLink StartLink { get; }

        /// <summary>How many outputs did not fit the bound and were only counted.</summary>
        internal int OutputsOverflow { get; private set; }

        /// <summary>How many inventory outputs did not fit the bound and were only counted.</summary>
        internal int InventoryOutputsOverflow { get; private set; }

        /// <summary>True once the single bounded overflow warning was written.</summary>
        internal bool InventoryOverflowLogged { get; set; }

        internal NativeProducerOutcome Outcome { get; private set; }

        /// <summary><c>constructed</c> or the closed reason no authority was built.</summary>
        internal string AuthorityStatus { get; }

        /// <summary>Whether an authority was built for this operation.</summary>
        internal bool AuthorityConstructed { get; }

        /// <summary>The authority while the operation is open; null once it closes.</summary>
        internal object Authority { get; private set; }

        /// <summary>The concrete items seen produced under this operation.</summary>
        internal NativeProducerStack[] GetOutputs()
        {
            NativeProducerStack[] frozen = frozenOutputs;
            if (frozen != null) return (NativeProducerStack[])frozen.Clone();
            lock (outputs) return outputs.ToArray();
        }

        internal bool TryAddOutput(string itemId, int count)
            => TryAddOutput(itemId, count, default(NativeProducerDropContext),
                NativeProducerWorkerCustodyStatus.NoClaim);

        internal bool TryAddOutput(string itemId, int count,
            NativeProducerDropContext dropContext)
            => TryAddOutput(itemId, count, dropContext,
                NativeProducerWorkerCustodyStatus.NoClaim);

        internal bool TryAddOutput(string itemId, int count,
            NativeProducerDropContext dropContext,
            NativeProducerWorkerCustodyStatus workerCustodyStatus)
        {
            lock (outputs)
            {
                if (frozenOutputs != null) return false;
                if (outputs.Count >= NativeProducerAttribution.MaxOutputStacks)
                {
                    OutputsOverflow++;
                    return false;
                }
                outputs.Add(new NativeProducerStack(itemId, count, dropContext,
                    workerCustodyStatus));
                return true;
            }
        }

        /// <summary>The bounded Item.AddItem argument observations captured under this operation.</summary>
        internal NativeProducerOutput[] GetInventoryOutputs()
        {
            NativeProducerOutput[] frozen = frozenInventoryOutputs;
            if (frozen != null) return (NativeProducerOutput[])frozen.Clone();
            lock (inventoryOutputs) return inventoryOutputs.ToArray();
        }

        internal bool TryAddInventoryOutput(NativeProducerOutput output, out int index)
        {
            index = -1;
            lock (inventoryOutputs)
            {
                if (frozenInventoryOutputs != null) return false;
                if (inventoryOutputs.Count >= NativeProducerAttribution.MaxInventoryOutputs)
                {
                    InventoryOutputsOverflow++;
                    return false;
                }
                index = inventoryOutputs.Count;
                inventoryOutputs.Add(output);
                return true;
            }
        }

        internal bool TryReplaceInventoryDestination(int index, NativeProducerDestination destination)
        {
            lock (inventoryOutputs)
            {
                if (frozenInventoryOutputs != null || index < 0 ||
                    index >= inventoryOutputs.Count) return false;
                inventoryOutputs[index] = inventoryOutputs[index].WithDestination(destination);
                return true;
            }
        }

        internal void Finish(NativeProducerOutcome outcome)
        {
            lock (outputs)
            {
                if (frozenOutputs == null)
                {
                    frozenOutputs = outputs.ToArray();
                    Outcome = outcome;
                    Authority = null;
                }
            }
            lock (inventoryOutputs)
            {
                if (frozenInventoryOutputs == null)
                    frozenInventoryOutputs = inventoryOutputs.ToArray();
            }
        }
    }

    /// <summary>
    /// One open attribution. A seam opens it before the native operation, records
    /// drop outputs and Item.AddItem argument observations while it is open, and closes
    /// it afterwards. Closing is idempotent, and a scope that is never closed is
    /// skipped by every later lookup rather than trusted.
    /// </summary>
    internal sealed class NativeProducerScope
    {
        internal NativeProducerScope(NativeProducerOperation operation, NativeProducerScope parent,
            long openedAtMilliseconds)
        {
            Operation = operation;
            Parent = parent;
            OpenedAtMilliseconds = openedAtMilliseconds;
        }

        internal NativeProducerOperation Operation { get; }
        internal NativeProducerScope Parent { get; }
        internal bool Closed { get; set; }

        /// <summary>When the scope opened, on the ledger's budget clock.</summary>
        internal long OpenedAtMilliseconds { get; }

        /// <summary>The authority built for this operation, while it is open.</summary>
        internal object Authority => Closed ? null : Operation.Authority;

        /// <summary>Binds one concrete produced item to this operation. Never throws.</summary>
        internal void AddOutput(string itemId, int count)
            => NativeProducerAttribution.AddOutput(this, itemId, count);

        /// <summary>Ends the operation with the given outcome. Never throws.</summary>
        internal void Close(NativeProducerOutcome outcome)
            => NativeProducerAttribution.CloseScope(this, outcome, record: true);

        /// <summary>
        /// Drops an operation that never ran (a gate or another patch skipped the
        /// native call), counting it and recording nothing.
        /// </summary>
        internal void Discard()
            => NativeProducerAttribution.CloseScope(this, NativeProducerOutcome.Open, record: false);
    }

    /// <summary>Counters of everything the ledger saw, for diagnostics and tests.</summary>
    internal struct NativeProducerCounters
    {
        internal long Begun;
        internal long Recorded;
        internal long Discarded;
        internal long Completed;
        internal long Incomplete;
        internal long Aborted;
        internal long SkippedUnbound;
        internal long SkippedReentrant;
        internal long SkippedDepth;
        internal long SkippedIdentityFailure;
        internal long AuthorityConstructed;
        internal long AuthorityRefused;
        internal long AuthorityRateLimited;
        internal long OutputsOverflowed;
        internal long InventoryOutputsOverflowed;
        internal long Faults;
        internal long LogSuppressed;

        // One count per concrete output of every closed, recorded operation, by the
        // verdict Classify gave it (an operation with no output adds none; an output
        // that did not fit the bound is counted in OutputsOverflowed instead).
        internal long VerdictBound;
        internal long VerdictIncomplete;
        internal long VerdictNoAuthority;
        internal long VerdictInputOnly;
        internal long VerdictWorkerUnproven;
        internal long VerdictStartUnlinked;
        internal long VerdictLogSuppressed;
    }

    /// <summary>
    /// A bounded, observe-only ledger of the native craft, drop and use operations
    /// that ran on this machine. Each seam opens a scope for the operation; drop
    /// outputs and observed Item.AddItem arguments are recorded under it, and the
    /// identity source builds one <c>ItemProducerOperationAuthority</c>: the acting
    /// account, the session, a per-actor operation id and the registry definition
    /// evidence.
    /// <para>
    /// This only records and logs. It never refuses, delays or changes a native
    /// operation, a drop, a use or a craft: every entry point catches its own
    /// failures and returns, a scope that cannot be opened is a null that the seams
    /// treat as "no attribution", and an identity source that throws or reenters
    /// costs the attribution only. Enforcement is a later item.
    /// </para>
    /// <para>
    /// Everything is bounded: ids and tokens to fixed lengths, consumed, output and
    /// parameter lists to fixed counts (the excess is counted, not stored), open
    /// scopes to a fixed depth, the ledger to a fixed ring, authority construction
    /// to a per-second budget, and log lines to a per-key gate plus a per-second cap.
    /// </para>
    /// <para>
    /// The identity source is a linked-in implementation
    /// (<c>ResolveLiveIdentity</c>) or a test replacement. Where neither exists, or
    /// the machine has no application session, an operation is not attributed.
    /// Attribution is not custody: an operation id here is a local attribution id,
    /// not a host-command receipt id, and nothing here is sent on the wire.
    /// </para>
    /// </summary>
    internal static partial class NativeProducerAttribution
    {
        internal const string StatusNotBuilt = "not_built";
        internal const string StatusConstructed = "constructed";
        internal const string StatusRateLimited = "authority_rate_limited";
        internal const string StatusNoSource = "no_identity_source";

        internal const int MaxIdLength = 96;
        internal const int MaxStatusLength = 48;
        internal const int MaxConsumedStacks = 32;
        internal const int MaxOutputStacks = 64;
        internal const int MaxInventoryOutputs = 64;
        internal const int MaxInventoryInsertionDepth = 8;
        internal const int MaxDropSourceDepth = 8;
        internal const int MaxParameterEffects = 16;
        internal const int MaxRecentOperations = 128;
        internal const int MaxActorsPerEpoch = 16;
        internal const int MaxScopeDepth = 8;
        internal const int AuthorityPerSecond = 8;

        /// <summary>
        /// Building an authority reads the campaign head from storage several times.
        /// A burst of world drops (a mob dying) therefore never takes the last tokens
        /// of the budget: they stay for the craft, cancel and use operations.
        /// </summary>
        internal const int DropAuthorityReserve = 4;
        internal const int MaxLogLinesPerSecond = 8;
        internal const int MaxLogKeys = 64;

        /// <summary>
        /// A native craft, cancel or use runs synchronously, so a scope still open
        /// after this long was leaked by a seam that never closed it. It is then
        /// ignored: later drops are not bound to it and it no longer counts toward
        /// the nesting depth.
        /// </summary>
        internal const long MaxScopeAgeMilliseconds = 30000;

        private static readonly object Sync = new object();
        private static readonly NativeProducerOperation[] Ring =
            new NativeProducerOperation[MaxRecentOperations];
        private static int ringNext;
        private static int ringCount;
        private static NativeProducerCounters counters;

        // Operation ids restart for a new session epoch, and are unique per
        // (epoch, actor) because each actor has its own counter inside the epoch.
        private static ulong idEpoch;
        private static readonly Dictionary<ulong, ulong> LastIdByActor =
            new Dictionary<ulong, ulong>();

        private static double authorityTokens = AuthorityPerSecond;
        private static long authorityStamp;

        private static readonly Dictionary<string, int> LogCounts =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private static long logWindowStart;
        private static int logWindowLines;

        // Verdict lines have their own key table and per-second budget, so they can
        // neither starve the operation lines nor change when those are written.
        private static readonly Dictionary<string, int> VerdictLogCounts =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private static long verdictLogWindowStart;
        private static int verdictLogWindowLines;

        /// <summary>Cause values, for the fixed tables below (the highest cause plus one).</summary>
        internal const int VerdictCauseCount = (int)NativeProducerVerdictCause.WorkersTruncated + 1;

        /// <summary>
        /// The verdict log table holds one key per (operation kind, cause): at most five
        /// kinds times sixteen causes, so this bound is never reached and the table never
        /// clears. A test pins that the bound covers every pair.
        /// </summary>
        internal const int MaxVerdictLogKeys = 128;

        /// <summary>A summary of the verdict counters is written at most this often.</summary>
        internal const long VerdictSummaryIntervalMilliseconds = 60000;

        // Outputs counted by cause, and by (operation kind, cause): fixed tables, so the
        // running total each log line carries is exact whatever the log gate suppressed.
        private static readonly long[] VerdictCauseTotals = new long[VerdictCauseCount];
        private static readonly long[] VerdictKeyOutputs = new long[6 * VerdictCauseCount];
        private static bool verdictSummaryArmed;
        private static long verdictSummaryStamp;

        [ThreadStatic] private static NativeProducerScope active;
        [ThreadStatic] private static bool resolving;

        // One AddToInventory call owns one observation frame. The inner
        // Item.AddItem postfix registers its argument observation with the frame;
        // the enclosing postfix labels only observations whose outer owner is
        // this world object's data inventory. It does not witness copied results.
        [ThreadStatic] private static NativeProducerInventoryInsertion activeInventoryInsertion;
        [ThreadStatic] private static NativeProducerDropSourceFrame activeDropSource;

        internal sealed class NativeProducerDropSourceFrame
        {
            internal NativeProducerDropSourceFrame Parent;
            internal NativeProducerDropSource Source;
        }

        internal sealed class NativeProducerInventoryInsertion
        {
            private readonly List<InventoryInsertionRecord> records =
                new List<InventoryInsertionRecord>();

            internal NativeProducerInventoryInsertion Parent;
            internal NativeProducerScope Scope;
            internal object OwnerData;
            internal NativeProducerDestination Destination;
            internal bool HasDestination;
            internal bool Closed;
            internal bool Completed;

            internal bool Register(int index, object owner)
            {
                lock (records)
                {
                    if (Closed || records.Count >= NativeProducerAttribution.MaxInventoryOutputs)
                        return false;
                    records.Add(new InventoryInsertionRecord { Index = index, Owner = owner });
                    return true;
                }
            }

            internal InventoryInsertionRecord[] GetRecords()
            {
                lock (records) return records.ToArray();
            }
        }

        internal struct InventoryInsertionRecord
        {
            internal int Index;
            internal object Owner;
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        /// <summary>Master switch. Tests turn it off to prove attribution is inert.</summary>
        internal static volatile bool Enabled = true;

        /// <summary>
        /// Replaces the linked-in identity source. Production leaves it null; the
        /// tests install a source that returns the identity they model.
        /// </summary>
        internal static Func<NativeProducerRequest, NativeProducerIdentity> IdentitySource { get; set; }

        /// <summary>
        /// Describes the bounded outer owner observed at an Item.AddItem call.
        /// The linked-in production source classifies local, remote and
        /// world-object owners; a test source may supply the same shape directly.
        /// </summary>
        internal static Func<object, NativeProducerDestination> InventoryDestinationSource { get; set; }

        /// <summary>
        /// Captures the Item argument observed at an Item.AddItem call for an
        /// already classified outer owner. The linked-in production source reads
        /// the argument's digest and worker claim; a test source may supply the
        /// same shape. This does not observe the native copied/merged result.
        /// </summary>
        internal static Func<Item, NativeProducerDestination, NativeProducerOutput?> InventoryOutputSource { get; set; }

        /// <summary>
        /// Resolves the output's worker ids against the live campaign worker
        /// registry. Production installs the live resolver; a portable suite may
        /// install a model. A null resolver, a missing authority or a registry
        /// refusal is reported as NoAuthority/RegistryRefused, never as Resolved.
        /// </summary>
        internal static Func<object, Item, NativeProducerWorkerCustodyStatus>
            WorkerCustodyResolver { get; set; }

        /// <summary>
        /// Produces scope-, operation-, item- and output-bound worker custody
        /// evidence for inventory outputs. The ledger rechecks the exact output
        /// after this callback and consumes the retained evidence only after its
        /// final authority and passive-currentness checks.
        /// </summary>
        internal static Func<NativeProducerScope, object, Item,
            NativeProducerOperation, NativeProducerOutput,
            NativeProducerWorkerCustodyEvidence> WorkerCustodyEvidenceResolver { get; set; }

        /// <summary>Receives every ledger log line when set; production logs through the linked sink.</summary>
        internal static Action<bool, string> LogSink { get; set; }

        /// <summary>Milliseconds on the ledger's budget clock; tests replace it.</summary>
        internal static Func<long> ClockMilliseconds { get; set; } = () => Clock.ElapsedMilliseconds;

        // Implemented by the product-side partial that has the live session, the
        // character registry and the campaign enrollment. A project that does not
        // link it simply has no live source, and the calls vanish.
        static partial void ResolveLiveIdentity(NativeProducerRequest request,
            NativeProducerIdentity identity);

        static partial void WriteLiveLog(bool warning, string message);

        /// <summary>
        /// Opens the attribution of one native operation about to run. Returns null
        /// when the operation is not attributed (disabled, no session, nested too
        /// deep, reentrant or failed); the caller then simply runs the operation.
        /// </summary>
        internal static NativeProducerScope Begin(NativeProducerKind kind, string definitionId,
            bool playerInitiated, NativeProducerStack[] consumed = null,
            string[] parameterEffects = null)
            => Begin(kind, definitionId, playerInitiated, consumed, parameterEffects,
                default(NativeProducerOperationSource), default(NativeProducerStartLink));

        /// <summary>
        /// The same as the shorter <c>Begin</c>, with the object the operation ran at
        /// and the link to the start this machine recorded for the same job. Either
        /// may be the empty default: the record then simply names nothing, and the
        /// operation is attributed exactly as before.
        /// </summary>
        internal static NativeProducerScope Begin(NativeProducerKind kind, string definitionId,
            bool playerInitiated, NativeProducerStack[] consumed, string[] parameterEffects,
            NativeProducerOperationSource source, NativeProducerStartLink startLink)
            => Begin(kind, definitionId, playerInitiated, consumed, parameterEffects, source,
                startLink, null);

        /// <summary>
        /// The same, for a start link whose payer depends on who the record's actor
        /// is. The seam does not read an identity of its own: <paramref name="startLinkOfActor"/>
        /// is called once, with the actor this operation is bound to, and returns the
        /// link (or the empty default). The payer of such a link and the actor of its
        /// record therefore come from one identity read. A callback that throws costs
        /// the link only: the operation is opened without one.
        /// </summary>
        internal static NativeProducerScope Begin(NativeProducerKind kind, string definitionId,
            bool playerInitiated, NativeProducerStack[] consumed, string[] parameterEffects,
            NativeProducerOperationSource source, Func<ulong, NativeProducerStartLink> startLinkOfActor)
            => Begin(kind, definitionId, playerInitiated, consumed, parameterEffects, source,
                default(NativeProducerStartLink), startLinkOfActor);

        private static NativeProducerScope Begin(NativeProducerKind kind, string definitionId,
            bool playerInitiated, NativeProducerStack[] consumed, string[] parameterEffects,
            NativeProducerOperationSource source, NativeProducerStartLink startLink,
            Func<ulong, NativeProducerStartLink> startLinkOfActor)
        {
            if (!Enabled || kind == NativeProducerKind.None) return null;
            try
            {
                if (resolving)
                {
                    Bump(ref counters.SkippedReentrant);
                    return null;
                }
                long openedAt = ClockMilliseconds();
                // A scope that is closed or stale drops out of the chain, so a
                // leaked scope is not kept alive (with its authority) by its successors.
                NativeProducerScope parent = active;
                while (parent != null && !IsOpen(parent, openedAt)) parent = parent.Parent;
                if (Depth(parent, openedAt) >= MaxScopeDepth)
                {
                    Bump(ref counters.SkippedDepth);
                    return null;
                }

                Bump(ref counters.Begun);
                bool buildAuthority = TryTakeAuthorityToken(
                    kind == NativeProducerKind.WorldDrop ? DropAuthorityReserve : 0);
                var request = new NativeProducerRequest(kind, SanitizeId(definitionId),
                    playerInitiated, buildAuthority);
                NativeProducerIdentity identity = ResolveIdentity(request);
                if (identity == null)
                {
                    Bump(ref counters.SkippedIdentityFailure);
                    return null;
                }
                if (identity.ActorSteamId == 0UL || identity.SessionEpoch == 0UL)
                {
                    Bump(ref counters.SkippedUnbound);
                    return null;
                }

                // "constructed" is true only when an authority object came with it.
                string status = SanitizeToken(identity.AuthorityStatus);
                if (identity.Authority != null) status = StatusConstructed;
                else if (status == StatusConstructed) status = StatusNotBuilt;
                if (identity.Authority == null && !buildAuthority && status == StatusNotBuilt)
                    status = StatusRateLimited;
                var bound = new NativeProducerIdentity
                {
                    ActorSteamId = identity.ActorSteamId,
                    SessionEpoch = identity.SessionEpoch,
                    LobbyId = identity.LobbyId,
                    ActorIsHost = identity.ActorIsHost,
                    Authority = identity.Authority,
                    AuthorityStatus = status
                };
                if (identity.Authority != null) Bump(ref counters.AuthorityConstructed);
                else if (status == StatusRateLimited) Bump(ref counters.AuthorityRateLimited);
                else Bump(ref counters.AuthorityRefused);

                if (!TryAllocateOperationId(bound, out ulong operationId))
                {
                    Bump(ref counters.SkippedIdentityFailure);
                    return null;
                }

                if (startLinkOfActor != null)
                    startLink = StartLinkOfActor(startLinkOfActor, bound.ActorSteamId);
                var operation = new NativeProducerOperation(operationId, kind, bound,
                    request.DefinitionId, playerInitiated, BoundConsumed(consumed),
                    BoundEffects(parameterEffects), source, startLink);
                var scope = new NativeProducerScope(operation, parent, openedAt);
                active = scope;
                return scope;
            }
            catch (Exception exception)
            {
                ReportFault("begin", exception);
                return null;
            }
        }

        // The seam's link for the actor the operation was just bound to. A seam that
        // cannot say names no start; the operation itself is opened all the same.
        private static NativeProducerStartLink StartLinkOfActor(
            Func<ulong, NativeProducerStartLink> source, ulong actorSteamId)
        {
            try
            {
                return source(actorSteamId);
            }
            catch (Exception exception)
            {
                ReportFault("start-link", exception);
                return default(NativeProducerStartLink);
            }
        }

        /// <summary>
        /// Binds a concrete world drop to the innermost open operation on this
        /// thread, or records it as an operation of its own when none is open.
        /// True when the drop is bound to an operation (an output list that is
        /// already full still counts: the operation exists and the overflow is
        /// counted); false when nothing could be attributed: the ledger is off,
        /// the machine has no session, the operation could not be opened, or
        /// the attempt failed. A caller that must not announce an unattributed
        /// drop asks this; the ledger itself still only records and logs.
        /// </summary>
        internal static bool RecordDropOutput(string itemId, int count)
            => RecordDropOutput(itemId, count, default(NativeProducerDropContext));

        internal static bool RecordDropOutput(string itemId, int count,
            NativeProducerDropContext dropContext)
            => RecordDropOutput(itemId, count, dropContext,
                NativeProducerWorkerCustodyStatus.NoClaim);

        /// <summary>
        /// Resolves and records one native drop against the same captured
        /// producer scope. A callback that replaces the scope or changes the
        /// observed id/count leaves the drop unattributed instead of transferring
        /// a stale worker status to another operation. With no active scope, the
        /// usual standalone world-drop operation is recorded without worker
        /// custody authority.
        /// </summary>
        internal static bool RecordDropOutput(Item item,
            NativeProducerDropContext dropContext, Func<bool> isOutputCurrent = null)
        {
            if (!Enabled || item == null) return false;
            try
            {
                string itemId = item.id;
                int count = item.value;
                NativeProducerScope scope = Innermost();
                if (scope == null)
                    return RecordDropOutput(itemId, count, dropContext,
                        NativeProducerWorkerCustodyStatus.NoAuthority);

                NativeProducerOperation operation = scope.Operation;
                object authority = operation?.Authority;
                NativeProducerWorkerCustodyStatus workerCustody =
                    NativeProducerWorkerCustodyStatus.NoAuthority;
                Func<object, Item, NativeProducerWorkerCustodyStatus> resolver =
                    WorkerCustodyResolver;
                if (resolver != null)
                    workerCustody = resolver(authority, item);

                if (!IsCapturedProducerOperationCurrent(scope, operation, authority) ||
                    !string.Equals(item.id, itemId, StringComparison.Ordinal) ||
                    item.value != count)
                    return false;

                if (isOutputCurrent != null)
                {
                    bool current;
                    try { current = isOutputCurrent(); }
                    catch (Exception) { current = false; }
                    if (!current ||
                        !IsCapturedProducerOperationCurrent(scope, operation, authority) ||
                        !string.Equals(item.id, itemId, StringComparison.Ordinal) ||
                        item.value != count)
                        return false;
                }

                AddOutput(scope, itemId, count, dropContext, workerCustody);
                return true;
            }
            catch (Exception exception)
            {
                ReportFault("drop", exception);
                return false;
            }
        }

        internal static bool RecordDropOutput(string itemId, int count,
            NativeProducerDropContext dropContext,
            NativeProducerWorkerCustodyStatus workerCustodyStatus)
        {
            if (!Enabled) return false;
            try
            {
                NativeProducerScope scope = Innermost();
                if (scope != null)
                {
                    AddOutput(scope, itemId, count, dropContext, workerCustodyStatus);
                    return true;
                }
                NativeProducerScope standalone = Begin(NativeProducerKind.WorldDrop,
                    itemId, playerInitiated: true);
                if (standalone == null) return false;
                AddOutput(standalone, itemId, count, dropContext, workerCustodyStatus);
                CloseScope(standalone, NativeProducerOutcome.Completed, record: true);
                return true;
            }
            catch (Exception exception)
            {
                ReportFault("drop", exception);
                return false;
            }
        }

        /// <summary>
        /// Opens the bounded source context for one WorldGameObject.DropItem or
        /// DropItemAndFly invocation. The frame is popped by the same call's
        /// postfix/finalizer; nested calls keep their own source. Disabled or
        /// over-depth calls return null and the drop keeps an empty source.
        /// </summary>
        internal static NativeProducerDropSourceFrame BeginDropSource(
            string sourceId, long sourceUniqueId)
        {
            if (!Enabled) return null;
            try
            {
                int depth = 0;
                for (NativeProducerDropSourceFrame frame = activeDropSource;
                     frame != null && depth < MaxDropSourceDepth + 1;
                     frame = frame.Parent) depth++;
                if (depth >= MaxDropSourceDepth) return null;
                var created = new NativeProducerDropSourceFrame
                {
                    Parent = activeDropSource,
                    Source = new NativeProducerDropSource(sourceId, sourceUniqueId)
                };
                activeDropSource = created;
                return created;
            }
            catch (Exception exception)
            {
                ReportFault("drop-source-begin", exception);
                return null;
            }
        }

        internal static void EndDropSource(NativeProducerDropSourceFrame frame)
        {
            if (frame == null) return;
            if (ReferenceEquals(activeDropSource, frame))
                activeDropSource = frame.Parent;
        }

        internal static void TryGetCurrentDropSource(
            out string sourceId, out long sourceUniqueId)
        {
            NativeProducerDropSource source = activeDropSource == null
                ? default(NativeProducerDropSource)
                : activeDropSource.Source;
            sourceId = source.Id ?? string.Empty;
            sourceUniqueId = source.UniqueId;
        }

        /// <summary>
        /// Starts an observation frame for one native insertion call. The frame
        /// is the token: only Item.AddItem argument observations registered with it
        /// can receive its outer-owner description. A false result or throw does
        /// not prove whether the resulting inventory changed. Returns null when no
        /// attributed operation is open or the bounded frame depth is reached.
        /// Never throws.
        /// </summary>
        internal static NativeProducerInventoryInsertion BeginInventoryInsertion()
            => BeginInventoryInsertion(null, null, hasDestination: false);

        /// <summary>
        /// Starts a frame for one known world-object insertion method. The
        /// outer owner is described once here and reused for inner Item.AddItem
        /// argument observations whose owner is this object's data inventory, so the common path
        /// does no per-record WGO lookup.
        /// </summary>
        internal static NativeProducerInventoryInsertion BeginInventoryInsertion(
            object destination, object ownerData)
            => BeginInventoryInsertion(destination, ownerData, hasDestination: true);

        /// <summary>
        /// Starts an owner-description frame for one Item.AddItem call outside
        /// every WGO observation frame (for example a WorldZone or data.AddItem path).
        /// It is created only when the owner Item resolves to a world-object
        /// destination; a nested bag needs no frame and stays ItemInventory.
        /// </summary>
        internal static NativeProducerInventoryInsertion BeginDirectInventoryInsertion(
            Item owner)
        {
            if (!Enabled || owner == null) return null;
            try
            {
                NativeProducerScope scope = Innermost();
                if (scope == null) return null;
                if (CurrentInventoryInsertion(scope) != null) return null;
                Func<object, NativeProducerDestination> describe =
                    InventoryDestinationSource;
                if (describe == null) return null;
                NativeProducerDestination described;
                try { described = describe(owner); }
                catch (Exception) { return null; }
                if (!described.IsWorldOwner) return null;
                return BeginInventoryInsertion(owner, owner, described, scope,
                    hasDestination: true);
            }
            catch (Exception exception)
            {
                ReportFault("direct-insertion-begin", exception);
                return null;
            }
        }

        private static NativeProducerInventoryInsertion BeginInventoryInsertion(
            object destination, object ownerData, bool hasDestination)
        {
            if (!Enabled) return null;
            try
            {
                NativeProducerScope scope = Innermost();
                if (scope == null) return null;
                if (InsertionDepth() >= MaxInventoryInsertionDepth) return null;
                NativeProducerDestination described = default(NativeProducerDestination);
                if (hasDestination)
                {
                    Func<object, NativeProducerDestination> describe =
                        InventoryDestinationSource;
                    if (describe == null) return null;
                    try { described = describe(destination); }
                    catch (Exception) { return null; }
                }
                return BeginInventoryInsertion(destination, ownerData, described, scope,
                    hasDestination);
            }
            catch (Exception exception)
            {
                ReportFault("insertion-begin", exception);
                return null;
            }
        }

        private static NativeProducerInventoryInsertion BeginInventoryInsertion(
            object destination, object ownerData, NativeProducerDestination described,
            NativeProducerScope scope, bool hasDestination)
        {
            var frame = new NativeProducerInventoryInsertion
            {
                Parent = activeInventoryInsertion,
                Scope = scope,
                OwnerData = ownerData,
                Destination = described,
                HasDestination = hasDestination
            };
            activeInventoryInsertion = frame;
            return frame;
        }

        /// <summary>
        /// Completes an observation frame. Only records registered with this
        /// frame whose observed outer owner is the world object's own data
        /// inventory receive the world-object owner description; records for a
        /// nested bag keep their Item owner. This does not verify the resulting
        /// item/count in native storage. Returns true when a record was relabeled.
        /// Always
        /// observe-only.
        /// </summary>
        internal static bool CompleteInventoryInsertion(
            NativeProducerInventoryInsertion frame, object destination, object ownerData)
        {
            if (frame == null) return false;
            try
            {
                if (frame.Closed || frame.Completed) return false;
                frame.Completed = true;
                NativeProducerDestination described = default(NativeProducerDestination);
                if (frame.HasDestination && ReferenceEquals(ownerData, frame.OwnerData))
                {
                    described = frame.Destination;
                }
                else
                {
                    Func<object, NativeProducerDestination> describe =
                        InventoryDestinationSource;
                    if (describe != null)
                    {
                        try { described = describe(destination); }
                        catch (Exception) { described = default(NativeProducerDestination); }
                    }
                }
                bool upgraded = false;
                if (described.IsWorldOwner)
                {
                    InventoryInsertionRecord[] records = frame.GetRecords();
                    for (int i = 0; i < records.Length; i++)
                    {
                        if (!ReferenceEquals(records[i].Owner, ownerData)) continue;
                        if (frame.Scope.Operation.TryReplaceInventoryDestination(
                                records[i].Index, described))
                            upgraded = true;
                    }
                }
                return upgraded;
            }
            catch (Exception exception)
            {
                ReportFault("insertion-complete", exception);
                return false;
            }
            finally
            {
                CloseInventoryInsertion(frame);
            }
        }

        private static int InsertionDepth()
        {
            int depth = 0;
            for (NativeProducerInventoryInsertion frame = activeInventoryInsertion;
                 frame != null && depth < MaxInventoryInsertionDepth + 1;
                 frame = frame.Parent)
                if (!frame.Closed) depth++;
            return depth;
        }

        private static NativeProducerInventoryInsertion CurrentInventoryInsertion(
            NativeProducerScope scope)
        {
            for (NativeProducerInventoryInsertion frame = activeInventoryInsertion;
                 frame != null; frame = frame.Parent)
                if (!frame.Closed && ReferenceEquals(frame.Scope, scope)) return frame;
            return null;
        }

        private static void CloseInventoryInsertion(
            NativeProducerInventoryInsertion frame)
        {
            if (frame == null) return;
            frame.Closed = true;
            if (ReferenceEquals(activeInventoryInsertion, frame))
            {
                NativeProducerInventoryInsertion parent = frame.Parent;
                while (parent != null && parent.Closed) parent = parent.Parent;
                activeInventoryInsertion = parent;
            }
        }

        private static void CloseInventoryInsertionsForScope(NativeProducerScope scope)
        {
            for (NativeProducerInventoryInsertion frame = activeInventoryInsertion;
                 frame != null; frame = frame.Parent)
                if (ReferenceEquals(frame.Scope, scope)) frame.Closed = true;
            while (activeInventoryInsertion != null && activeInventoryInsertion.Closed)
                activeInventoryInsertion = activeInventoryInsertion.Parent;
        }

        /// <summary>
        /// Records the Item argument observed at Item.AddItem while an attributed
        /// operation is open. The configured destination source describes its
        /// outer owner. If an insertion frame is open
        /// for this operation, the record registers with that exact frame so only
        /// the enclosing native call can upgrade its destination. Always
        /// observe-only: every failure is a false.
        /// </summary>
        internal static bool RecordInventoryOutput(Item item, object destination)
            => RecordInventoryOutput(item, destination, 0,
                NativeProducerOutputBasis.InputArgument);

        /// <summary>
        /// Records one concrete item read back from the inventory after a native
        /// insertion. The output names that stored item's exact owner (which may
        /// be a nested bag), the value it held before the insertion and the
        /// observed stored result. The frame, bounds, authority and observe-only
        /// behavior are unchanged from <see cref="RecordInventoryOutput"/>.
        /// </summary>
        internal static bool RecordStoredInventoryOutput(Item item, object destination,
            int priorCount)
            => RecordInventoryOutput(item, destination, priorCount,
                NativeProducerOutputBasis.StoredResult);

        private static bool RecordInventoryOutput(Item item, object destination,
            int priorCount, NativeProducerOutputBasis basis)
        {
            if (!Enabled || item == null) return false;
            try
            {
                NativeProducerScope scope = Innermost();
                if (scope == null) return false;
                NativeProducerOperation operation = scope.Operation;
                object authority = operation?.Authority;
                Func<Item, NativeProducerDestination, NativeProducerOutput?> source =
                    InventoryOutputSource;
                if (source == null) return false;

                NativeProducerInventoryInsertion frame = CurrentInventoryInsertion(scope);
                NativeProducerDestination described = default(NativeProducerDestination);
                if (frame != null && frame.HasDestination &&
                    ReferenceEquals(destination, frame.OwnerData))
                {
                    described = frame.Destination;
                }
                else
                {
                    Func<object, NativeProducerDestination> describe =
                        InventoryDestinationSource;
                    if (describe != null)
                    {
                        try { described = describe(destination); }
                        catch (Exception) { described = default(NativeProducerDestination); }
                        if (!IsCapturedProducerOperationCurrent(scope, operation, authority))
                            return false;
                    }
                }

                NativeProducerOutput? created = source(item, described);
                if (!IsCapturedProducerOperationCurrent(scope, operation, authority))
                    return false;
                if (!created.HasValue) return false;
                NativeProducerOutput observed = created.Value.Copy();
                if (observed.ItemId.Length == 0) return false;

                NativeProducerWorkerCustodyStatus workerStatus =
                    observed.WorkerIds == null || observed.WorkerIds.Length == 0
                        ? NativeProducerWorkerCustodyStatus.NoClaim
                        : NativeProducerWorkerCustodyStatus.NoAuthority;
                if (observed.WorkerIds != null && observed.WorkerIds.Length > 0)
                {
                    Func<NativeProducerScope, object, Item,
                        NativeProducerOperation, NativeProducerOutput,
                        NativeProducerWorkerCustodyEvidence> resolver =
                        WorkerCustodyEvidenceResolver;
                    NativeProducerWorkerCustodyEvidence evidence = resolver == null
                        ? null
                        : resolver(scope, authority, item, operation, observed.Copy());
                    if (!IsCapturedProducerOperationCurrent(scope, operation, authority))
                        return false;

                    if (evidence != null)
                    {
                        workerStatus = evidence.Status;
                        NativeProducerOutput? afterResolver = source(item, described);
                        if (!IsCapturedProducerOperationCurrent(scope, operation, authority))
                            return false;
                        if (!afterResolver.HasValue ||
                            !observed.HasSameObservation(afterResolver.Value) ||
                            !evidence.IsBoundTo(scope, operation, authority, item, observed))
                        {
                            workerStatus = NativeProducerWorkerCustodyStatus.RegistryRefused;
                        }
                        else if (evidence.Status == NativeProducerWorkerCustodyStatus.Resolved)
                        {
                            // The authority reader is deliberately the last
                            // callback-capable reader. Item, registry and
                            // campaign-binding evidence below is passive.
                            if (!evidence.RevalidateAuthority())
                                workerStatus = NativeProducerWorkerCustodyStatus.HeadStale;
                            else if (!IsCapturedProducerOperationCurrent(
                                         scope, operation, authority))
                                return false;
                            else if (!evidence.IsPassivelyCurrent())
                                workerStatus = NativeProducerWorkerCustodyStatus.RegistryRefused;
                        }
                    }
                }

                NativeProducerOutput output = observed;
                if (basis == NativeProducerOutputBasis.StoredResult)
                    output = output.WithStoredResult(priorCount);
                output = output.WithWorkerCustody(workerStatus);
                if (!scope.Operation.TryAddInventoryOutput(output, out int index))
                {
                    Bump(ref counters.InventoryOutputsOverflowed);
                    LogInventoryOverflow(scope.Operation);
                    return false;
                }
                if (frame != null) frame.Register(index, destination);
                return true;
            }
            catch (Exception exception)
            {
                ReportFault("inventory", exception);
                return false;
            }
        }

        private static bool IsCapturedProducerOperationCurrent(
            NativeProducerScope scope, NativeProducerOperation operation,
            object authority) =>
            scope != null && operation != null && !scope.Closed &&
            ReferenceEquals(Innermost(), scope) &&
            ReferenceEquals(scope.Operation, operation) &&
            ReferenceEquals(operation.Authority, authority);

        private static void LogInventoryOverflow(NativeProducerOperation operation)
        {
            if (operation == null) return;
            bool due;
            lock (Sync)
            {
                due = !operation.InventoryOverflowLogged;
                operation.InventoryOverflowLogged = true;
            }
            if (!due) return;
            Write(true, "[NativeProducer] inventory output overflow for kind=" +
                operation.Kind + " def=" + operation.DefinitionTable + ":" +
                operation.DefinitionId + " (cap=" + MaxInventoryOutputs +
                "); the excess was counted, not stored");
        }

        /// <summary>The innermost open scope on this thread, or null.</summary>
        internal static NativeProducerScope Innermost()
        {
            NativeProducerScope scope = active;
            if (scope == null) return null;
            long now = ClockMilliseconds();
            while (scope != null && !IsOpen(scope, now)) scope = scope.Parent;
            return scope;
        }

        private static bool IsOpen(NativeProducerScope scope, long now)
            => !scope.Closed && now - scope.OpenedAtMilliseconds <= MaxScopeAgeMilliseconds;

        internal static void AddOutput(NativeProducerScope scope, string itemId, int count)
            => AddOutput(scope, itemId, count, default(NativeProducerDropContext));

        internal static void AddOutput(NativeProducerScope scope, string itemId, int count,
            NativeProducerDropContext dropContext)
            => AddOutput(scope, itemId, count, dropContext,
                NativeProducerWorkerCustodyStatus.NoClaim);

        internal static void AddOutput(NativeProducerScope scope, string itemId, int count,
            NativeProducerDropContext dropContext,
            NativeProducerWorkerCustodyStatus workerCustodyStatus)
        {
            if (scope == null) return;
            try
            {
                string id = SanitizeId(itemId);
                if (id.Length == 0 || scope.Closed) return;
                if (!scope.Operation.TryAddOutput(id, count, dropContext,
                        workerCustodyStatus))
                    Bump(ref counters.OutputsOverflowed);
            }
            catch (Exception exception)
            {
                ReportFault("output", exception);
            }
        }

        internal static void CloseScope(NativeProducerScope scope, NativeProducerOutcome outcome,
            bool record)
        {
            if (scope == null) return;
            try
            {
                lock (Sync)
                {
                    if (scope.Closed) return;
                    scope.Closed = true;
                }
                if (ReferenceEquals(active, scope))
                {
                    NativeProducerScope parent = scope.Parent;
                    while (parent != null && parent.Closed) parent = parent.Parent;
                    active = parent;
                }
                CloseInventoryInsertionsForScope(scope);
                if (!record)
                {
                    scope.Operation.Finish(NativeProducerOutcome.Aborted);
                    Bump(ref counters.Discarded);
                    return;
                }
                scope.Operation.Finish(outcome);
                lock (Sync)
                {
                    Ring[ringNext] = scope.Operation;
                    ringNext = (ringNext + 1) % MaxRecentOperations;
                    if (ringCount < MaxRecentOperations) ringCount++;
                    counters.Recorded++;
                    switch (outcome)
                    {
                        case NativeProducerOutcome.Completed: counters.Completed++; break;
                        case NativeProducerOutcome.Incomplete: counters.Incomplete++; break;
                        case NativeProducerOutcome.Aborted: counters.Aborted++; break;
                    }
                }
                LogOperation(scope.Operation);
                RecordVerdicts(scope.Operation);
            }
            catch (Exception exception)
            {
                ReportFault("close", exception);
            }
        }

        /// <summary>The most recent operations, newest first, at most <paramref name="max"/>.</summary>
        internal static NativeProducerOperation[] Recent(int max = MaxRecentOperations)
            => Recent(0UL, false, max);

        /// <summary>The most recent operations of one actor, newest first.</summary>
        internal static NativeProducerOperation[] RecentFor(ulong actorSteamId,
            int max = MaxRecentOperations)
            => Recent(actorSteamId, true, max);

        private static NativeProducerOperation[] Recent(ulong actor, bool filter, int max)
        {
            var result = new List<NativeProducerOperation>();
            lock (Sync)
            {
                for (int i = 0; i < ringCount && result.Count < max; i++)
                {
                    int index = (ringNext - 1 - i + MaxRecentOperations * 2) % MaxRecentOperations;
                    NativeProducerOperation operation = Ring[index];
                    if (operation == null) continue;
                    if (filter && operation.ActorSteamId != actor) continue;
                    result.Add(operation);
                }
            }
            return result.ToArray();
        }

        internal static NativeProducerCounters Snapshot()
        {
            lock (Sync) return counters;
        }

        /// <summary>
        /// The verdict for one world-drop output of a closed operation: whether the
        /// ledger saw it belong to that operation. Pure: it reads only the
        /// operation's frozen record and the output, so it can be asked again at any
        /// time and gives the same answer. An operation that is still open is
        /// <see cref="NativeProducerVerdict.Incomplete"/>; no operation is
        /// <see cref="NativeProducerVerdict.None"/>.
        /// </summary>
        internal static NativeProducerVerdict Classify(NativeProducerOperation operation,
            NativeProducerStack output)
            => VerdictOfCause(Judge(operation, output));

        /// <summary>
        /// The verdict for one inventory output (an observed Item.AddItem argument or
        /// stored result) of a closed operation. Pure, like the drop overload.
        /// </summary>
        internal static NativeProducerVerdict Classify(NativeProducerOperation operation,
            NativeProducerOutput output)
            => VerdictOfCause(Judge(operation, output));

        /// <summary>The reason that decided <see cref="Classify(NativeProducerOperation, NativeProducerStack)"/>.</summary>
        internal static NativeProducerVerdictCause Judge(NativeProducerOperation operation,
            NativeProducerStack output)
        {
            NativeProducerVerdictCause wide = JudgeOperation(operation);
            if (wide != NativeProducerVerdictCause.Bound) return wide;
            return JudgeWorkerCustody(output.WorkerCustodyStatus, NativeProducerVerdictCause.DropCustody);
        }

        /// <summary>The reason that decided <see cref="Classify(NativeProducerOperation, NativeProducerOutput)"/>.</summary>
        internal static NativeProducerVerdictCause Judge(NativeProducerOperation operation,
            NativeProducerOutput output)
        {
            NativeProducerVerdictCause wide = JudgeOperation(operation);
            if (wide != NativeProducerVerdictCause.Bound) return wide;
            // The stored result is unknown: only the argument handed to the insertion
            // was read, so nothing says what the inventory now holds.
            if (output.Basis == NativeProducerOutputBasis.InputArgument)
                return NativeProducerVerdictCause.InputArgument;
            // The exact content of the item was not read.
            if (output.ContentDigest == null) return NativeProducerVerdictCause.DigestUnread;
            // An absent claim that was refused or failed to read proves nothing about
            // workers, and a worker set cut at the bound is not the whole set.
            if (output.ClaimStatus == NativeProducerClaimReadStatus.Refused)
                return NativeProducerVerdictCause.ClaimRefused;
            if (output.ClaimStatus == NativeProducerClaimReadStatus.Unreadable)
                return NativeProducerVerdictCause.ClaimUnreadable;
            if (output.WorkersTruncated) return NativeProducerVerdictCause.WorkersTruncated;
            return JudgeWorkerCustody(output.WorkerCustodyStatus, NativeProducerVerdictCause.WorkerCustody);
        }

        /// <summary>The verdict a cause belongs to.</summary>
        internal static NativeProducerVerdict VerdictOfCause(NativeProducerVerdictCause cause)
        {
            switch (cause)
            {
                case NativeProducerVerdictCause.Bound:
                    return NativeProducerVerdict.Bound;
                case NativeProducerVerdictCause.RunPaused:
                case NativeProducerVerdictCause.RunAborted:
                case NativeProducerVerdictCause.RunOpen:
                case NativeProducerVerdictCause.DigestUnread:
                    return NativeProducerVerdict.Incomplete;
                case NativeProducerVerdictCause.NoAuthorityBuilt:
                case NativeProducerVerdictCause.DropCustody:
                case NativeProducerVerdictCause.WorkerCustody:
                    return NativeProducerVerdict.NoAuthority;
                case NativeProducerVerdictCause.NoStartLink:
                    return NativeProducerVerdict.StartUnlinked;
                case NativeProducerVerdictCause.InputArgument:
                    return NativeProducerVerdict.InputOnly;
                case NativeProducerVerdictCause.WorkerUnresolved:
                case NativeProducerVerdictCause.WorkerHeadStale:
                case NativeProducerVerdictCause.WorkerRegistryRefused:
                case NativeProducerVerdictCause.WorkerStatusUnknown:
                case NativeProducerVerdictCause.ClaimRefused:
                case NativeProducerVerdictCause.ClaimUnreadable:
                case NativeProducerVerdictCause.WorkersTruncated:
                    return NativeProducerVerdict.WorkerUnproven;
                default:
                    return NativeProducerVerdict.None;
            }
        }

        /// <summary>The closed token a cause is written as in a log line.</summary>
        internal static string CauseToken(NativeProducerVerdictCause cause)
        {
            switch (cause)
            {
                case NativeProducerVerdictCause.Bound: return "bound";
                case NativeProducerVerdictCause.RunPaused: return "run_paused";
                case NativeProducerVerdictCause.RunAborted: return "run_aborted";
                case NativeProducerVerdictCause.RunOpen: return "run_open";
                case NativeProducerVerdictCause.DigestUnread: return "digest_unread";
                case NativeProducerVerdictCause.NoAuthorityBuilt: return "no_authority_built";
                case NativeProducerVerdictCause.DropCustody: return "drop_custody";
                case NativeProducerVerdictCause.WorkerCustody: return "worker_custody";
                case NativeProducerVerdictCause.NoStartLink: return "no_start_link";
                case NativeProducerVerdictCause.InputArgument: return "input_argument";
                case NativeProducerVerdictCause.WorkerUnresolved: return "worker_unresolved";
                case NativeProducerVerdictCause.WorkerHeadStale: return "worker_head_stale";
                case NativeProducerVerdictCause.WorkerRegistryRefused: return "worker_registry_refused";
                case NativeProducerVerdictCause.WorkerStatusUnknown: return "worker_status_unknown";
                case NativeProducerVerdictCause.ClaimRefused: return "claim_refused";
                case NativeProducerVerdictCause.ClaimUnreadable: return "claim_unreadable";
                case NativeProducerVerdictCause.WorkersTruncated: return "workers_truncated";
                default: return "none";
            }
        }

        // What holds for every output of the operation: it ran to its end, an
        // authority was built for it and, for a craft completion the local player ran,
        // the start this machine recorded is linked. Bound here means "nothing
        // operation-wide is missing"; the output decides the rest. An autopsy
        // extraction is not asked for a start: the start path records none for a
        // body-part extraction (RecipeTakesMaterials is false), so none is ever there.
        private static NativeProducerVerdictCause JudgeOperation(NativeProducerOperation operation)
        {
            if (operation == null) return NativeProducerVerdictCause.None;
            switch (operation.Outcome)
            {
                case NativeProducerOutcome.Completed: break;
                case NativeProducerOutcome.Incomplete: return NativeProducerVerdictCause.RunPaused;
                case NativeProducerOutcome.Aborted: return NativeProducerVerdictCause.RunAborted;
                default: return NativeProducerVerdictCause.RunOpen;
            }
            if (!operation.AuthorityConstructed) return NativeProducerVerdictCause.NoAuthorityBuilt;
            if (operation.PlayerInitiated && !operation.StartLink.IsPresent &&
                operation.Kind == NativeProducerKind.CraftOutput)
                return NativeProducerVerdictCause.NoStartLink;
            return NativeProducerVerdictCause.Bound;
        }

        private static NativeProducerVerdictCause JudgeWorkerCustody(
            NativeProducerWorkerCustodyStatus status, NativeProducerVerdictCause noAuthorityCause)
        {
            switch (status)
            {
                case NativeProducerWorkerCustodyStatus.NoClaim:
                case NativeProducerWorkerCustodyStatus.Resolved:
                    return NativeProducerVerdictCause.Bound;
                case NativeProducerWorkerCustodyStatus.NoAuthority:
                    return noAuthorityCause;
                case NativeProducerWorkerCustodyStatus.Unresolved:
                    return NativeProducerVerdictCause.WorkerUnresolved;
                case NativeProducerWorkerCustodyStatus.HeadStale:
                    return NativeProducerVerdictCause.WorkerHeadStale;
                case NativeProducerWorkerCustodyStatus.RegistryRefused:
                    return NativeProducerVerdictCause.WorkerRegistryRefused;
                default:
                    // Any value this build does not know: never read as proven.
                    return NativeProducerVerdictCause.WorkerStatusUnknown;
            }
        }

        // Counts and logs the verdict of every concrete output of a closed, recorded
        // operation. The outputs are frozen at close and bounded, so the work is too.
        // A failure costs the verdicts only.
        private static void RecordVerdicts(NativeProducerOperation operation)
        {
            try
            {
                NativeProducerStack[] drops = operation.GetOutputs();
                NativeProducerOutput[] inventory = operation.GetInventoryOutputs();
                if (drops.Length == 0 && inventory.Length == 0) return;

                var tally = new long[VerdictCauseCount];
                for (int i = 0; i < drops.Length; i++)
                    tally[(int)Judge(operation, drops[i])]++;
                for (int i = 0; i < inventory.Length; i++)
                    tally[(int)Judge(operation, inventory[i])]++;

                int kind = (int)operation.Kind;
                lock (Sync)
                {
                    for (int c = (int)NativeProducerVerdictCause.Bound; c < VerdictCauseCount; c++)
                    {
                        long n = tally[c];
                        if (n == 0) continue;
                        VerdictCauseTotals[c] += n;
                        if (kind >= 0 && kind < 6) VerdictKeyOutputs[kind * VerdictCauseCount + c] += n;
                        switch (VerdictOfCause((NativeProducerVerdictCause)c))
                        {
                            case NativeProducerVerdict.Bound: counters.VerdictBound += n; break;
                            case NativeProducerVerdict.Incomplete: counters.VerdictIncomplete += n; break;
                            case NativeProducerVerdict.NoAuthority: counters.VerdictNoAuthority += n; break;
                            case NativeProducerVerdict.InputOnly: counters.VerdictInputOnly += n; break;
                            case NativeProducerVerdict.WorkerUnproven: counters.VerdictWorkerUnproven += n; break;
                            case NativeProducerVerdict.StartUnlinked: counters.VerdictStartUnlinked += n; break;
                        }
                    }
                }
                for (int c = (int)NativeProducerVerdictCause.Bound; c < VerdictCauseCount; c++)
                    if (tally[c] > 0) LogVerdict(operation, (NativeProducerVerdictCause)c, tally[c]);
                MaybeWriteVerdictSummary();
            }
            catch (Exception exception)
            {
                ReportFault("verdict", exception);
            }
        }

        private static void LogVerdict(NativeProducerOperation operation,
            NativeProducerVerdictCause cause, long outputs)
        {
            // One key per (kind, cause): a cause belongs to one verdict, and two causes
            // that share a verdict are never apportioned to each other.
            string key = operation.Kind + "|" + CauseToken(cause);
            int seen;
            long keyOutputs;
            string totals;
            long now = ClockMilliseconds();
            lock (Sync)
            {
                if (!TakeLogSlot(VerdictLogCounts, MaxVerdictLogKeys, key, now,
                        ref verdictLogWindowStart, ref verdictLogWindowLines, out seen))
                {
                    counters.VerdictLogSuppressed++;
                    return;
                }
                int kind = (int)operation.Kind;
                keyOutputs = kind >= 0 && kind < 6
                    ? VerdictKeyOutputs[kind * VerdictCauseCount + (int)cause] : 0L;
                totals = VerdictTotalsText();
            }
            Write(false, DescribeVerdict(operation, cause, outputs, keyOutputs, totals) +
                (seen > 1 ? " (similar verdict #" +
                    seen.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty));
        }

        /// <summary>
        /// One closed-vocabulary line naming a verdict, the cause that decided it and the
        /// operation it is about. <paramref name="keyOutputs"/> is the running count of
        /// outputs with this kind and cause, and <paramref name="totals"/> the running
        /// per-verdict totals, so the last line written for a key reads as a count.
        /// </summary>
        internal static string DescribeVerdict(NativeProducerOperation operation,
            NativeProducerVerdictCause cause, long outputs, long keyOutputs, string totals)
        {
            return "[NativeProducer] verdict=" + VerdictOfCause(cause) +
                " verdict_outputs=" + outputs.ToString(CultureInfo.InvariantCulture) +
                " op=" + operation.OperationId.ToString(CultureInfo.InvariantCulture) +
                " kind=" + operation.Kind +
                " actor=" + operation.ActorSteamId.ToString(CultureInfo.InvariantCulture) +
                " epoch=" + operation.SessionEpoch.ToString("x", CultureInfo.InvariantCulture) +
                " def=" + operation.DefinitionTable + ":" + operation.DefinitionId +
                " site=" + operation.Site +
                " run=" + (operation.PlayerInitiated ? "player" : "campaign") +
                " outcome=" + operation.Outcome +
                " authority=" + operation.AuthorityStatus +
                DescribeSourceAndLink(operation) +
                " cause=" + CauseToken(cause) +
                " key_outputs=" + keyOutputs.ToString(CultureInfo.InvariantCulture) +
                " totals=" + totals;
        }

        // The six verdict totals as one token. The caller holds Sync.
        private static string VerdictTotalsText()
        {
            return "bound:" + counters.VerdictBound.ToString(CultureInfo.InvariantCulture) +
                ",incomplete:" + counters.VerdictIncomplete.ToString(CultureInfo.InvariantCulture) +
                ",no_authority:" + counters.VerdictNoAuthority.ToString(CultureInfo.InvariantCulture) +
                ",input_only:" + counters.VerdictInputOnly.ToString(CultureInfo.InvariantCulture) +
                ",worker_unproven:" + counters.VerdictWorkerUnproven.ToString(CultureInfo.InvariantCulture) +
                ",start_unlinked:" + counters.VerdictStartUnlinked.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The verdict counters as one closed-vocabulary line: the six verdict totals, the
        /// operations recorded, what overflowed the output bounds (those outputs get no
        /// verdict), the verdict lines the gate suppressed, and every cause seen with its
        /// count. This is how a live run reads the counters: the ledger writes it itself at
        /// most once per <see cref="VerdictSummaryIntervalMilliseconds"/> while operations
        /// close, and any later reader (a command, a save) can ask for it.
        /// </summary>
        internal static string DescribeVerdictCounters()
        {
            lock (Sync) return VerdictSummaryText();
        }

        // The caller holds Sync.
        private static string VerdictSummaryText()
        {
            var text = new StringBuilder("[NativeProducer] verdict-summary ");
            text.Append("recorded=").Append(counters.Recorded.ToString(CultureInfo.InvariantCulture))
                .Append(" overflow=")
                .Append(counters.OutputsOverflowed.ToString(CultureInfo.InvariantCulture)).Append('+')
                .Append(counters.InventoryOutputsOverflowed.ToString(CultureInfo.InvariantCulture))
                .Append(" log_suppressed=")
                .Append(counters.VerdictLogSuppressed.ToString(CultureInfo.InvariantCulture))
                .Append(" totals=").Append(VerdictTotalsText()).Append(" causes=");
            bool any = false;
            for (int c = (int)NativeProducerVerdictCause.Bound; c < VerdictCauseCount; c++)
            {
                if (VerdictCauseTotals[c] == 0) continue;
                if (any) text.Append(',');
                any = true;
                text.Append(CauseToken((NativeProducerVerdictCause)c)).Append(':')
                    .Append(VerdictCauseTotals[c].ToString(CultureInfo.InvariantCulture));
            }
            if (!any) text.Append("none");
            return text.ToString();
        }

        // The counters have no other reader in the product, so while operations close the
        // ledger writes the summary itself: the first closed operation with outputs starts
        // the interval, and the next one after it elapsed writes the line and starts it
        // again. A clock that went backwards only restarts the interval.
        private static void MaybeWriteVerdictSummary()
        {
            string line;
            long now = ClockMilliseconds();
            lock (Sync)
            {
                if (!verdictSummaryArmed || now < verdictSummaryStamp)
                {
                    verdictSummaryArmed = true;
                    verdictSummaryStamp = now;
                    return;
                }
                if (now - verdictSummaryStamp < VerdictSummaryIntervalMilliseconds) return;
                verdictSummaryStamp = now;
                line = VerdictSummaryText();
            }
            Write(false, line);
        }

        /// <summary>
        /// Restores the production hooks (no replacement identity source, no log
        /// sink, the real budget clock, enabled) and clears the ledger. Tests call it
        /// before and after installing their own.
        /// </summary>
        internal static void ResetHooks()
        {
            Enabled = true;
            IdentitySource = null;
            InventoryDestinationSource = null;
            InventoryOutputSource = null;
            WorkerCustodyResolver = null;
            WorkerCustodyEvidenceResolver = null;
            LogSink = null;
            ClockMilliseconds = () => Clock.ElapsedMilliseconds;
            Reset();
        }

        /// <summary>Clears the ledger, counters, ids and budgets. The hooks stay as set.</summary>
        internal static void Reset()
        {
            lock (Sync)
            {
                Array.Clear(Ring, 0, Ring.Length);
                ringNext = 0;
                ringCount = 0;
                counters = default(NativeProducerCounters);
                idEpoch = 0UL;
                LastIdByActor.Clear();
                authorityTokens = AuthorityPerSecond;
                authorityStamp = 0;
                LogCounts.Clear();
                logWindowStart = 0;
                logWindowLines = 0;
                VerdictLogCounts.Clear();
                verdictLogWindowStart = 0;
                verdictLogWindowLines = 0;
                Array.Clear(VerdictCauseTotals, 0, VerdictCauseTotals.Length);
                Array.Clear(VerdictKeyOutputs, 0, VerdictKeyOutputs.Length);
                verdictSummaryArmed = false;
                verdictSummaryStamp = 0;
            }
            active = null;
            resolving = false;
            activeInventoryInsertion = null;
            activeDropSource = null;
        }

        private static NativeProducerIdentity ResolveIdentity(NativeProducerRequest request)
        {
            resolving = true;
            try
            {
                Func<NativeProducerRequest, NativeProducerIdentity> source = IdentitySource;
                if (source != null) return source(request);
                var identity = new NativeProducerIdentity { AuthorityStatus = StatusNoSource };
                ResolveLiveIdentity(request, identity);
                return identity;
            }
            catch (Exception exception)
            {
                ReportFault("identity", exception);
                return null;
            }
            finally
            {
                resolving = false;
            }
        }

        private static bool TryAllocateOperationId(NativeProducerIdentity identity, out ulong id)
        {
            id = 0UL;
            lock (Sync)
            {
                if (idEpoch != identity.SessionEpoch)
                {
                    idEpoch = identity.SessionEpoch;
                    LastIdByActor.Clear();
                }
                LastIdByActor.TryGetValue(identity.ActorSteamId, out ulong last);
                if (last == 0UL && LastIdByActor.Count >= MaxActorsPerEpoch) return false;
                if (last >= ulong.MaxValue - 1UL) return false;
                id = last + 1UL;
                LastIdByActor[identity.ActorSteamId] = id;
                return true;
            }
        }

        private static bool TryTakeAuthorityToken(int reserve)
        {
            lock (Sync)
            {
                long now = ClockMilliseconds();
                long elapsed = now - authorityStamp;
                authorityStamp = now;
                if (elapsed > 0)
                {
                    authorityTokens = Math.Min(AuthorityPerSecond,
                        authorityTokens + elapsed * (AuthorityPerSecond / 1000.0));
                }
                if (authorityTokens < 1.0 + reserve) return false;
                authorityTokens -= 1.0;
                return true;
            }
        }

        private static int Depth(NativeProducerScope scope, long now)
        {
            int depth = 0;
            for (; scope != null && depth <= MaxScopeDepth; scope = scope.Parent)
                if (IsOpen(scope, now)) depth++;
            return depth;
        }

        private static NativeProducerStack[] BoundConsumed(NativeProducerStack[] consumed)
        {
            if (consumed == null || consumed.Length == 0) return null;
            var kept = new List<NativeProducerStack>(Math.Min(consumed.Length, MaxConsumedStacks));
            for (int i = 0; i < consumed.Length && kept.Count < MaxConsumedStacks; i++)
            {
                string id = SanitizeId(consumed[i].ItemId);
                if (id.Length == 0) continue;
                kept.Add(new NativeProducerStack(id, consumed[i].Count));
            }
            return kept.ToArray();
        }

        private static string[] BoundEffects(string[] effects)
        {
            if (effects == null || effects.Length == 0) return null;
            var kept = new List<string>(Math.Min(effects.Length, MaxParameterEffects));
            for (int i = 0; i < effects.Length && kept.Count < MaxParameterEffects; i++)
            {
                string name = SanitizeId(effects[i]);
                if (name.Length != 0) kept.Add(name);
            }
            return kept.ToArray();
        }

        /// <summary>
        /// Keeps a game-supplied id to a fixed length and a closed character set so
        /// no log line or record can carry arbitrary text.
        /// </summary>
        internal static string SanitizeId(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            int length = Math.Min(value.Length, MaxIdLength);
            var builder = new StringBuilder(length);
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == ':' || c == '.' ||
                    c == '-' || c == '/';
                builder.Append(allowed ? c : '?');
            }
            return builder.ToString();
        }

        private static string SanitizeToken(string value)
        {
            if (string.IsNullOrEmpty(value)) return StatusNotBuilt;
            int length = Math.Min(value.Length, MaxStatusLength);
            var builder = new StringBuilder(length);
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
                builder.Append(allowed ? c : '_');
            }
            return builder.ToString();
        }

        private static void Bump(ref long counter)
        {
            lock (Sync) counter++;
        }

        private static void ReportFault(string stage, Exception exception)
        {
            long faults;
            lock (Sync)
            {
                counters.Faults++;
                faults = counters.Faults;
            }
            // A failing seam must not turn into a log flood: the first few and then
            // every power of two are written, with the exception type only.
            if (faults <= 4 || (faults & (faults - 1)) == 0)
            {
                Write(true, "[NativeProducer] attribution " + stage + " failed and was skipped (" +
                    exception.GetType().Name + "); the native operation is unaffected (fault " +
                    faults.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }

        private static void LogOperation(NativeProducerOperation operation)
        {
            string key = operation.Kind + "|" + operation.Outcome + "|" + operation.AuthorityStatus;
            int seen;
            long now = ClockMilliseconds();
            lock (Sync)
            {
                if (!TakeLogSlot(LogCounts, MaxLogKeys, key, now, ref logWindowStart,
                        ref logWindowLines, out seen))
                {
                    counters.LogSuppressed++;
                    return;
                }
            }
            Write(false, Describe(operation) +
                (seen > 1 ? " (similar operation #" +
                    seen.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty));
        }

        // One log key logs at its first occurrence and at each power of two, and a
        // table is held to MaxLogLinesPerSecond lines a second however many keys it
        // sees. The caller holds Sync. False means the line is suppressed.
        private static bool TakeLogSlot(Dictionary<string, int> counts, int maxKeys, string key,
            long now, ref long windowStart, ref int windowLines, out int seen)
        {
            if (!counts.TryGetValue(key, out seen))
            {
                if (counts.Count >= maxKeys) counts.Clear();
                seen = 0;
            }
            seen++;
            counts[key] = seen;
            bool due = seen == 1 || (seen & (seen - 1)) == 0;
            if (now - windowStart >= 1000)
            {
                windowStart = now;
                windowLines = 0;
            }
            if (!due || windowLines >= MaxLogLinesPerSecond) return false;
            windowLines++;
            return true;
        }

        /// <summary>One closed-vocabulary line describing an operation.</summary>
        internal static string Describe(NativeProducerOperation operation)
        {
            return "[NativeProducer] op=" + operation.OperationId.ToString(CultureInfo.InvariantCulture) +
                " kind=" + operation.Kind +
                " actor=" + operation.ActorSteamId.ToString(CultureInfo.InvariantCulture) +
                " epoch=" + operation.SessionEpoch.ToString("x", CultureInfo.InvariantCulture) +
                " def=" + operation.DefinitionTable + ":" + operation.DefinitionId +
                " site=" + operation.Site +
                " consumed=" + operation.Consumed.Length.ToString(CultureInfo.InvariantCulture) +
                " outputs=" + operation.GetOutputs().Length.ToString(CultureInfo.InvariantCulture) +
                (operation.OutputsOverflow > 0
                    ? "+" + operation.OutputsOverflow.ToString(CultureInfo.InvariantCulture)
                    : string.Empty) +
                " inv_outputs=" + operation.GetInventoryOutputs().Length.ToString(CultureInfo.InvariantCulture) +
                (operation.InventoryOutputsOverflow > 0
                    ? "+" + operation.InventoryOutputsOverflow.ToString(CultureInfo.InvariantCulture)
                    : string.Empty) +
                " effects=" + operation.ParameterEffects.Length.ToString(CultureInfo.InvariantCulture) +
                " outcome=" + operation.Outcome +
                " authority=" + operation.AuthorityStatus +
                DescribeSourceAndLink(operation);
        }

        // Only what the record names is written, so a record with neither keeps the
        // line it always had.
        private static string DescribeSourceAndLink(NativeProducerOperation operation)
        {
            var text = new StringBuilder();
            NativeProducerOperationSource source = operation.Source;
            if (source.IsPresent)
                text.Append(" src=").Append(source.TableName).Append(':').Append(source.Id)
                    .Append('#').Append(source.UniqueId.ToString(CultureInfo.InvariantCulture));
            NativeProducerStartLink link = operation.StartLink;
            if (link.IsPresent)
            {
                text.Append(" start=lease:").Append(link.LeaseRevision.ToString(CultureInfo.InvariantCulture));
                if (link.PayerSteamId != 0UL)
                    text.Append(" payer=").Append(link.PayerSteamId.ToString(CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

        private static void Write(bool warning, string message)
        {
            try
            {
                Action<bool, string> sink = LogSink;
                if (sink != null) sink(warning, message);
                else WriteLiveLog(warning, message);
            }
            catch (Exception)
            {
                // A logger that throws must not reach the native operation.
            }
        }
    }
}
