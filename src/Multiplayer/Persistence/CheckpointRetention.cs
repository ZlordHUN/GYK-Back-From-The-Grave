using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointRetentionFailure
    {
        None,
        InvalidRoot,
        InvalidPolicy,
        PublicationBusy,
        PublicationLockUnavailable,
        StorageFailure,
        InvalidHead,
        JournalInFlight,
        AmbiguousEvidence,
        EntryLimitReached,
        PlanStale,
        BudgetExceeded,
        FreeSpaceProbeRequired,
        AnchorMismatch,

        /// <summary>
        /// The process load admission was marked while this cleanup was running;
        /// the remaining evidence is left for a later run.
        /// </summary>
        Superseded
    }

    /// <summary>
    /// Caller-supplied cleanup intent. Retention keeps history by default; nothing
    /// in this store deletes a committed container unless an explicit caller asks
    /// for it with a policy. <see cref="KeepRecentRevisions"/> guarantees at least
    /// that many of the most recent revisions survive, so it can only widen the
    /// retained range; <see cref="MaximumDeletionsPerRun"/> bounds how many
    /// containers one call may delete. <see cref="MaximumDeletionBytesPerRun"/> is
    /// an oldest-first byte horizon: scheduling stops before a candidate whose
    /// full file length would exceed the remaining per-run bytes, so one plan
    /// never schedules more deletion bytes than the caller budgeted.
    /// <see cref="MaximumPlanMilliseconds"/> bounds planning and apply
    /// revalidation time; <see cref="MaximumApplyMilliseconds"/> bounds the whole
    /// apply including its deletion loop. When either is exceeded the operation
    /// fails closed with <see cref="CheckpointRetentionFailure.BudgetExceeded"/>.
    /// A whole-apply expiry may leave earlier deletions in place and reports the
    /// partial removed count; the same plan is retryable. Zero disables the check.
    /// <see cref="TargetFreeBytes"/> requests a free-space floor instead of a
    /// fixed deletion window: scheduling stops once the caller's available-byte
    /// snapshot plus the scheduled candidates reaches that floor. Zero disables
    /// it. A positive target requires the explicit free-space plan entry point.
    /// <see cref="MaximumRetainedAgeMilliseconds"/> is an opt-in age horizon: zero
    /// disables it, and a positive value makes a container eligible only when its
    /// last-write time is at least that old relative to the plan's captured UTC
    /// snapshot. An unknown timestamp retains the container.
    /// <see cref="AllowsReceiptHistoryPruning"/> is
    /// off by default: when set, a historical container whose only operation
    /// evidence is a fully terminal, self-bound closed interval may be deleted.
    /// Restored intervals, unresolved journals and superseded intent evidence are
    /// never pruned by that option.
    /// </summary>
    public sealed class CheckpointRetentionPolicy
    {
        public const int DefaultKeepRecentRevisions = 4;
        public const int MinimumKeepRecentRevisions = 1;
        public const int MaximumKeepRecentRevisions = 4096;
        public const int DefaultMaximumDeletionsPerRun = 64;
        public const int MinimumMaximumDeletionsPerRun = 1;
        public const int MaximumAllowedDeletionsPerRun = 4096;
        public const long DefaultMaximumDeletionBytesPerRun = 1024L * 1024 * 1024;
        public const long MaximumAllowedDeletionBytesPerRun = 1L << 40;
        public const long DefaultMaximumPlanMilliseconds = 30_000L;
        public const long MaximumAllowedPlanMilliseconds = 3_600_000L;
        public const long DefaultMaximumApplyMilliseconds = 60_000L;
        public const long MaximumAllowedApplyMilliseconds = 3_600_000L;
        public const long MaximumAllowedTargetFreeBytes = 1L << 50;
        public const long DefaultMaximumRetainedAgeMilliseconds = 0L;
        public const long MaximumAllowedRetainedAgeMilliseconds =
            100L * 365L * 24L * 60L * 60L * 1000L;

        private static readonly CheckpointRetentionPolicy DefaultPolicy =
            new CheckpointRetentionPolicy(DefaultKeepRecentRevisions,
                DefaultMaximumDeletionsPerRun, DefaultMaximumDeletionBytesPerRun,
                DefaultMaximumPlanMilliseconds, DefaultMaximumApplyMilliseconds,
                0L, false, DefaultMaximumRetainedAgeMilliseconds);

        private CheckpointRetentionPolicy(int keepRecentRevisions,
            int maximumDeletionsPerRun, long maximumDeletionBytesPerRun,
            long maximumPlanMilliseconds, long maximumApplyMilliseconds,
            long targetFreeBytes, bool allowReceiptHistoryPruning,
            long maximumRetainedAgeMilliseconds, bool exactPins = false,
            int verificationCandidateCap = 0, int verificationAttemptCap = 0,
            bool provesGrantPrefix = false)
        {
            ExactPins = exactPins;
            ProvesGrantPrefix = provesGrantPrefix;
            VerificationCandidateCap = verificationCandidateCap;
            VerificationAttemptCap = verificationAttemptCap;
            KeepRecentRevisions = keepRecentRevisions;
            MaximumDeletionsPerRun = maximumDeletionsPerRun;
            MaximumDeletionBytesPerRun = maximumDeletionBytesPerRun;
            MaximumPlanMilliseconds = maximumPlanMilliseconds;
            MaximumApplyMilliseconds = maximumApplyMilliseconds;
            TargetFreeBytes = targetFreeBytes;
            AllowsReceiptHistoryPruning = allowReceiptHistoryPruning;
            MaximumRetainedAgeMilliseconds = maximumRetainedAgeMilliseconds;
        }

        public static CheckpointRetentionPolicy Default => DefaultPolicy;

        public int KeepRecentRevisions { get; }
        public int MaximumDeletionsPerRun { get; }
        public long MaximumDeletionBytesPerRun { get; }
        public long MaximumPlanMilliseconds { get; }
        public long MaximumApplyMilliseconds { get; }
        public long TargetFreeBytes { get; }
        public bool AllowsReceiptHistoryPruning { get; }

        /// <summary>
        /// Automatic-cleanup mode (slice A22). Off for every policy built by the
        /// public factories. When set, the selection anchor and the managed store
        /// dependencies (local anchors, install receipts, replica-ACK commit
        /// directories, materialization intents) protect their exact revisions
        /// instead of lowering the retained floor, and the replica-ACK pin of a
        /// roster peer is that peer's last confirmed revision. The floor itself
        /// (head, parent, fork source, pending grants, history bridge, ancestry,
        /// recent window) is unchanged, and an unreadable pin still keeps its
        /// revision.
        /// </summary>
        internal bool ExactPins { get; }

        /// <summary>The same policy in automatic-cleanup (exact pin) mode.</summary>
        internal CheckpointRetentionPolicy WithExactPins()
            => new CheckpointRetentionPolicy(KeepRecentRevisions, MaximumDeletionsPerRun,
                MaximumDeletionBytesPerRun, MaximumPlanMilliseconds,
                MaximumApplyMilliseconds, TargetFreeBytes, AllowsReceiptHistoryPruning,
                MaximumRetainedAgeMilliseconds, true, VerificationCandidateCap,
                VerificationAttemptCap, ProvesGrantPrefix);

        /// <summary>
        /// The most containers one plan may fully verify as deletable, counted in
        /// (campaign, revision) order from the oldest. Zero (every public factory)
        /// verifies every eligible container below the floor, as the explicit
        /// primitive always has. The plan and its apply revalidation (which
        /// re-plans with the plan's own policy) read this one value, so a retry of
        /// a plan agrees with the plan. The re-proof of each scheduled container
        /// just before its delete does not read it.
        /// </summary>
        internal int VerificationCandidateCap { get; }

        /// <summary>
        /// The most containers one plan may put through the history proof and the
        /// full verification, whether they prove deletable or not. It is the
        /// failed-attempt allowance on top of <see cref="VerificationCandidateCap"/>:
        /// a stretch of unprovable old containers cannot use up the plan, but it
        /// cannot make a plan read without end either. Zero is unbounded and goes
        /// with a zero candidate cap.
        /// </summary>
        internal int VerificationAttemptCap { get; }

        /// <summary>
        /// This policy with a bounded verification (slice WP-12-S1). Once either
        /// cap is reached the plan stops verifying and keeps every container it has
        /// not verified; it counts them as unverified so the run reports Deferred.
        /// The attempt cap must be at least the candidate cap, and both must be
        /// positive.
        /// </summary>
        internal CheckpointRetentionPolicy WithVerificationCaps(int candidateCap,
            int attemptCap)
        {
            if (candidateCap <= 0 || attemptCap < candidateCap)
                throw new ArgumentOutOfRangeException(nameof(candidateCap));
            return new CheckpointRetentionPolicy(KeepRecentRevisions,
                MaximumDeletionsPerRun, MaximumDeletionBytesPerRun,
                MaximumPlanMilliseconds, MaximumApplyMilliseconds, TargetFreeBytes,
                AllowsReceiptHistoryPruning, MaximumRetainedAgeMilliseconds, ExactPins,
                candidateCap, attemptCap, ProvesGrantPrefix);
        }

        /// <summary>
        /// Automatic-cleanup grant proof (slice WP-12-S2). Off for every policy built by
        /// the public factories, so the explicit primitive keeps its zero-event rule.
        /// When set, a container below the floor whose grant event ledger is not empty is
        /// deletable only when that ledger is an exact, in-order prefix of the ledger of
        /// the same campaign's current stored head (same origin, event id, ordinal and
        /// 32-byte event digest at every position), so that every record it holds
        /// still exists in the newest checkpoint. Any unknown keeps the container: a head
        /// ledger that cannot be read or does not belong to the campaign, a longer
        /// candidate ledger, any mismatch. Every other condition (artifact custody,
        /// turn-in escrow, retired projections, receipts, floors and pins) is unchanged.
        /// </summary>
        internal bool ProvesGrantPrefix { get; }

        /// <summary>The same policy with the automatic-cleanup grant proof on.</summary>
        internal CheckpointRetentionPolicy WithGrantPrefixProof()
            => new CheckpointRetentionPolicy(KeepRecentRevisions, MaximumDeletionsPerRun,
                MaximumDeletionBytesPerRun, MaximumPlanMilliseconds,
                MaximumApplyMilliseconds, TargetFreeBytes, AllowsReceiptHistoryPruning,
                MaximumRetainedAgeMilliseconds, ExactPins, VerificationCandidateCap,
                VerificationAttemptCap, true);

        /// <summary>
        /// Opt-in age horizon in milliseconds. Zero disables it. A container is
        /// age-eligible only when its last-write time is at least this old
        /// relative to the plan's captured UTC snapshot; unknown or unreadable
        /// timestamps retain the container. The horizon can only narrow the
        /// deletion set and is never an automatic or periodic policy.
        /// </summary>
        public long MaximumRetainedAgeMilliseconds { get; }

        /// <summary>
        /// Returns this policy with a different planning/apply-revalidation time
        /// budget. Zero disables the check. The original policy is unchanged.
        /// </summary>
        public bool TryWithMaximumPlanMilliseconds(long maximumPlanMilliseconds,
            out CheckpointRetentionPolicy policy)
        {
            policy = null;
            if (maximumPlanMilliseconds < 0L ||
                maximumPlanMilliseconds > MaximumAllowedPlanMilliseconds)
                return false;
            policy = new CheckpointRetentionPolicy(KeepRecentRevisions,
                MaximumDeletionsPerRun, MaximumDeletionBytesPerRun,
                maximumPlanMilliseconds, MaximumApplyMilliseconds, TargetFreeBytes,
                AllowsReceiptHistoryPruning, MaximumRetainedAgeMilliseconds, ExactPins,
                VerificationCandidateCap, VerificationAttemptCap, ProvesGrantPrefix);
            return true;
        }

        /// <summary>
        /// Returns this policy with a different whole-apply time budget, including
        /// the deletion loop. Zero disables the check. The original policy is
        /// unchanged.
        /// </summary>
        public bool TryWithMaximumApplyMilliseconds(long maximumApplyMilliseconds,
            out CheckpointRetentionPolicy policy)
        {
            policy = null;
            if (maximumApplyMilliseconds < 0L ||
                maximumApplyMilliseconds > MaximumAllowedApplyMilliseconds)
                return false;
            policy = new CheckpointRetentionPolicy(KeepRecentRevisions,
                MaximumDeletionsPerRun, MaximumDeletionBytesPerRun,
                MaximumPlanMilliseconds, maximumApplyMilliseconds, TargetFreeBytes,
                AllowsReceiptHistoryPruning, MaximumRetainedAgeMilliseconds, ExactPins,
                VerificationCandidateCap, VerificationAttemptCap, ProvesGrantPrefix);
            return true;
        }

        /// <summary>
        /// Returns this policy with a requested free-space floor. Zero disables the
        /// floor. Planning must then use <c>TryPlanForFreeSpace</c> with the
        /// caller's exact available-byte snapshot.
        /// </summary>
        public bool TryWithTargetFreeBytes(long targetFreeBytes,
            out CheckpointRetentionPolicy policy)
        {
            policy = null;
            if (targetFreeBytes < 0L ||
                targetFreeBytes > MaximumAllowedTargetFreeBytes) return false;
            policy = new CheckpointRetentionPolicy(KeepRecentRevisions,
                MaximumDeletionsPerRun, MaximumDeletionBytesPerRun,
                MaximumPlanMilliseconds, MaximumApplyMilliseconds,
                targetFreeBytes, AllowsReceiptHistoryPruning,
                MaximumRetainedAgeMilliseconds, ExactPins,
                VerificationCandidateCap, VerificationAttemptCap, ProvesGrantPrefix);
            return true;
        }

        /// <summary>
        /// Returns this policy with an opt-in age horizon. Zero disables it. The
        /// horizon can only retain more: a container younger than it is never a
        /// deletion candidate, and an unreadable timestamp keeps the container.
        /// The original policy is unchanged.
        /// </summary>
        public bool TryWithMaximumRetainedAgeMilliseconds(long maximumRetainedAgeMilliseconds,
            out CheckpointRetentionPolicy policy)
        {
            policy = null;
            if (maximumRetainedAgeMilliseconds < 0L ||
                maximumRetainedAgeMilliseconds > MaximumAllowedRetainedAgeMilliseconds)
                return false;
            policy = new CheckpointRetentionPolicy(KeepRecentRevisions,
                MaximumDeletionsPerRun, MaximumDeletionBytesPerRun,
                MaximumPlanMilliseconds, MaximumApplyMilliseconds, TargetFreeBytes,
                AllowsReceiptHistoryPruning, maximumRetainedAgeMilliseconds, ExactPins,
                VerificationCandidateCap, VerificationAttemptCap, ProvesGrantPrefix);
            return true;
        }

        public static bool TryCreate(int keepRecentRevisions, int maximumDeletionsPerRun,
            out CheckpointRetentionPolicy policy, out CheckpointRetentionFailure failure)
            => TryCreate(keepRecentRevisions, maximumDeletionsPerRun, false,
                DefaultMaximumDeletionBytesPerRun, out policy, out failure);

        public static bool TryCreate(int keepRecentRevisions, int maximumDeletionsPerRun,
            bool allowReceiptHistoryPruning,
            out CheckpointRetentionPolicy policy, out CheckpointRetentionFailure failure)
            => TryCreate(keepRecentRevisions, maximumDeletionsPerRun,
                allowReceiptHistoryPruning, DefaultMaximumDeletionBytesPerRun,
                out policy, out failure);

        public static bool TryCreate(int keepRecentRevisions, int maximumDeletionsPerRun,
            bool allowReceiptHistoryPruning, long maximumDeletionBytesPerRun,
            out CheckpointRetentionPolicy policy, out CheckpointRetentionFailure failure)
        {
            policy = null;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (keepRecentRevisions < MinimumKeepRecentRevisions ||
                keepRecentRevisions > MaximumKeepRecentRevisions ||
                maximumDeletionsPerRun < MinimumMaximumDeletionsPerRun ||
                maximumDeletionsPerRun > MaximumAllowedDeletionsPerRun ||
                maximumDeletionBytesPerRun <= 0L ||
                maximumDeletionBytesPerRun > MaximumAllowedDeletionBytesPerRun)
                return false;
            policy = new CheckpointRetentionPolicy(keepRecentRevisions,
                maximumDeletionsPerRun, maximumDeletionBytesPerRun,
                DefaultMaximumPlanMilliseconds, DefaultMaximumApplyMilliseconds,
                0L, allowReceiptHistoryPruning, DefaultMaximumRetainedAgeMilliseconds);
            failure = CheckpointRetentionFailure.None;
            return true;
        }
    }

    /// <summary>
    /// The kind of durable artifact beside a managed selected store that names a
    /// campaign revision retention must keep reconstructible.
    /// </summary>
    public enum CheckpointRetentionDependencyKind
    {
        LocalAnchor,
        InstallReceipt,
        ReplicaAck,
        NativeMaterializationIntent
    }

    /// <summary>
    /// One exact revision pinned by a managed store-local artifact. A dependency
    /// is evidence for a future operator route; it never authorizes or performs a
    /// deletion by itself.
    /// </summary>
    public sealed class CheckpointRetentionDependency
    {
        internal CheckpointRetentionDependency(CheckpointRetentionDependencyKind kind,
            CampaignRevisionReference reference)
        {
            if (reference == null) throw new ArgumentNullException(nameof(reference));
            Kind = kind;
            CampaignId = reference.CampaignId;
            CampaignIdText = reference.CampaignIdText;
            Revision = reference.Revision;
            ManifestHashText = reference.ManifestHashText;
        }

        public CheckpointRetentionDependencyKind Kind { get; }
        public Guid CampaignId { get; }
        public string CampaignIdText { get; }
        public ulong Revision { get; }
        public string ManifestHashText { get; }
    }

    /// <summary>
    /// Why a campaign revision is retained. A floor can have several causes at
    /// the same revision; the plan lists every cause that equals the final floor.
    /// </summary>
    public enum CheckpointRetentionFloorSource
    {
        Head,
        ImmediateParent,
        ForkSource,
        PendingGrant,
        HistoryBridge,
        LegacyPrefix,
        AncestryProof,
        RecentWindow,
        SelectionAnchor,
        LocalAnchor,
        InstallReceipt,
        ReplicaAck,
        NativeMaterializationIntent
    }

    /// <summary>
    /// One reason a campaign's retained floor sits at a revision. This is a
    /// read-only explanation for an operator route; it carries no deletion
    /// authority.
    /// </summary>
    public sealed class CheckpointRetentionFloorCause
    {
        internal CheckpointRetentionFloorCause(CheckpointRetentionFloorSource source,
            ulong revision, string detail)
        {
            Source = source;
            Revision = revision;
            Detail = detail ?? string.Empty;
        }

        public CheckpointRetentionFloorSource Source { get; }
        public ulong Revision { get; }
        public string Detail { get; }
    }

    /// <summary>Per-campaign retention accounting. It carries no deletion authority.</summary>
    public sealed class CheckpointRetentionCampaign
    {
        private readonly CheckpointRetentionFloorCause[] floorCauses;

        internal CheckpointRetentionCampaign(Guid campaignId, CampaignRevisionReference head,
            ulong retainedFloor, int retainedContainers, int deletableContainers,
            int scheduledDeletions, int unprovenContainers,
            CheckpointRetentionFloorCause[] floorCauses = null,
            GrantEventLedger headGrantLedger = null)
        {
            HeadGrantLedger = headGrantLedger;
            CampaignId = campaignId;
            CampaignIdText = campaignId.ToString("N");
            Head = head;
            RetainedFloor = retainedFloor;
            RetainedContainerCount = retainedContainers;
            DeletableContainerCount = deletableContainers;
            ScheduledDeletionCount = scheduledDeletions;
            UnprovenContainerCount = unprovenContainers;
            this.floorCauses = floorCauses ?? new CheckpointRetentionFloorCause[0];
        }

        public Guid CampaignId { get; }
        public string CampaignIdText { get; }
        public CampaignRevisionReference Head { get; }

        /// <summary>
        /// The lowest campaign revision that cannot be deleted because it anchors
        /// the current head, its parent, a fork source, a pending grant append, a
        /// required history bridge or the recent window. A character record's
        /// personal revision is not a campaign revision and is never compared
        /// with this floor.
        /// </summary>
        public ulong RetainedFloor { get; }

        /// <summary>
        /// Every dependency source whose revision equals <see cref="RetainedFloor"/>.
        /// The list is deterministic and empty only for a hand-built campaign.
        /// </summary>
        public int FloorCauseCount => floorCauses.Length;
        public CheckpointRetentionFloorCause GetFloorCause(int index) =>
            floorCauses[index];

        public int RetainedContainerCount { get; }
        public int DeletableContainerCount { get; }
        public int ScheduledDeletionCount { get; }
        public int UnprovenContainerCount { get; }

        /// <summary>
        /// The grant event ledger the plan decoded once from the campaign's current stored
        /// head, inside the head snapshot it already held under the store lease. Null
        /// when the policy does not prove grant prefixes (every public factory) or when the
        /// head's ledger could not be read, decoded or tied to this campaign. It is the only
        /// evidence that lets a container with grant records be deleted, and the per-candidate
        /// re-proof just before a delete reads this value, which is sound because the apply's
        /// re-plan has just proved the same head reference (the manifest hash commits to the
        /// ledger component) under the same lease. It carries no deletion authority.
        /// </summary>
        internal GrantEventLedger HeadGrantLedger { get; }
    }

    /// <summary>
    /// A read-only description of one explicit cleanup decision. It names exactly
    /// which containers were proven deletable by the current evidence, in
    /// deterministic order, and why every other inspected container is retained.
    /// A plan is not authority: <see cref="CheckpointRetention.TryApply"/> revalidates
    /// the bounded dependency inventory, campaign heads, and candidate bytes.
    /// </summary>
    public sealed class CheckpointRetentionPlan
    {
        internal const int MaximumInspectedCommittedEntries = 4096;
        internal const int MaximumInspectableHeads = 256;
        internal const int MaximumDerivativeEntriesPerCampaign = 4096;
        internal const int MaximumPendingGrantHeadDirectories = 4096;
        internal const int MaximumPendingGrantRecords = 4096;
        internal const int MaximumVerifiedCandidateBytesPerPlan = 256 * 1024 * 1024;
        internal const int MaximumForkOriginWalkRecords = 4096;
        internal const long MaximumForkOriginWalkBytes = 256L * 1024 * 1024;
        internal const long MaximumVerifiedHeadBytesPerPlan = 256L * 1024 * 1024;
        internal const int MaximumManagedDependencyEntries = 4096;

        internal sealed class Candidate
        {
            internal Candidate(CampaignRevisionReference reference, string path, long byteLength)
            {
                Reference = reference;
                Path = path;
                ByteLength = byteLength;
            }

            internal CampaignRevisionReference Reference { get; }
            internal string Path { get; }
            internal long ByteLength { get; }
        }

        /// <summary>
        /// A pending grant-append directory (retirable records or an exact drop retirement proof
        /// file) under a revision below its campaign's head: the evidence an interrupted
        /// post-publish retirement leaves behind. Plan evidence only; the apply step retires it
        /// under the leases when its exact successor is proven (slice P2A-S5).
        /// </summary>
        internal sealed class LeftoverPendingGrant
        {
            internal LeftoverPendingGrant(CampaignRevisionReference parent)
            {
                Parent = parent;
            }

            internal CampaignRevisionReference Parent { get; }
        }

        private readonly CheckpointRetentionCampaign[] campaigns;
        private readonly Candidate[] scheduled;
        private readonly Candidate[] deletableCandidates;
        private readonly string[] committedEntryNames;
        private readonly string[] safetyEvidence;
        private readonly CheckpointRetentionDependency[] managedDependencies;

        internal CheckpointRetentionPlan(string rootPath, ICheckpointPublicationFiles files,
            CheckpointRetentionPolicy policy, CheckpointRetentionCampaign[] campaigns,
            Candidate[] scheduled, Candidate[] deletableCandidates, string[] committedEntryNames,
            string[] safetyEvidence, long candidateVerificationByteBudget,
            long availableBytesAtPlan, long targetFreeBytes,
            int inspectedContainers, int retainedContainers,
            int deletableContainers, int unprovenContainers,
            int unreferencedCampaignContainers, int deferredDeletions,
            CampaignRevisionReference floorAnchor = null,
            bool includeManagedStoreDependencies = false,
            CheckpointRetentionDependency[] managedDependencies = null,
            DateTime nowUtcAtPlan = default(DateTime),
            ActiveCampaignSelectionRecord selectionIdentity = null,
            string[] orphanAckDirectories = null, int unverifiedContainers = 0,
            LeftoverPendingGrant[] leftoverPendingGrants = null)
        {
            LeftoverPendingGrants = leftoverPendingGrants ?? new LeftoverPendingGrant[0];
            OrphanAckDirectories = orphanAckDirectories ?? new string[0];
            UnverifiedContainerCount = unverifiedContainers;
            RootPath = rootPath;
            Files = files;
            Policy = policy;
            this.campaigns = campaigns ?? new CheckpointRetentionCampaign[0];
            this.scheduled = scheduled ?? new Candidate[0];
            this.deletableCandidates = deletableCandidates ?? new Candidate[0];
            this.committedEntryNames = committedEntryNames ?? new string[0];
            this.safetyEvidence = safetyEvidence ?? new string[0];
            this.managedDependencies = managedDependencies ??
                new CheckpointRetentionDependency[0];
            CandidateVerificationByteBudget = candidateVerificationByteBudget;
            AvailableBytesAtPlan = availableBytesAtPlan;
            TargetFreeBytes = targetFreeBytes;
            InspectedContainerCount = inspectedContainers;
            RetainedContainerCount = retainedContainers;
            DeletableContainerCount = deletableContainers;
            UnprovenContainerCount = unprovenContainers;
            UnreferencedCampaignContainerCount = unreferencedCampaignContainers;
            DeferredDeletionCount = deferredDeletions;
            FloorAnchor = floorAnchor;
            IncludeManagedStoreDependencies = includeManagedStoreDependencies;
            SelectionIdentity = selectionIdentity;
            NowUtcAtPlan = nowUtcAtPlan;
            long bytes = 0;
            for (int i = 0; i < this.scheduled.Length; i++) bytes += this.scheduled[i].ByteLength;
            ScheduledByteLength = bytes;
        }

        /// <summary>
        /// Replica-ACK commit directories whose committed container is gone (an
        /// interrupted earlier cleanup). They name no live revision; a selected
        /// store apply removes their records. Only filled in exact-pin mode.
        /// </summary>
        internal string[] OrphanAckDirectories { get; }

        /// <summary>
        /// Pending grant-append directories under a revision below the head that still hold a
        /// retirable record or an exact proof file, oldest revision first (campaign id, then
        /// revision). Every one of them also floors its parent; the apply may retire them.
        /// </summary>
        internal LeftoverPendingGrant[] LeftoverPendingGrants { get; }

        internal string RootPath { get; }
        internal ICheckpointPublicationFiles Files { get; }
        internal CheckpointRetentionPolicy Policy { get; }
        internal Candidate[] ScheduledDeletions => scheduled;
        internal Candidate[] DeletableCandidates => deletableCandidates;
        internal string[] CommittedEntryNames => committedEntryNames;
        internal string[] SafetyEvidence => safetyEvidence;
        internal long CandidateVerificationByteBudget { get; }

        /// <summary>
        /// The externally supplied selection anchor that lowered the campaign's
        /// retained floor, or null for an ordinary standalone plan. A pin can
        /// only widen retention; apply revalidation reuses this exact pin.
        /// </summary>
        internal CampaignRevisionReference FloorAnchor { get; }

        /// <summary>
        /// True when this plan also pins the selected store's local genesis/fork
        /// anchors and passive-install receipts. Apply revalidation re-reads those
        /// dependencies under the same store lease instead of reusing a stale list.
        /// </summary>
        internal bool IncludeManagedStoreDependencies { get; }

        /// <summary>
        /// Exact catalog selection whose StoreId, generation and anchor were
        /// current while this managed-store plan was built.
        /// </summary>
        internal ActiveCampaignSelectionRecord SelectionIdentity { get; }

        /// <summary>
        /// The UTC snapshot used for the age horizon, or default when the horizon
        /// is disabled. Apply revalidation reuses this exact instant, matching the
        /// supplied free-space snapshot behaviour.
        /// </summary>
        internal DateTime NowUtcAtPlan { get; }

        /// <summary>
        /// Number of managed store-local artifacts that pinned a revision in this
        /// plan. Empty for an ordinary standalone plan. These entries are evidence
        /// for an operator route; they are not deletion authority.
        /// </summary>
        public int ManagedDependencyCount => managedDependencies.Length;
        public CheckpointRetentionDependency GetManagedDependency(int index) =>
            managedDependencies[index];

        /// <summary>
        /// The caller's free-space snapshot this plan was computed from, or -1 when
        /// the free-space target was disabled. Apply revalidation reuses this exact
        /// value instead of probing storage again.
        /// </summary>
        public long AvailableBytesAtPlan { get; }
        public long TargetFreeBytes { get; }

        public int CampaignCount => campaigns.Length;
        public CheckpointRetentionCampaign GetCampaign(int index) => campaigns[index];

        public int InspectedContainerCount { get; }
        public int RetainedContainerCount { get; }
        public int DeletableContainerCount { get; }
        public int UnprovenContainerCount { get; }

        /// <summary>
        /// Containers whose campaign has no stored head. They are never deletion
        /// candidates: a campaign without a head is preserved evidence.
        /// </summary>
        public int UnreferencedCampaignContainerCount { get; }

        public int ScheduledDeletionCount => scheduled.Length;
        public int DeferredDeletionCount { get; }

        /// <summary>
        /// Containers below the floor that this plan did not verify because its
        /// bounded verification (<see cref="CheckpointRetentionPolicy.VerificationCandidateCap"/>
        /// and the attempt cap) was used up. They are kept, they are not unproven,
        /// and they are counted in <see cref="RetainedContainerCount"/>. Always zero
        /// for a policy without a cap.
        /// A later run starts again at the oldest eligible container; nothing
        /// remembers which ones an earlier run tried. It reaches these containers
        /// once the older provable ones are deleted. Containers that stay
        /// unprovable are tried again by every run and use up its attempts, so with
        /// U of them at the oldest end a run verifies at most min(candidate cap,
        /// attempt cap - U) newer containers, and with U at or above the attempt
        /// cap no run ever verifies a newer one until those containers become
        /// provable. Such a store reports these counts (and
        /// <see cref="UnprovenContainerCount"/>) on every run.
        /// </summary>
        public int UnverifiedContainerCount { get; }
        public long ScheduledByteLength { get; }

        public bool IsEmpty => ScheduledDeletionCount == 0 &&
            UnprovenContainerCount == 0 && UnreferencedCampaignContainerCount == 0;
    }

    /// <summary>
    /// Retention over one publication store root. The public
    /// <c>TryPlan</c>/<c>TryApply</c> primitive has no production caller: it keeps
    /// history unless an operator asks for a plan and applies it, and it fails
    /// closed for managed campaign-store roots. The internal
    /// <c>TryPlanSelectedStore</c> entry point plans one selected store under
    /// catalog-before-store lease ordering with the selection-anchor floor pin plus
    /// that store's local anchors, passive-install receipts and replica-ACK commit
    /// directories, and <c>TryApplySelectedStore</c> applies such a plan. The
    /// automatic cleanup (<see cref="CheckpointAutoRetention"/>, after a publication
    /// and at startup) is the production caller of that pair, with the exact-pin,
    /// bounded-verification and grant-prefix policy of
    /// <see cref="CheckpointAutoRetentionSettings"/>; installed-game and live proof of
    /// it is still outstanding.
    ///
    /// A container is deletable only when all of the following are proven under
    /// the root-wide publication lease:
    /// - its campaign still has a valid stored head and no journal is in flight
    ///   anywhere in the store;
    /// - its exact name parses to its own campaign, revision and manifest digest,
    ///   the file reverifies as a complete checkpoint, and no other file claims
    ///   the same revision;
    /// - its revision is below the campaign's live floor, which protects the
    ///   current head, its immediate parent, durable fork sources, pending grant
    ///   bases, required history bridge anchors and the caller's requested recent
    ///   revision window (a larger window retains more, never less), plus any
    ///   externally supplied selection anchor and the selected store's local
    ///   anchors, passive-install receipts and replica-ACK commit directories
    ///   for the selected-store plan entry point. Every pin can only lower the
    ///   floor and therefore widen retention. Personal
    ///   character revisions are actor-scoped and are not campaign revisions;
    ///   v1 and unresolved legacy ancestry are retained conservatively, while a
    ///   v2 segment starting at revision one must prove membership before an
    ///   older container can be removed;
    /// - its obligations component decodes and carries no artifact, turn-in escrow
    ///   or retired projection, and no grant event unless the policy proves grant
    ///   prefixes (<c>CheckpointRetentionPolicy.ProvesGrantPrefix</c>, set only by
    ///   the automatic cleanup): then a non-empty grant ledger must be an exact,
    ///   in-order prefix (origin, event id, ordinal and 32-byte digest at every
    ///   position) of the ledger decoded from the same campaign's current head, read
    ///   once from the head snapshot the plan already opened; an unknown head ledger,
    ///   a longer or different candidate ledger keeps the container;
    /// - its mutation-receipt component decodes for the same campaign and revision
    ///   with no unresolved journal entry and no superseded intent. A closed
    ///   interval with operations stays in custody by default; a
    ///   <see cref="CheckpointRetentionPolicy.AllowsReceiptHistoryPruning"/> policy
    ///   may delete one only when every journal entry has a matching terminal
    ///   receipt in the same component. A restored interval that superseded work
    ///   always stays. An interval with no operation evidence is always deletable.
    ///
    /// Character record bytes and their personal revisions are carried inside
    /// every later container. The personal counter does not identify a campaign
    /// container; campaign history and the retained manifest provide ancestry
    /// evidence. The head container that carries the live interval is never
    /// deleted. Scheduling is oldest-first and stops before the first candidate
    /// whose full file length would exceed
    /// <see cref="CheckpointRetentionPolicy.MaximumDeletionBytesPerRun"/>; later
    /// candidates stay deferred for a separate explicit run. With a positive
    /// <see cref="CheckpointRetentionPolicy.TargetFreeBytes"/> floor, scheduling
    /// also stops once the caller-supplied available-byte snapshot plus the
    /// scheduled candidates reaches that floor. The opt-in age horizon can only
    /// further narrow eligibility by last-write time. Entry and
    /// verification-byte ceilings limit specific scans, but do not constitute an
    /// overall time, allocation, or end-to-end I/O budget; none of these settings
    /// makes cleanup automatic or periodic.
    /// </summary>
    public static partial class CheckpointRetention
    {
        public static bool TryPlan(string root, CheckpointRetentionPolicy policy,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
            => TryPlan(root, policy,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out plan, out failure);

        internal static bool TryPlan(string root, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, out CheckpointRetentionPlan plan,
            out CheckpointRetentionFailure failure)
            => TryPlan(root, policy, files,
                CheckpointRetentionPlan.MaximumVerifiedCandidateBytesPerPlan,
                out plan, out failure);

        internal static bool TryPlan(string root, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, long candidateVerificationByteBudget,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryPlan(root, policy, files, candidateVerificationByteBudget,
                () => clock.ElapsedMilliseconds, out plan, out failure);
        }

        internal static bool TryPlan(string root, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, long candidateVerificationByteBudget,
            Func<long> elapsedMilliseconds,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
            => TryPlan(root, policy, files, candidateVerificationByteBudget,
                elapsedMilliseconds, default(DateTime), null, out plan, out failure);

        internal static bool TryPlan(string root, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, long candidateVerificationByteBudget,
            Func<long> elapsedMilliseconds, DateTime nowUtc,
            Func<string, DateTime?> lastWriteUtc,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            if (policy != null && policy.TargetFreeBytes > 0L)
            {
                plan = null;
                failure = CheckpointRetentionFailure.FreeSpaceProbeRequired;
                return false;
            }
            return TryPlanCore(root, policy, files, candidateVerificationByteBudget,
                -1L, elapsedMilliseconds, nowUtc, lastWriteUtc, out plan, out failure);
        }

        public static bool TryPlanForFreeSpace(string root,
            CheckpointRetentionPolicy policy, long availableBytes,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
            => TryPlanForFreeSpace(root, policy, availableBytes,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out plan, out failure);

        internal static bool TryPlanForFreeSpace(string root,
            CheckpointRetentionPolicy policy, long availableBytes,
            ICheckpointPublicationFiles files,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryPlanForFreeSpace(root, policy, availableBytes, files,
                () => clock.ElapsedMilliseconds, out plan, out failure);
        }

        internal static bool TryPlanForFreeSpace(string root,
            CheckpointRetentionPolicy policy, long availableBytes,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
            => TryPlanForFreeSpace(root, policy, availableBytes, files,
                elapsedMilliseconds, default(DateTime), null, out plan, out failure);

        internal static bool TryPlanForFreeSpace(string root,
            CheckpointRetentionPolicy policy, long availableBytes,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            DateTime nowUtc, Func<string, DateTime?> lastWriteUtc,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || policy.TargetFreeBytes <= 0L ||
                availableBytes < 0L) return false;
            return TryPlanCore(root, policy, files,
                CheckpointRetentionPlan.MaximumVerifiedCandidateBytesPerPlan,
                availableBytes, elapsedMilliseconds, nowUtc, lastWriteUtc,
                out plan, out failure);
        }

        /// <summary>
        /// Plans an opt-in free-space cleanup from one measured snapshot of the
        /// target root's containing volume. The volume is selected by longest
        /// matching mount point and read once through
        /// <see cref="DriveInfo.AvailableFreeSpace"/>; an unreadable or missing
        /// volume fails closed with <see cref="CheckpointRetentionFailure.StorageFailure"/>.
        /// The measured value is recorded on the plan for apply revalidation, so
        /// this is a one-shot snapshot, not a live disk monitor.
        /// </summary>
        public static bool TryPlanWithProbedFreeSpace(string root,
            CheckpointRetentionPolicy policy,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryPlanWithProbedFreeSpace(root, policy, ProbeAvailableBytes,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                () => clock.ElapsedMilliseconds, default(DateTime), null,
                out plan, out failure);
        }

        internal static bool TryPlanWithProbedFreeSpace(string root,
            CheckpointRetentionPolicy policy, Func<string, long?> availableBytes,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            DateTime nowUtc, Func<string, DateTime?> lastWriteUtc,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || policy.TargetFreeBytes <= 0L ||
                availableBytes == null || files == null) return false;
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveRoot(root, out string rootPath,
                    out CheckpointPublicationFailure rootFailure))
            {
                failure = MapRootFailure(rootFailure);
                return false;
            }
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            long? available;
            try { available = availableBytes(rootPath); }
            catch (Exception) { available = null; }
            if (!available.HasValue || available.Value < 0L)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            return TryPlanForFreeSpace(rootPath, policy, available.Value, files,
                elapsedMilliseconds, nowUtc, lastWriteUtc, out plan, out failure);
        }

        /// <summary>
        /// Reads the available bytes of the longest matching mounted volume for
        /// one resolved root. Returns null when no mount matches or the volume
        /// cannot be read; callers must fail closed rather than substitute a
        /// default floor.
        /// </summary>
        internal static long? ProbeAvailableBytes(string rootPath)
        {
            try
            {
                if (string.IsNullOrEmpty(rootPath)) return null;
                string fullPath = Path.GetFullPath(rootPath);
                DriveInfo[] drives = DriveInfo.GetDrives();
                DriveInfo best = null;
                int bestLength = -1;
                for (int i = 0; i < drives.Length; i++)
                {
                    DriveInfo drive = drives[i];
                    if (drive == null) continue;
                    string mount = NormalizeMount(drive.Name);
                    if (string.IsNullOrEmpty(mount) ||
                        !IsPathAtOrUnder(fullPath, mount) ||
                        mount.Length <= bestLength) continue;
                    best = drive;
                    bestLength = mount.Length;
                }
                return best == null ? (long?)null : best.AvailableFreeSpace;
            }
            catch (Exception) { return null; }
        }

        private static string NormalizeMount(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                string full = Path.GetFullPath(name);
                while (full.Length > 1 &&
                    (full[full.Length - 1] == Path.DirectorySeparatorChar ||
                     full[full.Length - 1] == Path.AltDirectorySeparatorChar))
                    full = full.Substring(0, full.Length - 1);
                if (full.Length == 2 && full[1] == ':')
                    full += Path.DirectorySeparatorChar;
                return full;
            }
            catch (Exception) { return null; }
        }

        private static bool IsPathAtOrUnder(string path, string mount)
        {
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(path, mount, comparison)) return true;
            string prefix = mount;
            if (prefix.Length > 0 &&
                prefix[prefix.Length - 1] != Path.DirectorySeparatorChar &&
                prefix[prefix.Length - 1] != Path.AltDirectorySeparatorChar)
                prefix += Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, comparison);
        }

        /// <summary>
        /// Plans cleanup for one store inside a managed campaign catalog while
        /// holding the catalog lease before the selected store's lease. This is
        /// the only retention entry point that accepts a managed store path; it is
        /// internal so ordinary callers cannot reach managed cleanup. The caller
        /// supplies the exact catalog selection observed by its preview, which is
        /// rechecked under the catalog lease. The plan also pins
        /// the store's local genesis/fork anchors, passive-install receipts and
        /// replica-ACK commit directories under the same lease. Every pin can
        /// only lower the floor and widen retention. The returned plan is still
        /// not authority —
        /// <see cref="TryApply"/> continues to refuse managed catalog-store roots.
        /// </summary>
        internal static bool TryPlanSelectedStore(string catalogRoot, Guid storeId,
            string storeRoot, CheckpointRetentionPolicy policy,
            ActiveCampaignSelectionRecord selectionIdentity,
            ICheckpointPublicationFiles files,
            Func<long> elapsedMilliseconds,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || files == null || selectionIdentity == null ||
                storeId == Guid.Empty || selectionIdentity.StoreId != storeId ||
                selectionIdentity.AnchorReference == null ||
                selectionIdentity.AnchorReference.CampaignId != selectionIdentity.CampaignId)
                return false;
            if (policy.TargetFreeBytes > 0L)
            {
                failure = CheckpointRetentionFailure.FreeSpaceProbeRequired;
                return false;
            }
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string catalogPath) ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out string managedRoot, out Guid parsedStoreId) ||
                parsedStoreId != storeId ||
                !string.Equals(Path.GetFullPath(managedRoot), catalogPath,
                    StringComparison.Ordinal) ||
                !string.Equals(Path.GetFullPath(storeRoot),
                    CheckpointReplicaInstallStore.StoreRootPath(catalogPath, storeId),
                    StringComparison.Ordinal))
            {
                failure = CheckpointRetentionFailure.InvalidRoot;
                return false;
            }
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquireExisting(catalogPath,
                    out CheckpointPublicationLease catalogLease,
                    out CheckpointPublicationFailure catalogFailure))
            {
                failure = MapRootFailure(catalogFailure);
                return false;
            }
            using (catalogLease)
            {
                if (!TryCheckPlanTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!ActiveCampaignSelectionStore.TryReadSelectionReadOnlyUnderLease(
                        catalogPath, selectionIdentity.CampaignId, files,
                        out ActiveCampaignSelectionRecord currentSelection) ||
                    !selectionIdentity.ExactlyEquals(currentSelection))
                {
                    failure = CheckpointRetentionFailure.PlanStale;
                    return false;
                }
                if (!TryCheckPlanTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquireExisting(storeRoot,
                        out CheckpointPublicationLease storeLease,
                        out CheckpointPublicationFailure storeFailure))
                {
                    failure = MapRootFailure(storeFailure);
                    return false;
                }
                using (storeLease)
                {
                    try
                    {
                        return TryPlanUnderLease(storeRoot, policy, files,
                            CheckpointRetentionPlan.MaximumVerifiedCandidateBytesPerPlan,
                            -1L, elapsedMilliseconds, null,
                            selectionIdentity.AnchorReference, true,
                            default(DateTime), null, selectionIdentity,
                            out plan, out failure);
                    }
                    catch (Exception)
                    {
                        plan = null;
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                }
            }
        }

        /// <summary>
        /// Revalidates a selected-store plan without deleting anything. It
        /// re-acquires the catalog lease before the store lease, re-plans with the
        /// plan's exact selection anchor, age snapshot and free-space snapshot, and
        /// compares the resulting evidence. Managed apply is still refused; this is
        /// a read-only freshness check for an operator route.
        /// </summary>
        internal static bool TryRevalidateSelectedStore(CheckpointRetentionPlan plan,
            out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryRevalidateSelectedStore(plan, () => clock.ElapsedMilliseconds,
                out failure);
        }

        internal static bool TryRevalidateSelectedStore(CheckpointRetentionPlan plan,
            Func<long> elapsedMilliseconds,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (plan == null || !plan.IncludeManagedStoreDependencies) return false;
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    plan.RootPath, out string catalogRoot, out Guid storeId))
            {
                failure = CheckpointRetentionFailure.InvalidRoot;
                return false;
            }
            if (plan.SelectionIdentity == null ||
                plan.SelectionIdentity.StoreId != storeId)
            {
                failure = CheckpointRetentionFailure.PlanStale;
                return false;
            }
            if (!TryCheckPlanTime(plan.Policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquireExisting(catalogRoot,
                    out CheckpointPublicationLease catalogLease,
                    out CheckpointPublicationFailure catalogFailure))
            {
                failure = MapRootFailure(catalogFailure);
                return false;
            }
            using (catalogLease)
            {
                if (!TryCheckPlanTime(plan.Policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!ActiveCampaignSelectionStore.TryReadSelectionReadOnlyUnderLease(
                        catalogRoot, plan.SelectionIdentity.CampaignId, plan.Files,
                        out ActiveCampaignSelectionRecord currentSelection) ||
                    !plan.SelectionIdentity.ExactlyEquals(currentSelection))
                {
                    failure = CheckpointRetentionFailure.PlanStale;
                    return false;
                }
                if (!TryCheckPlanTime(plan.Policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquireExisting(plan.RootPath,
                        out CheckpointPublicationLease storeLease,
                        out CheckpointPublicationFailure storeFailure))
                {
                    failure = MapRootFailure(storeFailure);
                    return false;
                }
                using (storeLease)
                {
                    try
                    {
                        if (!CheckpointPublicationStore.TryValidateManagedDirectories(
                                plan.RootPath))
                        {
                            failure = CheckpointRetentionFailure.InvalidRoot;
                            return false;
                        }
                        return TryRevalidatePlanEvidence(plan, plan.RootPath, plan.Files,
                            elapsedMilliseconds, out failure);
                    }
                    catch (Exception)
                    {
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                }
            }
        }

        /// <summary>
        /// Applies one selected-store plan under the catalog lease and then the
        /// store lease (slice A22, automatic cleanup). It is the only apply that
        /// accepts a managed catalog store, and only for a plan made by
        /// <see cref="TryPlanSelectedStore"/>: that plan already carries the
        /// selection identity and every managed dependency, so this call rechecks
        /// the selection under the catalog lease, rechecks the whole plan under the
        /// store lease (<see cref="TryRevalidatePlanEvidence"/>), reverifies each
        /// container before deleting it, and removes the replica-ACK records of a
        /// deleted revision only after its container is gone. Every step is
        /// idempotent, so a crash leaves the old state or a finished deletion and
        /// a new plan redoes the rest. The ordinary <see cref="TryApply"/> still
        /// refuses managed roots.
        /// </summary>
        internal static bool TryApplySelectedStore(CheckpointRetentionPlan plan,
            Func<long> elapsedMilliseconds, out int removed, out int recordsRemoved,
            out int deferredAckDirectories,
            out CheckpointRetentionFailure failure,
            Func<bool> stillAdmitted = null)
            => TryApplySelectedStore(plan, elapsedMilliseconds, out removed, out recordsRemoved,
                out deferredAckDirectories, out _, out _, out failure, stillAdmitted);

        /// <summary>
        /// The same apply, reporting the leftover pickup evidence it retired and kept (slice
        /// P2A-S5). Before any container deletion, once the plan is revalidated under both leases,
        /// the apply retires up to <see cref="MaximumLeftoverRetirementsPerApply"/> pending
        /// grant-append directories under a revision below the head whose exact successor holds
        /// all of their evidence (see <see cref="TryRetireLeftoverPendingGrants"/>). A store that
        /// retired anything stops there: its container deletions wait for the next run, so the
        /// plan evidence the revalidation just proved is never used after it changed.
        /// </summary>
        internal static bool TryApplySelectedStore(CheckpointRetentionPlan plan,
            Func<long> elapsedMilliseconds, out int removed, out int recordsRemoved,
            out int deferredAckDirectories, out int leftoverRetired, out int leftoverKept,
            out CheckpointRetentionFailure failure,
            Func<bool> stillAdmitted = null)
        {
            removed = 0;
            recordsRemoved = 0;
            deferredAckDirectories = 0;
            leftoverRetired = 0;
            leftoverKept = 0;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (plan == null || !plan.IncludeManagedStoreDependencies ||
                plan.SelectionIdentity == null || plan.Files == null) return false;
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    plan.RootPath, out string catalogRoot, out Guid storeId) ||
                plan.SelectionIdentity.StoreId != storeId)
            {
                failure = CheckpointRetentionFailure.InvalidRoot;
                return false;
            }
            if (plan.ScheduledDeletionCount == 0 && plan.OrphanAckDirectories.Length == 0 &&
                plan.LeftoverPendingGrants.Length == 0)
            {
                // Nothing to do: no lease, no read, no byte changes.
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            if (!StillAdmitted(stillAdmitted))
            {
                failure = CheckpointRetentionFailure.Superseded;
                return false;
            }
            ICheckpointPublicationFiles files = plan.Files;
            if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquireExisting(catalogRoot,
                    out CheckpointPublicationLease catalogLease,
                    out CheckpointPublicationFailure catalogFailure))
            {
                failure = MapRootFailure(catalogFailure);
                return false;
            }
            using (catalogLease)
            {
                if (!ActiveCampaignSelectionStore.TryReadSelectionReadOnlyUnderLease(
                        catalogRoot, plan.SelectionIdentity.CampaignId, files,
                        out ActiveCampaignSelectionRecord currentSelection) ||
                    !plan.SelectionIdentity.ExactlyEquals(currentSelection))
                {
                    failure = CheckpointRetentionFailure.PlanStale;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquireExisting(plan.RootPath,
                        out CheckpointPublicationLease storeLease,
                        out CheckpointPublicationFailure storeFailure))
                {
                    failure = MapRootFailure(storeFailure);
                    return false;
                }
                using (storeLease)
                {
                    try
                    {
                        if (!CheckpointPublicationStore.TryValidateManagedDirectories(
                                plan.RootPath))
                        {
                            failure = CheckpointRetentionFailure.InvalidRoot;
                            return false;
                        }
                        if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                        {
                            failure = CheckpointRetentionFailure.BudgetExceeded;
                            return false;
                        }
                        // The re-plan has its own plan-limit clock, started here: the time
                        // the caller already spent must not count against it.
                        if (!TryRevalidatePlanEvidence(plan, plan.RootPath, files,
                                RebaseElapsed(elapsedMilliseconds), out failure)) return false;

                        bool leftoverStepOk = TryRetireLeftoverPendingGrants(plan, plan.RootPath,
                            files, stillAdmitted, elapsedMilliseconds, out leftoverRetired,
                            out leftoverKept, out bool leftoverTouched, out failure);
                        if (!leftoverStepOk) return false;
                        if (leftoverTouched)
                        {
                            // The grant evidence the plan was proven against changed; the next
                            // run plans again and deletes what the lifted floor allows.
                            failure = CheckpointRetentionFailure.None;
                            return true;
                        }

                        CheckpointRetentionPlan.Candidate[] scheduled = plan.ScheduledDeletions;
                        // Validate every ACK tree that this apply may clean before its first
                        // mutation. Orphan ACK directories are not read as rosters during
                        // planning because their containers are already gone, so they need
                        // this explicit preflight alongside the normal plan revalidation.
                        for (int i = 0; i < scheduled.Length; i++)
                        {
                            if (!TryBuildAckCleanupInventory(plan.RootPath,
                                    AckCommitDirectory(plan.RootPath,
                                        scheduled[i].Reference), plan.Policy,
                                    elapsedMilliseconds, out _, out failure))
                            {
                                return false;
                            }
                        }
                        string[] orphanDirectories = plan.OrphanAckDirectories;
                        for (int i = 0; i < orphanDirectories.Length; i++)
                        {
                            if (!TryBuildAckCleanupInventory(plan.RootPath,
                                    orphanDirectories[i], plan.Policy,
                                    elapsedMilliseconds, out _, out failure))
                            {
                                return false;
                            }
                        }

                        for (int i = 0; i < scheduled.Length; i++)
                        {
                            if (!StillAdmitted(stillAdmitted))
                            {
                                failure = CheckpointRetentionFailure.Superseded;
                                return false;
                            }
                            if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                            {
                                failure = CheckpointRetentionFailure.BudgetExceeded;
                                return false;
                            }
                            CheckpointRetentionPlan.Candidate candidate = scheduled[i];
                            if (!TryRevalidateCandidate(plan.RootPath, plan, candidate,
                                    files, out bool present, out failure)) return false;
                            if (present)
                            {
                                // Recheck after the candidate read: a load can be
                                // admitted while the verifier is running.
                                if (!StillAdmitted(stillAdmitted))
                                {
                                    failure = CheckpointRetentionFailure.Superseded;
                                    return false;
                                }
                                if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                                {
                                    failure = CheckpointRetentionFailure.BudgetExceeded;
                                    return false;
                                }
                                files.Delete(candidate.Path);
                                removed++;
                                if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                                {
                                    failure = CheckpointRetentionFailure.BudgetExceeded;
                                    return false;
                                }
                            }
                            // The container is gone (now or earlier): its ACK
                            // records name no revision any more.
                            if (!TryRemoveAckRecords(plan.RootPath, files,
                                    AckCommitDirectory(plan.RootPath, candidate.Reference),
                                    plan.Policy, elapsedMilliseconds,
                                    ref recordsRemoved, out failure, stillAdmitted))
                            {
                                return false;
                            }
                        }
                        string[] orphans = plan.OrphanAckDirectories;
                        int orphanDirectoriesToRemove = Math.Min(orphans.Length,
                            plan.Policy.MaximumDeletionsPerRun);
                        deferredAckDirectories = orphans.Length - orphanDirectoriesToRemove;
                        for (int i = 0; i < orphanDirectoriesToRemove; i++)
                        {
                            if (!StillAdmitted(stillAdmitted))
                            {
                                failure = CheckpointRetentionFailure.Superseded;
                                return false;
                            }
                            if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                            {
                                failure = CheckpointRetentionFailure.BudgetExceeded;
                                return false;
                            }
                            if (!TryRemoveAckRecords(plan.RootPath, files, orphans[i],
                                    plan.Policy, elapsedMilliseconds,
                                    ref recordsRemoved, out failure, stillAdmitted))
                            {
                                return false;
                            }
                        }
                        failure = CheckpointRetentionFailure.None;
                        return true;
                    }
                    catch (Exception)
                    {
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                }
            }
        }

        private static bool IsPlainAckRecordFile(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return File.Exists(path) &&
                    (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool IsPlainAckRecordDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return Directory.Exists(path) &&
                    (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryCheckAckCleanupTime(CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds, out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            if (TryCheckApplyTime(policy, elapsedMilliseconds)) return true;
            failure = CheckpointRetentionFailure.BudgetExceeded;
            return false;
        }

        private static bool TryListAckEntries(string directory, int maximumEntries,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            out string[] entries, out CheckpointRetentionFailure failure)
        {
            entries = null;
            if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
            try
            {
                var found = new List<string>();
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if (found.Count >= maximumEntries)
                    {
                        failure = CheckpointRetentionFailure.EntryLimitReached;
                        return false;
                    }
                    found.Add(entry);
                }
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
                entries = found.ToArray();
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryFindAckChild(string parent, string child,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            out bool present, out FileAttributes attributes,
            out CheckpointRetentionFailure failure)
        {
            present = false;
            attributes = 0;
            if (!TryListAckEntries(parent,
                    CheckpointRetentionPlan.MaximumManagedDependencyEntries,
                    policy, elapsedMilliseconds, out string[] entries, out failure)) return false;
            try
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if (!AckPathsEqual(entries[i], child)) continue;
                    if (present)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    attributes = File.GetAttributes(entries[i]);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    present = true;
                }
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool AckPathsEqual(string left, string right)
        {
            try
            {
                string leftFull = Path.GetFullPath(left).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rightFull = Path.GetFullPath(right).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(leftFull, rightFull, comparison);
            }
            catch (Exception) { return false; }
        }

        private sealed class AckCleanupInventory
        {
            internal bool CommitPresent;
            internal bool PeersPresent;
            internal bool OrphanCommitMarkerPresent;
            internal string[] FilesToDelete = new string[0];
            internal string[] PeerFiles = new string[0];
        }

        private static string AckCommitDirectory(string storeRoot,
            CampaignRevisionReference reference)
            => Path.Combine(storeRoot, ".replica-acks", reference.CampaignId.ToString("N"),
                reference.Revision.ToString("D20", CultureInfo.InvariantCulture) + "_" +
                reference.ManifestHashText);

        /// <summary>
        /// Captures the complete known ACK cleanup shape before deletion: the
        /// canonical commit and campaign paths, a plain roster if still present,
        /// a flat set of canonical peer records, and only supported durability
        /// markers. Missing roster/peer entries are accepted because a previous
        /// cleanup may have stopped after deleting some of those files.
        /// </summary>
        private static bool TryBuildAckCleanupInventory(string storeRoot,
            string commitDirectory, CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds, out AckCleanupInventory inventory,
            out CheckpointRetentionFailure failure)
        {
            inventory = null;
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
                string fullStore = Path.GetFullPath(storeRoot);
                string ackRoot = Path.Combine(fullStore,
                    CheckpointReplicaAckStore.ManagedDirectoryName);
                string campaignDirectory = Path.GetDirectoryName(commitDirectory);
                string campaignName = Path.GetFileName(campaignDirectory);
                string commitName = Path.GetFileName(commitDirectory);
                if (!Guid.TryParseExact(campaignName, "N", out Guid campaignId) ||
                    campaignId == Guid.Empty ||
                    !string.Equals(campaignName, campaignId.ToString("N"),
                        StringComparison.Ordinal) ||
                    !TryParseAckCommitDirectoryName(campaignName, commitName,
                        out CampaignRevisionReference reference) ||
                    !AckPathsEqual(commitDirectory,
                        AckCommitDirectory(fullStore, reference)) ||
                    !IsSafeManagedDirectory(fullStore) ||
                    !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;

                var result = new AckCleanupInventory();
                string canonicalCampaign = Path.Combine(ackRoot, campaignName);
                if (!TryFindAckChild(fullStore, ackRoot, policy, elapsedMilliseconds,
                        out bool ackRootPresent, out FileAttributes ackRootAttributes,
                        out failure)) return false;
                if (!ackRootPresent)
                {
                    inventory = result;
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                if ((ackRootAttributes & FileAttributes.Directory) == 0 ||
                    (ackRootAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !IsSafeManagedDirectory(ackRoot) ||
                    !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;

                if (!TryFindAckChild(ackRoot, canonicalCampaign,
                        policy, elapsedMilliseconds, out bool campaignPresent,
                        out FileAttributes campaignAttributes, out failure))
                    return false;
                if (!campaignPresent)
                {
                    inventory = result;
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                if ((campaignAttributes & FileAttributes.Directory) == 0 ||
                    (campaignAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !IsSafeManagedDirectory(canonicalCampaign) ||
                    !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;

                if (!TryListAckEntries(canonicalCampaign,
                        CheckpointRetentionPlan.MaximumManagedDependencyEntries,
                        policy, elapsedMilliseconds, out string[] campaignEntries,
                        out failure)) return false;
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                var campaignDirectories = new List<string>();
                for (int i = 0; i < campaignEntries.Length; i++)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    string entry = campaignEntries[i];
                    FileAttributes attributes = File.GetAttributes(entry);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        return false;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!TryParseAckCommitDirectoryName(campaignName,
                                Path.GetFileName(entry), out _) ||
                            !IsSafeManagedDirectory(entry) ||
                            !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                        campaignDirectories.Add(entry);
                        if (AckPathsEqual(entry, commitDirectory)) result.CommitPresent = true;
                    }
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                }
                string[] campaignDirectoryArray = campaignDirectories.ToArray();
                for (int i = 0; i < campaignEntries.Length; i++)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    string entry = campaignEntries[i];
                    FileAttributes attributes = File.GetAttributes(entry);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if ((attributes & FileAttributes.Directory) != 0) continue;
                    bool validatedMarker = IsValidatedDirectoryMarkerForChildren(
                        canonicalCampaign, campaignDirectoryArray, entry);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if (validatedMarker) continue;
                    if (!TryClassifyOrphanAckCommitMarker(campaignName,
                            canonicalCampaign, entry, campaignDirectoryArray,
                            out string orphanCommit))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    if (AckPathsEqual(orphanCommit, commitDirectory))
                        result.OrphanCommitMarkerPresent = true;
                }

                if (!result.CommitPresent)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    inventory = result;
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }

                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure) ||
                    !IsSafeManagedDirectory(commitDirectory) ||
                    !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                string rosterPath = Path.Combine(commitDirectory,
                    CheckpointReplicaAckStore.RosterFileName);
                string peers = Path.Combine(commitDirectory,
                    CheckpointReplicaAckStore.PeersDirectoryName);
                if (!TryListAckEntries(commitDirectory, 3, policy, elapsedMilliseconds,
                        out string[] commitEntries, out failure)) return false;
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                var peerMarkerEntries = new List<string>();
                for (int i = 0; i < commitEntries.Length; i++)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    string entry = commitEntries[i];
                    if (AckPathsEqual(entry, rosterPath))
                    {
                        if (!IsPlainAckRecordFile(entry) ||
                            !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                        result.FilesToDelete = AppendPath(result.FilesToDelete, entry);
                        continue;
                    }
                    if (AckPathsEqual(entry, peers))
                    {
                        FileAttributes attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.Directory) == 0 ||
                            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                            !IsPlainAckRecordDirectory(entry) ||
                            !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                        result.PeersPresent = true;
                        continue;
                    }
                    peerMarkerEntries.Add(entry);
                }

                if (peerMarkerEntries.Count != 0 && !result.PeersPresent) return false;
                for (int i = 0; i < peerMarkerEntries.Count; i++)
                {
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    string marker = peerMarkerEntries[i];
                    if (!CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            peers, marker) ||
                        !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                    result.FilesToDelete = AppendPath(result.FilesToDelete, marker);
                }

                if (result.PeersPresent)
                {
                    if (!TryListAckEntries(peers,
                            CheckpointReplicaAckStore.MaximumPeerFilesToInspect,
                            policy, elapsedMilliseconds, out string[] peerEntries,
                            out failure)) return false;
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    for (int i = 0; i < peerEntries.Length; i++)
                    {
                        if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                            return false;
                        string path = peerEntries[i];
                        if (!CheckpointReplicaAckStore.TryParsePeerFileName(
                                Path.GetFileName(path), out _, out _) ||
                            !IsPlainAckRecordFile(path) ||
                            !TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
                        result.PeerFiles = AppendPath(result.PeerFiles, path);
                        result.FilesToDelete = AppendPath(result.FilesToDelete, path);
                    }
                }
                Array.Sort(result.FilesToDelete, StringComparer.Ordinal);
                Array.Sort(result.PeerFiles, StringComparer.Ordinal);
                inventory = result;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                if (failure != CheckpointRetentionFailure.BudgetExceeded &&
                    failure != CheckpointRetentionFailure.EntryLimitReached)
                    failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static string[] AppendPath(string[] paths, string path)
        {
            var result = new string[paths.Length + 1];
            Array.Copy(paths, result, paths.Length);
            result[paths.Length] = path;
            return result;
        }

        /// <summary>
        /// Removes the roster and peer records of one replica-ACK commit directory
        /// whose committed container no longer exists. The directory must carry a
        /// canonical name and contain only the roster file and a flat peers
        /// directory; anything else is left alone. Files go through the file
        /// adapter one by one (each is a harmless partial state); the emptied
        /// directories are removed last, best effort.
        /// </summary>
        private static bool TryRemoveAckRecords(string storeRoot,
            ICheckpointPublicationFiles files, string commitDirectory,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            ref int removed, out CheckpointRetentionFailure failure,
            Func<bool> stillAdmitted = null)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            if (!StillAdmitted(stillAdmitted))
            {
                failure = CheckpointRetentionFailure.Superseded;
                return false;
            }
            string campaignDirectory = Path.GetDirectoryName(commitDirectory);
            string commitName = Path.GetFileName(commitDirectory);
            if (!Guid.TryParseExact(Path.GetFileName(campaignDirectory), "N",
                    out _) ||
                !TryParseAckCommitDirectoryName(Path.GetFileName(campaignDirectory),
                    commitName, out CampaignRevisionReference reference)) return false;
            // Never touch a directory whose container exists.
            if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
            string containerPath = CheckpointPublicationStore.CommittedPath(storeRoot,
                reference);
            bool containerFile = files.FileExists(containerPath);
            if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
            bool containerDirectory = files.DirectoryExists(containerPath);
            if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure)) return false;
            if (containerFile || containerDirectory)
            {
                failure = CheckpointRetentionFailure.None;
                return true;
            }

            if (!TryBuildAckCleanupInventory(storeRoot, commitDirectory,
                    policy, elapsedMilliseconds, out AckCleanupInventory inventory,
                    out failure)) return false;
            if (!inventory.CommitPresent)
            {
                if (inventory.OrphanCommitMarkerPresent)
                    return TryRemoveAckCommitMarker(storeRoot, files, commitDirectory,
                        policy, elapsedMilliseconds, out failure, stillAdmitted);
                failure = CheckpointRetentionFailure.None;
                return true;
            }

            string[] filesToDelete = inventory.FilesToDelete;
            for (int i = 0; i < filesToDelete.Length; i++)
            {
                // Re-scan the full ACK commit and peers tree at each mutation
                // boundary. A new unknown entry or a replaced link refuses the
                // remainder before it can be mistaken for a roster/peer record.
                if (!TryBuildAckCleanupInventory(storeRoot, commitDirectory,
                        policy, elapsedMilliseconds, out AckCleanupInventory current,
                        out failure)) return false;
                if (!AckInventoryContains(current.FilesToDelete, filesToDelete[i]))
                    continue;
                if (!StillAdmitted(stillAdmitted))
                {
                    failure = CheckpointRetentionFailure.Superseded;
                    return false;
                }
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
                files.Delete(filesToDelete[i]);
                removed++;
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
            }

            string peers = Path.Combine(commitDirectory,
                CheckpointReplicaAckStore.PeersDirectoryName);
            if (!TryBuildAckCleanupInventory(storeRoot, commitDirectory,
                    policy, elapsedMilliseconds, out AckCleanupInventory afterFiles,
                    out failure)) return false;
            if (afterFiles.PeersPresent && afterFiles.PeerFiles.Length == 0)
            {
                try
                {
                    // The peer directory marker is removed as one of the validated
                    // files above. A remaining empty directory is a retryable state.
                    if (!StillAdmitted(stillAdmitted))
                    {
                        failure = CheckpointRetentionFailure.Superseded;
                        return false;
                    }
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    Directory.Delete(peers);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                }
                catch (Exception)
                {
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
            }

            string commitMarker = Path.Combine(campaignDirectory,
                DurableMarkerPrefix + commitName + DurableMarkerSuffix);
            if (!TryBuildAckCleanupInventory(storeRoot, commitDirectory,
                    policy, elapsedMilliseconds, out AckCleanupInventory beforeCommitDelete,
                    out failure)) return false;
            if (beforeCommitDelete.CommitPresent && !beforeCommitDelete.PeersPresent &&
                beforeCommitDelete.FilesToDelete.Length == 0)
            {
                try
                {
                    if (!StillAdmitted(stillAdmitted))
                    {
                        failure = CheckpointRetentionFailure.Superseded;
                        return false;
                    }
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                    Directory.Delete(commitDirectory);
                    if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                        return false;
                }
                catch (Exception)
                {
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
            }
            if (!Directory.Exists(commitDirectory) && File.Exists(commitMarker))
                return TryRemoveAckCommitMarker(storeRoot, files, commitDirectory,
                    policy, elapsedMilliseconds, out failure, stillAdmitted);
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool AckInventoryContains(string[] paths, string expected)
        {
            for (int i = 0; i < paths.Length; i++)
                if (AckPathsEqual(paths[i], expected)) return true;
            return false;
        }

        private const string DurableMarkerPrefix = ".checkpoint-durable-";
        private const string DurableMarkerSuffix = ".v1";

        /// <summary>
        /// Removes the Windows durability marker that sits beside a replica-ACK commit
        /// folder (<c>.checkpoint-durable-&lt;folder&gt;.v1</c>). Best effort: a marker
        /// that cannot be removed is picked up again by the next run.
        /// </summary>
        private static bool TryRemoveAckCommitMarker(string storeRoot,
            ICheckpointPublicationFiles files, string commitDirectory,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            out CheckpointRetentionFailure failure, Func<bool> stillAdmitted = null)
        {
            try
            {
                if (!TryBuildAckCleanupInventory(storeRoot, commitDirectory,
                        policy, elapsedMilliseconds, out AckCleanupInventory inventory,
                        out failure)) return false;
                if (inventory.CommitPresent || !inventory.OrphanCommitMarkerPresent)
                {
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                string marker = Path.Combine(Path.GetDirectoryName(commitDirectory),
                    DurableMarkerPrefix + Path.GetFileName(commitDirectory) +
                    DurableMarkerSuffix);
                if (!StillAdmitted(stillAdmitted))
                {
                    failure = CheckpointRetentionFailure.Superseded;
                    return false;
                }
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
                files.Delete(marker);
                if (!TryCheckAckCleanupTime(policy, elapsedMilliseconds, out failure))
                    return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// True when <paramref name="entryPath"/> is a plain-file durability marker for a
        /// replica-ACK commit folder of this campaign that no longer exists. The marker is
        /// the only trace of an interrupted deletion, so it is an orphan to remove rather
        /// than ambiguous evidence.
        /// </summary>
        private static bool TryClassifyOrphanAckCommitMarker(string campaignName,
            string campaignEntry, string entryPath, string[] commitDirectories,
            out string orphanCommitDirectory)
        {
            orphanCommitDirectory = null;
            string name = Path.GetFileName(entryPath);
            if (name.Length <= DurableMarkerPrefix.Length + DurableMarkerSuffix.Length ||
                !name.StartsWith(DurableMarkerPrefix, StringComparison.Ordinal) ||
                !name.EndsWith(DurableMarkerSuffix, StringComparison.Ordinal)) return false;
            string commitName = name.Substring(DurableMarkerPrefix.Length,
                name.Length - DurableMarkerPrefix.Length - DurableMarkerSuffix.Length);
            if (!TryParseAckCommitDirectoryName(campaignName, commitName, out _))
                return false;
            for (int i = 0; i < commitDirectories.Length; i++)
                if (string.Equals(Path.GetFileName(commitDirectories[i]), commitName,
                        StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                if (Directory.Exists(entryPath) || !File.Exists(entryPath)) return false;
                FileAttributes attributes = File.GetAttributes(entryPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
            }
            catch (Exception) { return false; }
            orphanCommitDirectory = Path.Combine(campaignEntry, commitName);
            return true;
        }

        private static bool TryPlanCore(string root, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, long candidateVerificationByteBudget,
            long availableBytesAtPlan, Func<long> elapsedMilliseconds,
            DateTime nowUtc, Func<string, DateTime?> lastWriteUtc,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || files == null || candidateVerificationByteBudget < 0 ||
                candidateVerificationByteBudget >
                    CheckpointRetentionPlan.MaximumVerifiedCandidateBytesPerPlan) return false;
            if (policy.TargetFreeBytes > 0L && availableBytesAtPlan < 0L)
            {
                failure = CheckpointRetentionFailure.FreeSpaceProbeRequired;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveRoot(root, out string rootPath,
                    out CheckpointPublicationFailure rootFailure))
            {
                failure = MapRootFailure(rootFailure);
                return false;
            }
            if (IsManagedCatalogStorePath(rootPath))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryPlanUnderLease(rootPath, policy, files,
                        candidateVerificationByteBudget, availableBytesAtPlan,
                        elapsedMilliseconds, null, null, false, nowUtc, lastWriteUtc,
                        null, out plan, out failure);
                }
                catch (Exception)
                {
                    plan = null;
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>
        /// Applies one explicit plan under the publication lease. If the whole-run
        /// time budget expires between candidates, the call returns false with
        /// <see cref="CheckpointRetentionFailure.BudgetExceeded"/> and the number
        /// already removed; the same plan is retryable because deletion is
        /// idempotent and every remaining candidate is revalidated again.
        /// </summary>
        public static bool TryApply(CheckpointRetentionPlan plan, out int removed,
            out CheckpointRetentionFailure failure)
            => TryApply(plan, plan == null ? null : plan.Files, out removed, out failure);

        internal static bool TryApply(CheckpointRetentionPlan plan,
            ICheckpointPublicationFiles files, out int removed,
            out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryApply(plan, files, () => clock.ElapsedMilliseconds,
                out removed, out failure);
        }

        internal static bool TryApply(CheckpointRetentionPlan plan,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            out int removed, out CheckpointRetentionFailure failure)
        {
            removed = 0;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (plan == null || files == null) return false;
            if (!CheckpointPublicationStore.TryResolveRoot(plan.RootPath, out string rootPath,
                    out CheckpointPublicationFailure rootFailure))
            {
                failure = MapRootFailure(rootFailure);
                return false;
            }
            if (IsManagedCatalogStorePath(rootPath))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            if (plan.ScheduledDeletionCount == 0 && plan.LeftoverPendingGrants.Length == 0)
            {
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    if (!CheckpointPublicationStore.TryValidateManagedDirectories(rootPath))
                    {
                        failure = CheckpointRetentionFailure.InvalidRoot;
                        return false;
                    }
                    if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                    {
                        failure = CheckpointRetentionFailure.BudgetExceeded;
                        return false;
                    }
                    if (!TryRevalidatePlanEvidence(plan, rootPath, files,
                            elapsedMilliseconds, out failure)) return false;

                    // The same leftover step as the automatic apply (slice P2A-S5): a store that
                    // retired leftover pickup evidence leaves its container deletions to a fresh plan.
                    if (!TryRetireLeftoverPendingGrants(plan, rootPath, files, null,
                            elapsedMilliseconds, out _, out _, out bool leftoverTouched,
                            out failure)) return false;
                    if (leftoverTouched)
                    {
                        failure = CheckpointRetentionFailure.None;
                        return true;
                    }

                    CheckpointRetentionPlan.Candidate[] scheduled = plan.ScheduledDeletions;
                    for (int i = 0; i < scheduled.Length; i++)
                    {
                        if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                        {
                            failure = CheckpointRetentionFailure.BudgetExceeded;
                            return false;
                        }
                        CheckpointRetentionPlan.Candidate candidate = scheduled[i];
                        if (!TryRevalidateCandidate(rootPath, plan, candidate, files,
                                out bool present, out failure)) return false;
                        // An earlier interrupted run may already have removed this
                        // exact candidate. Deletion is idempotent, so skip it instead
                        // of declaring the whole plan stale.
                        if (!present) continue;
                        // Candidate verification can read a bounded container and
                        // its components. If that work crosses the whole-run
                        // deadline, do not begin the following destructive step.
                        if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                        {
                            failure = CheckpointRetentionFailure.BudgetExceeded;
                            return false;
                        }
                        files.Delete(candidate.Path);
                        removed++;
                    }
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>
        /// Explicitly removes orphaned revision indexes for campaigns that still
        /// have a valid stored head. Transition witnesses are retained because
        /// delayed enrollment and initialized selection may still need a pruned
        /// child's parent manifest to validate their source ancestry. The current
        /// head's index is never removed, malformed or mismatched files are
        /// preserved as evidence, and campaigns without a head are not scanned.
        /// Run this after container cleanup; it is a separate, bounded operator
        /// action. Managed campaign-store roots refuse this path until their
        /// catalog dependencies can be captured safely.
        /// </summary>
        public static bool TryPruneOrphanDerivatives(string root,
            CheckpointRetentionPolicy policy, out int removed,
            out CheckpointRetentionFailure failure)
            => TryPruneOrphanDerivatives(root, policy,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out removed, out failure);

        internal static bool TryPruneOrphanDerivatives(string root,
            CheckpointRetentionPolicy policy, ICheckpointPublicationFiles files,
            out int removed, out CheckpointRetentionFailure failure)
        {
            removed = 0;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || files == null) return false;
            if (!CheckpointPublicationStore.TryResolveRoot(root, out string rootPath,
                    out CheckpointPublicationFailure rootFailure))
            {
                failure = MapRootFailure(rootFailure);
                return false;
            }
            if (IsManagedCatalogStorePath(rootPath))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    if (!CheckpointPublicationStore.TryValidateManagedDirectories(rootPath))
                    {
                        failure = CheckpointRetentionFailure.InvalidRoot;
                        return false;
                    }
                    CheckpointPublicationStore.QuarantineStrandedTemporariesUnderLease(rootPath, files);
                    if (!TryReadHeadsUnderLease(rootPath, files, null,
                            out Dictionary<Guid, CampaignRevisionReference> heads,
                            out failure)) return false;

                    var campaignIds = new List<Guid>(heads.Keys);
                    campaignIds.Sort(CompareCampaignIds);
                    int budget = policy.MaximumDeletionsPerRun;
                    for (int i = 0; i < campaignIds.Count; i++)
                    {
                        Guid campaignId = campaignIds[i];
                        CampaignRevisionReference head = heads[campaignId];
                        string indexDirectory = Path.Combine(Path.Combine(rootPath,
                            CheckpointRevisionIndexStore.ManagedDirectoryName),
                            campaignId.ToString("N"));
                        if (!TryPruneDerivativeDirectory(rootPath, indexDirectory,
                                campaignId, head, '_', ".idx", false, files,
                                ref budget, ref removed, out failure)) return false;
                        string witnessDirectory = Path.Combine(Path.Combine(rootPath,
                            CheckpointTransitionWitnessStore.ManagedDirectoryName),
                            campaignId.ToString("N"));
                        if (!TryPruneDerivativeDirectory(rootPath, witnessDirectory,
                                campaignId, head, '-', ".witness", true, files,
                                ref budget, ref removed, out failure)) return false;
                    }
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
            }
        }

        private static bool TryPruneDerivativeDirectory(string rootPath,
            string directory, Guid campaignId, CampaignRevisionReference head,
            char separator, string suffix, bool witness,
            ICheckpointPublicationFiles files, ref int budget, ref int removed,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.None;
            if (!files.DirectoryExists(directory)) return true;
            if (!IsSafeManagedDirectory(directory) ||
                Directory.GetDirectories(directory).Length != 0)
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            // A transition witness is also the retained parent-manifest bridge
            // for delayed birth and initialized-selection validation. This store
            // has no bounded inventory of every lifecycle/selection that can
            // still depend on a pruned child, so cleanup cannot prove a witness
            // safe to discard. Preserve all witnesses until that dependency
            // proof exists; revision indexes are independently reconstructible
            // only while their exact committed container is present.
            if (witness) return true;
            string[] names = files.ListFiles(directory);
            if (names == null)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
            if (names.Length > CheckpointRetentionPlan.MaximumDerivativeEntriesPerCampaign)
            {
                failure = CheckpointRetentionFailure.EntryLimitReached;
                return false;
            }
            Array.Sort(names, StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                if (budget <= 0) return true;
                if (!TryParseDerivativeName(names[i], campaignId, separator, suffix,
                        out CampaignRevisionReference reference)) continue;
                if (reference.Equals(head)) continue;
                string path = Path.Combine(directory, names[i]);
                if (!TryValidateDerivativeFile(files, path)) continue;
                string committed = CheckpointPublicationStore.CommittedPath(rootPath,
                    reference);
                if (files.FileExists(committed) || files.DirectoryExists(committed))
                    continue;
                int maximumBytes = witness
                    ? CheckpointTransitionWitnessCodec.MaximumEncodedBytes
                    : CheckpointRevisionIndexStore.MaximumIndexBytesForReplica;
                if (!TryReadBounded(files, path, maximumBytes, out byte[] payload))
                    continue;
                bool matches;
                if (witness)
                {
                    if (!CheckpointTransitionWitnessCodec.TryDecode(payload,
                            out CheckpointTransitionWitness decoded, out _) ||
                        decoded == null) continue;
                    matches = decoded.ChildReference.Equals(reference);
                }
                else
                {
                    if (!CheckpointRevisionIndexStore.TryDecode(payload,
                            out CheckpointRevisionIndex decoded) || decoded == null)
                        continue;
                    matches = decoded.Reference.Equals(reference);
                }
                if (!matches) continue;
                // Recheck the leaf immediately before mutation. The publication
                // lease excludes cooperating writers, while the file-type check
                // ensures an orphaned index link cannot make cleanup act through
                // a path whose target belongs outside this store.
                if (!TryValidateDerivativeFile(files, path)) continue;
                files.Delete(path);
                removed++;
                budget--;
            }
            return true;
        }

        private static bool TryParseDerivativeName(string name, Guid campaignId,
            char separator, string suffix, out CampaignRevisionReference reference)
        {
            reference = null;
            if (string.IsNullOrEmpty(name) || campaignId == Guid.Empty ||
                !name.EndsWith(suffix, StringComparison.Ordinal)) return false;
            string stem = name.Substring(0, name.Length - suffix.Length);
            int split = stem.IndexOf(separator);
            if (split <= 0 || split != stem.LastIndexOf(separator)) return false;
            string revisionText = stem.Substring(0, split);
            string hashText = stem.Substring(split + 1);
            if (revisionText.Length != 20 || hashText.Length != 64) return false;
            for (int i = 0; i < revisionText.Length; i++)
                if (revisionText[i] < '0' || revisionText[i] > '9') return false;
            for (int i = 0; i < hashText.Length; i++)
            {
                char c = hashText[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            if (!ulong.TryParse(revisionText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong revision) || revision == 0UL ||
                !string.Equals(revisionText,
                    revision.ToString("D20", CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            return CampaignRevisionReference.TryParse(campaignId.ToString("N"), revision,
                hashText, out reference, out _) && reference != null &&
                reference.CampaignId == campaignId && reference.Revision == revision;
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (files == null || string.IsNullOrEmpty(path) || maximumBytes <= 0)
                return false;
            try
            {
                if (!TryValidateDerivativeFile(files, path)) return false;
                long physicalLength = new FileInfo(path).Length;
                if (physicalLength <= 0 || physicalLength > maximumBytes) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null) return false;
                    using (var memory = new MemoryStream())
                    {
                        var buffer = new byte[8192];
                        while (true)
                        {
                            int read = stream.Read(buffer, 0, buffer.Length);
                            if (read == 0) break;
                            if (memory.Length > maximumBytes - (long)read) return false;
                            memory.Write(buffer, 0, read);
                        }
                        if (memory.Length == 0) return false;
                        bytes = memory.ToArray();
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryValidateDerivativeFile(ICheckpointPublicationFiles files,
            string path)
        {
            if (files == null || string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryCheckPlanTime(CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds)
        {
            if (policy == null || policy.MaximumPlanMilliseconds <= 0L) return true;
            if (elapsedMilliseconds == null) return false;
            try { return elapsedMilliseconds() <= policy.MaximumPlanMilliseconds; }
            catch (Exception) { return false; }
        }

        internal static bool IsPlanTimeWithinBudget(CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds) => TryCheckPlanTime(policy, elapsedMilliseconds);

        private static bool TryCheckApplyTime(CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds)
        {
            if (policy == null || policy.MaximumApplyMilliseconds <= 0L) return true;
            if (elapsedMilliseconds == null) return false;
            try { return elapsedMilliseconds() <= policy.MaximumApplyMilliseconds; }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// The optional lifecycle gate. A missing gate is open; a faulting gate is
        /// closed, because a cleanup must never delete under a state it cannot read.
        /// </summary>
        private static bool StillAdmitted(Func<bool> stillAdmitted)
        {
            if (stillAdmitted == null) return true;
            try { return stillAdmitted(); }
            catch (Exception) { return false; }
        }

        /// <summary>Most leftover pickup-evidence directories one apply of one store retires.</summary>
        internal const int MaximumLeftoverRetirementsPerApply = 4;

        /// <summary>Most leftover directories one apply of one store looks at, retired or kept.</summary>
        internal const int MaximumLeftoverAttemptsPerApply = 16;

        /// <summary>
        /// Retires leftover pickup evidence (slice P2A-S5), under the leases the caller holds and
        /// right after the plan evidence was revalidated. A pending grant-append directory under a
        /// revision P below the head is a leftover of a crash between commit and retirement. Its
        /// records are retired only when the campaign's container for revision P+1 (the only one
        /// that claims that revision, and either the head or provably in the head's history) is a
        /// direct Continue of exactly P and holds every record
        /// (<see cref="CampaignGrantAppendStore.TryRetireLeftoverUnderLease"/>). Without that proof
        /// P stays pinned. The head's own pending directory is never a leftover. The lifecycle gate
        /// and the apply time are asked before every file removal; a stop reports the same failure
        /// the container loop reports. <paramref name="touched"/> says that a file was removed (or
        /// may have been): the caller then ends the apply without deleting a container.
        /// </summary>
        private static bool TryRetireLeftoverPendingGrants(CheckpointRetentionPlan plan,
            string rootPath, ICheckpointPublicationFiles files, Func<bool> stillAdmitted,
            Func<long> elapsedMilliseconds, out int retiredDirectories, out int keptDirectories,
            out bool touched, out CheckpointRetentionFailure failure)
        {
            retiredDirectories = 0;
            keptDirectories = 0;
            touched = false;
            failure = CheckpointRetentionFailure.None;
            CheckpointRetentionPlan.LeftoverPendingGrant[] leftovers = plan.LeftoverPendingGrants;
            if (leftovers.Length == 0) return true;

            CheckpointRetentionFailure stopped = CheckpointRetentionFailure.None;
            Func<bool> mayDelete = () =>
            {
                if (!StillAdmitted(stillAdmitted))
                {
                    stopped = CheckpointRetentionFailure.Superseded;
                    return false;
                }
                if (!TryCheckApplyTime(plan.Policy, elapsedMilliseconds))
                {
                    stopped = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                return true;
            };
            var heads = new Dictionary<Guid, CheckpointStagedCandidate>();
            CheckpointHistoryStore historyStore = null;
            bool historyResolved = false;
            try
            {
                int attempts = 0;
                for (int i = 0; i < leftovers.Length &&
                    attempts < MaximumLeftoverAttemptsPerApply &&
                    retiredDirectories < MaximumLeftoverRetirementsPerApply; i++)
                {
                    if (!mayDelete())
                    {
                        failure = stopped;
                        return false;
                    }
                    attempts++;
                    CampaignRevisionReference parent = leftovers[i].Parent;
                    CheckpointRetentionCampaign campaign = parent == null ? null
                        : TryFindCampaign(plan, parent.CampaignId);
                    if (campaign == null || campaign.Head == null ||
                        parent.Revision >= campaign.Head.Revision ||
                        !TryFindLeftoverSuccessor(plan, rootPath, files, campaign, parent,
                            heads, ref historyStore, ref historyResolved,
                            out CampaignRevisionReference successor))
                    {
                        keptDirectories++;
                        continue;
                    }
                    bool retired = CampaignGrantAppendStore.TryRetireLeftoverUnderLease(rootPath,
                        files, parent, successor, campaign.Head, mayDelete,
                        out int records, out bool witness, out int scratchRetired,
                        out int scratchKept, out CampaignGrantAppendFailure storeFailure);
                    bool removed = records > 0 || witness || scratchRetired > 0;
                    if (removed) touched = true;
                    if (retired)
                    {
                        // A directory counts as retired when nothing in it pins its parent any more;
                        // one that still holds a file that may be evidence is kept (and reported).
                        if (removed && scratchKept == 0) retiredDirectories++;
                        else keptDirectories++;
                        continue;
                    }
                    if (stopped != CheckpointRetentionFailure.None)
                    {
                        failure = stopped;
                        return false;
                    }
                    if (storeFailure == CampaignGrantAppendFailure.StorageFailure)
                    {
                        // A removal may have happened without being counted: stop the whole apply.
                        touched = true;
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                    // Any other refusal is the proof not holding: nothing was removed (a removal
                    // only starts after the whole proof held), the records stay, and the parent
                    // stays pinned exactly as before.
                    keptDirectories++;
                }
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                touched = true;
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
            finally
            {
                foreach (CheckpointStagedCandidate head in heads.Values)
                {
                    try { head.Dispose(); }
                    catch (Exception) { /* a failed close never changes the result */ }
                }
            }
        }

        /// <summary>
        /// Names the container of revision P+1 of <paramref name="parent"/>'s campaign: exactly one
        /// committed container may claim that revision, and it is either the campaign head or a
        /// container the head's history provably holds. Anything else is not proof.
        /// </summary>
        private static bool TryFindLeftoverSuccessor(CheckpointRetentionPlan plan, string rootPath,
            ICheckpointPublicationFiles files, CheckpointRetentionCampaign campaign,
            CampaignRevisionReference parent, Dictionary<Guid, CheckpointStagedCandidate> heads,
            ref CheckpointHistoryStore historyStore, ref bool historyResolved,
            out CampaignRevisionReference successor)
        {
            successor = null;
            if (parent.Revision == ulong.MaxValue) return false;
            ulong target = parent.Revision + 1UL;
            CampaignRevisionReference found = null;
            int claims = 0;
            string[] names = plan.CommittedEntryNames;
            for (int i = 0; i < names.Length; i++)
            {
                if (!TryParseCommittedName(names[i], out CampaignRevisionReference candidate) ||
                    candidate.CampaignId != parent.CampaignId || candidate.Revision != target)
                    continue;
                found = candidate;
                claims++;
            }
            if (claims != 1) return false;
            if (found.Equals(campaign.Head))
            {
                successor = found;
                return true;
            }
            if (found.Revision >= campaign.Head.Revision) return false;
            if (!heads.TryGetValue(campaign.CampaignId, out CheckpointStagedCandidate head))
            {
                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(rootPath,
                        campaign.Head, files, out head)) return false;
                heads.Add(campaign.CampaignId, head);
            }
            if (!historyResolved)
            {
                historyResolved = true;
                CheckpointHistoryStore.TryOpen(rootPath, out historyStore, out _);
            }
            if (!TryProveHistoricalMembership(head.Manifest, found, historyStore)) return false;
            successor = found;
            return true;
        }

        private static bool IsManagedCatalogStorePath(string rootPath)
        {
            if (string.IsNullOrEmpty(rootPath)) return false;
            try
            {
                // A valid store resolves to its catalog root. Also refuse every
                // path beneath the reserved namespace, including malformed
                // immediate children, so they cannot fall through as standalone
                // stores and bypass catalog-to-store dependency ordering.
                if (CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        rootPath, out _, out _)) return true;
                for (var directory = new DirectoryInfo(Path.GetFullPath(rootPath));
                     directory != null; directory = directory.Parent)
                    if (string.Equals(directory.Name,
                            CheckpointReplicaInstallStore.ManagedDirectoryName,
                            StringComparison.Ordinal)) return true;
                return false;
            }
            catch (Exception) { return true; }
        }

        private static bool TryPlanUnderLease(string rootPath, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, long candidateVerificationByteBudget,
            long availableBytesAtPlan, Func<long> elapsedMilliseconds,
            CheckpointRetentionPlan.Candidate[] missingScheduledCandidates,
            CampaignRevisionReference floorAnchor, bool includeManagedStoreDependencies,
            DateTime nowUtc, Func<string, DateTime?> lastWriteUtc,
            ActiveCampaignSelectionRecord selectionIdentity,
            out CheckpointRetentionPlan plan,
            out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidRoot;
            if (!CheckpointPublicationStore.TryValidateManagedDirectories(rootPath)) return false;
            // A crash can strand writer temporaries beside the heads and the
            // reservation claims. They are not evidence of anything committed, but
            // this plan refuses unknown names there, so move them aside (with a
            // reason, never deleting them) before the inventory is read.
            CheckpointPublicationStore.QuarantineStrandedTemporariesUnderLease(rootPath, files);
            if (!TryCheckPlanTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            // The age horizon is a plan-time snapshot, like the free-space
            // snapshot: apply revalidation reuses the exact same instant.
            DateTime planNowUtc = nowUtc;
            if (policy.MaximumRetainedAgeMilliseconds > 0L)
            {
                if (planNowUtc == default(DateTime)) planNowUtc = DateTime.UtcNow;
                else if (planNowUtc.Kind != DateTimeKind.Utc)
                    planNowUtc = planNowUtc.ToUniversalTime();
            }

            var safetyEvidence = new List<string>();
            if (!TryReadHeadsUnderLease(rootPath, files, safetyEvidence,
                    out Dictionary<Guid, CampaignRevisionReference> heads,
                    out failure))
                return false;
            if (!includeManagedStoreDependencies &&
                (!CheckpointNativeMaterializationIntentCodec.TryListUnderLease(
                    rootPath, files,
                    out CheckpointNativeMaterializationIntent[] pendingMaterializations) ||
                 pendingMaterializations.Length != 0))
            {
                failure = CheckpointRetentionFailure.JournalInFlight;
                return false;
            }
            if (floorAnchor != null &&
                (!heads.TryGetValue(floorAnchor.CampaignId,
                     out CampaignRevisionReference anchorHead) ||
                 floorAnchor.Revision > anchorHead.Revision))
            {
                // A pin that names no stored campaign, or a revision the store has
                // never reached, is stale selection evidence. Refusing it is safer
                // than silently planning as if no pin had been supplied.
                failure = CheckpointRetentionFailure.AnchorMismatch;
                return false;
            }
            var managedDependencies = new List<CheckpointRetentionDependency>();
            var orphanAckDirectories = new List<string>();
            if (includeManagedStoreDependencies &&
                !TryReadManagedStoreDependencyPins(rootPath, files, heads, policy,
                    elapsedMilliseconds, managedDependencies, safetyEvidence,
                    orphanAckDirectories, out failure))
                return false;
            // Automatic cleanup protects pinned revisions one by one instead of
            // lowering the floor to the oldest pin (which would keep everything
            // above a revision-one anchor forever).
            bool exactPins = policy.ExactPins;
            var exactPinned = new HashSet<string>(StringComparer.Ordinal);
            if (exactPins)
            {
                if (floorAnchor != null)
                    exactPinned.Add(ExactPinKey(floorAnchor.CampaignId, floorAnchor.Revision));
                for (int p = 0; p < managedDependencies.Count; p++)
                    exactPinned.Add(ExactPinKey(managedDependencies[p].CampaignId,
                        managedDependencies[p].Revision));
            }

            // A staged capture is not a reference into an older container: its
            // parent authority is the reservation and the still-current head, not
            // the stage file. Only journals name an in-flight old parent, and the
            // check above refuses those.
            var liveRevisions = new Dictionary<Guid, List<LiveRevisionDependency>>();
            var claimableCampaigns = new List<Guid>(heads.Keys);
            claimableCampaigns.Sort(CompareCampaignIds);
            CheckpointHistoryStore historyStore = null;
            bool historyResolved = false;
            var headManifests = new Dictionary<Guid, CheckpointManifest>();
            // The grant ledger of each campaign's current head, decoded once from the
            // head snapshot this loop already holds (slice WP-12-S2). A campaign with no
            // entry has an unknown head ledger: its containers that hold grant records stay.
            var headGrantLedgers = new Dictionary<Guid, GrantEventLedger>();
            long verifiedHeadBytes = 0;
            for (int i = 0; i < claimableCampaigns.Count; i++)
            {
                if (!TryCheckPlanTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                Guid campaignId = claimableCampaigns[i];
                CampaignRevisionReference head = heads[campaignId];
                long headLength = FileLength(CheckpointPublicationStore.CommittedPath(rootPath, head));
                if (headLength <= 0 || headLength >
                    CheckpointRetentionPlan.MaximumVerifiedHeadBytesPerPlan - verifiedHeadBytes)
                {
                    failure = CheckpointRetentionFailure.EntryLimitReached;
                    return false;
                }
                verifiedHeadBytes += headLength;
                if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(rootPath, head, files,
                        out CheckpointCommittedSnapshot snapshot,
                        out CheckpointPublicationFailure openFailure))
                {
                    failure = openFailure == CheckpointPublicationFailure.StorageFailure
                        ? CheckpointRetentionFailure.StorageFailure
                        : CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                using (snapshot)
                {
                    CheckpointManifest manifest = snapshot.Manifest;
                    if (manifest == null || manifest.Lineage == null ||
                        manifest.Lineage.CampaignId != campaignId ||
                        manifest.Lineage.Revision != head.Revision)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    headManifests.Add(campaignId, manifest);
                    if (policy.ProvesGrantPrefix)
                    {
                        GrantEventLedger headLedger = TryReadHeadGrantLedger(snapshot,
                            manifest, campaignId);
                        if (headLedger != null) headGrantLedgers[campaignId] = headLedger;
                    }
                    AddLiveRevision(liveRevisions, campaignId, head.Revision,
                        CheckpointRetentionFloorSource.Head);

                    CampaignRevisionReference parent = manifest.Lineage.Parent;
                    if (parent != null)
                    {
                        if (manifest.Lineage.Kind == CampaignLineageKind.Fork)
                            AddLiveRevision(liveRevisions, parent.CampaignId,
                                parent.Revision, CheckpointRetentionFloorSource.ForkSource,
                                parent.CampaignIdText);
                        else if (parent.CampaignId == campaignId)
                            AddLiveRevision(liveRevisions, campaignId, parent.Revision,
                                CheckpointRetentionFloorSource.ImmediateParent);
                    }

                    if (manifest.HasHistory)
                    {
                        if (!historyResolved)
                        {
                            historyResolved = true;
                            CheckpointHistoryStore.TryOpen(rootPath, out historyStore, out _);
                        }
                        bool hasExactSegmentStart = historyStore != null &&
                            historyStore.TryReadSegmentStartReference(campaignId,
                                manifest.HistoryStartRevision,
                                out CampaignRevisionReference segmentStart) &&
                            segmentStart.CampaignId == campaignId &&
                            segmentStart.Revision == manifest.HistoryStartRevision;
                        if (manifest.HistoryStartRevision > 1UL)
                        {
                            // The legacy bridge can need every container from a
                            // saved pre-segment head through the exact segment start.
                            // Preserve the whole pre-segment prefix and its start.
                            AddLiveRevision(liveRevisions, campaignId,
                                manifest.HistoryStartRevision,
                                CheckpointRetentionFloorSource.HistoryBridge);
                            AddLiveRevision(liveRevisions, campaignId, 1UL,
                                CheckpointRetentionFloorSource.LegacyPrefix);
                        }
                        else if (!hasExactSegmentStart)
                        {
                            // With no pre-segment prefix, a verified history proof
                            // can replace the start container. If the locator is
                            // missing or malformed, pin the manifest's start so that
                            // missing evidence cannot widen the deletion set.
                            AddLiveRevision(liveRevisions, campaignId,
                                manifest.HistoryStartRevision,
                                CheckpointRetentionFloorSource.HistoryBridge);
                        }
                    }
                    else
                    {
                        // V1 history has no frontier that can replace the bounded
                        // legacy container walk. No durable inventory identifies
                        // every saved campaign head, so preserve the prefix.
                        AddLiveRevision(liveRevisions, campaignId, 1UL,
                            CheckpointRetentionFloorSource.LegacyPrefix);
                    }
                }
            }

            var leftoverPendingGrants = new List<CheckpointRetentionPlan.LeftoverPendingGrant>();
            if (!TryAddForkReservationFloors(rootPath, files, heads, headManifests,
                    liveRevisions, safetyEvidence, out failure) ||
                !TryAddPendingGrantFloors(rootPath, heads, liveRevisions,
                    safetyEvidence, leftoverPendingGrants, out failure))
                return false;
            leftoverPendingGrants.Sort((left, right) =>
            {
                int order = CompareCampaignIds(left.Parent.CampaignId, right.Parent.CampaignId);
                return order != 0 ? order : left.Parent.Revision.CompareTo(right.Parent.Revision);
            });

            foreach (KeyValuePair<Guid, List<LiveRevisionDependency>> pair in liveRevisions)
                for (int i = 0; i < pair.Value.Count; i++)
                    safetyEvidence.Add("live:" + pair.Key.ToString("N") + ":" +
                        pair.Value[i].Revision.ToString(CultureInfo.InvariantCulture));
            if (floorAnchor != null)
                safetyEvidence.Add("anchor:" + floorAnchor.CampaignIdText + ":" +
                    floorAnchor.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                    floorAnchor.ManifestHashText);
            safetyEvidence.Sort(StringComparer.Ordinal);

            var floors = new Dictionary<Guid, ulong>();
            var floorCauses = new Dictionary<Guid, CheckpointRetentionFloorCause[]>();
            for (int i = 0; i < claimableCampaigns.Count; i++)
            {
                Guid campaignId = claimableCampaigns[i];
                ulong floor = Minimum(liveRevisions[campaignId]);
                ulong recentWindow = RecentWindowFloor(heads[campaignId].Revision,
                    policy.KeepRecentRevisions);
                // The floor is the lowest possibly-deleted revision: it must sit at
                // or below every live reference and below the requested recent
                // window, so a larger window only retains more.
                if (recentWindow < floor) floor = recentWindow;
                // A catalog selection anchor is one more dependency source. The
                // effective floor is the lower of the computed floor and the
                // anchor revision, so the pin can only widen retention.
                if (!exactPins && floorAnchor != null && floorAnchor.CampaignId == campaignId &&
                    floorAnchor.Revision < floor) floor = floorAnchor.Revision;
                // Local anchors and passive-install receipts name exact
                // revisions that must stay reconstructible. They follow the
                // same rule: a pin can only lower the floor.
                for (int p = 0; !exactPins && p < managedDependencies.Count; p++)
                {
                    CheckpointRetentionDependency pin = managedDependencies[p];
                    if (pin.CampaignId == campaignId && pin.Revision < floor)
                        floor = pin.Revision;
                }
                floors.Add(campaignId, floor);
                floorCauses.Add(campaignId, BuildFloorCauses(campaignId, floor,
                    recentWindow, policy.KeepRecentRevisions, liveRevisions[campaignId],
                    exactPins ? null : floorAnchor,
                    exactPins ? new List<CheckpointRetentionDependency>()
                        : managedDependencies));
            }

            var retained = new Dictionary<Guid, int>();
            var deletable = new Dictionary<Guid, int>();
            var unproven = new Dictionary<Guid, int>();
            var scheduled = new Dictionary<Guid, int>();
            for (int i = 0; i < claimableCampaigns.Count; i++)
            {
                Guid campaignId = claimableCampaigns[i];
                retained.Add(campaignId, 0);
                deletable.Add(campaignId, 0);
                unproven.Add(campaignId, 0);
                scheduled.Add(campaignId, 0);
            }

            int inspected = 0;
            int retainedTotal = 0;
            int deletableTotal = 0;
            int unprovenTotal = 0;
            int unreferencedCampaignTotal = 0;

            string committedPath = CheckpointPublicationStore.CommittedDirectoryPath(rootPath);
            string[] committedNames = files.DirectoryExists(committedPath)
                ? files.ListFiles(committedPath)
                : new string[0];
            string[] committedDirectories = files.DirectoryExists(committedPath)
                ? Directory.GetDirectories(committedPath)
                : new string[0];
            if (committedNames.Length + committedDirectories.Length >
                CheckpointRetentionPlan.MaximumInspectedCommittedEntries)
            {
                failure = CheckpointRetentionFailure.EntryLimitReached;
                return false;
            }
            if (committedDirectories.Length != 0)
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            Array.Sort(committedNames, StringComparer.Ordinal);

            var parsed = new List<ParsedContainer>();
            var revisionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < committedNames.Length; i++)
            {
                if (!TryParseCommittedName(committedNames[i], out CampaignRevisionReference reference))
                {
                    // Unknown or malformed names are evidence and stay untouched.
                    unprovenTotal++;
                    continue;
                }
                inspected++;
                if (!heads.ContainsKey(reference.CampaignId))
                {
                    unreferencedCampaignTotal++;
                    continue;
                }
                string key = reference.CampaignId.ToString("N") + ":" +
                    reference.Revision.ToString(CultureInfo.InvariantCulture);
                revisionCounts.TryGetValue(key, out int count);
                revisionCounts[key] = count + 1;
                parsed.Add(new ParsedContainer(reference, committedNames[i], 0));
            }

            // A retry may see a scheduled file that an earlier application of
            // this exact plan already removed. Reserve the bytes it consumed in
            // the original verification pass at its (campaign, revision) position
            // so a later candidate cannot become newly eligible on retry.
            if (missingScheduledCandidates != null)
            {
                for (int i = 0; i < missingScheduledCandidates.Length; i++)
                {
                    CheckpointRetentionPlan.Candidate missing = missingScheduledCandidates[i];
                    if (missing == null || missing.Reference == null ||
                        !heads.ContainsKey(missing.Reference.CampaignId) ||
                        files.FileExists(missing.Path) || files.DirectoryExists(missing.Path))
                        continue;
                    parsed.Add(new ParsedContainer(missing.Reference,
                        Path.GetFileName(missing.Path), missing.ByteLength));
                }
            }
            // Container names carry unpadded revision numbers, so name order is
            // 1, 10, 11, ..., 2. Verify in (campaign, revision) order, oldest
            // first: the byte budget, the verification bound and a retry's reserved
            // slots all follow that one order.
            parsed.Sort(CompareParsedContainers);

            // Bounded verification (zero caps leave it unbounded). A container
            // counts as an attempt when it reaches the history proof, whatever
            // follows, and as provable when its full verification passes. A
            // scheduled container that a retry no longer finds keeps its slot in
            // both counts, so the bound never admits a newer candidate on retry.
            int candidateCap = policy.VerificationCandidateCap;
            int attemptCap = policy.VerificationAttemptCap;
            int verificationAttempts = 0;
            int provableCandidates = 0;
            int unverifiedTotal = 0;

            var candidates = new List<CheckpointRetentionPlan.Candidate>();
            long verifiedCandidateBytes = 0;
            for (int i = 0; i < parsed.Count; i++)
            {
                if (!TryCheckPlanTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                ParsedContainer entry = parsed[i];
                CampaignRevisionReference reference = entry.Reference;
                if (entry.ReservedVerificationBytes > 0)
                {
                    if (entry.ReservedVerificationBytes <=
                        candidateVerificationByteBudget - verifiedCandidateBytes)
                        verifiedCandidateBytes += entry.ReservedVerificationBytes;
                    else
                        verifiedCandidateBytes = candidateVerificationByteBudget;
                    verificationAttempts++;
                    provableCandidates++;
                    continue;
                }
                string key = reference.CampaignId.ToString("N") + ":" +
                    reference.Revision.ToString(CultureInfo.InvariantCulture);
                string path = CheckpointPublicationStore.CommittedPath(rootPath, reference);
                if (revisionCounts[key] != 1)
                {
                    // Two containers claim one revision. Neither is deletable until
                    // an operator resolves the ambiguity.
                    retained[reference.CampaignId]++;
                    unproven[reference.CampaignId]++;
                    retainedTotal++;
                    unprovenTotal++;
                    continue;
                }
                if (reference.Revision >= floors[reference.CampaignId])
                {
                    retained[reference.CampaignId]++;
                    retainedTotal++;
                    continue;
                }
                if (exactPins && exactPinned.Contains(
                        ExactPinKey(reference.CampaignId, reference.Revision)))
                {
                    // A pinned revision below the floor stays, and only that one.
                    retained[reference.CampaignId]++;
                    retainedTotal++;
                    continue;
                }
                if ((candidateCap > 0 && provableCandidates >= candidateCap) ||
                    (attemptCap > 0 && verificationAttempts >= attemptCap))
                {
                    // The bound is used up. Everything below the floor that has not
                    // been verified stays on disk and is counted so the run reports
                    // that work is left. A later run starts again at the oldest
                    // container, so it reaches these only after the older provable
                    // ones are gone; unprovable ones use its attempts again.
                    retained[reference.CampaignId]++;
                    retainedTotal++;
                    unverifiedTotal++;
                    continue;
                }
                verificationAttempts++;
                long candidateLength = FileLength(path);
                CheckpointManifest currentManifest = headManifests[reference.CampaignId];
                if (candidateLength <= 0 ||
                    !TryProveHistoricalMembership(currentManifest, reference, historyStore))
                {
                    retained[reference.CampaignId]++;
                    unproven[reference.CampaignId]++;
                    retainedTotal++;
                    unprovenTotal++;
                    continue;
                }
                if (policy.MaximumRetainedAgeMilliseconds > 0L)
                {
                    // Only a container at least as old as the horizon may be
                    // deleted. An unreadable timestamp is unproven evidence and
                    // keeps the container; a younger container is a policy hold.
                    if (!TryReadLastWriteUtc(path, lastWriteUtc,
                            out DateTime lastWriteUtcValue))
                    {
                        retained[reference.CampaignId]++;
                        unproven[reference.CampaignId]++;
                        retainedTotal++;
                        unprovenTotal++;
                        continue;
                    }
                    long ageTicks = planNowUtc.Ticks - lastWriteUtcValue.Ticks;
                    long horizonTicks = policy.MaximumRetainedAgeMilliseconds *
                        TimeSpan.TicksPerMillisecond;
                    if (ageTicks < horizonTicks)
                    {
                        retained[reference.CampaignId]++;
                        retainedTotal++;
                        continue;
                    }
                }
                if (candidateLength >
                    candidateVerificationByteBudget -
                        verifiedCandidateBytes)
                {
                    // Do not open this container when its full verification would
                    // exceed the remaining plan byte budget.
                    retained[reference.CampaignId]++;
                    unproven[reference.CampaignId]++;
                    retainedTotal++;
                    unprovenTotal++;
                    continue;
                }
                // Charge before reading. A corrupt or non-empty candidate still
                // consumes the bytes spent attempting its full verification.
                verifiedCandidateBytes += candidateLength;
                headGrantLedgers.TryGetValue(reference.CampaignId,
                    out GrantEventLedger candidateHeadLedger);
                if (!TryProveDeletable(rootPath, reference, path, files,
                        policy.AllowsReceiptHistoryPruning, candidateHeadLedger))
                {
                    retained[reference.CampaignId]++;
                    unproven[reference.CampaignId]++;
                    retainedTotal++;
                    unprovenTotal++;
                    continue;
                }
                deletable[reference.CampaignId]++;
                deletableTotal++;
                provableCandidates++;
                candidates.Add(new CheckpointRetentionPlan.Candidate(reference, path,
                    candidateLength));
            }

            candidates.Sort(CompareCandidates);
            int budget = policy.MaximumDeletionsPerRun;
            long byteBudget = policy.MaximumDeletionBytesPerRun;
            long targetFreeBytes = policy.TargetFreeBytes;
            long scheduledBytes = 0L;
            var scheduledList = new List<CheckpointRetentionPlan.Candidate>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (scheduledList.Count >= budget) break;
                if (targetFreeBytes > 0L && availableBytesAtPlan >= 0L &&
                    scheduledBytes >= targetFreeBytes - availableBytesAtPlan)
                {
                    // The requested free-space floor is reached; leave the rest
                    // for a later explicit run.
                    break;
                }
                CheckpointRetentionPlan.Candidate candidate = candidates[i];
                // Oldest-first scheduling: stop at the first candidate whose
                // full file length does not fit the remaining per-run horizon.
                // Later candidates remain deferred for a separate explicit run.
                if (candidate.ByteLength > byteBudget - scheduledBytes) break;
                scheduledList.Add(candidate);
                scheduledBytes += candidate.ByteLength;
                scheduled[candidate.Reference.CampaignId]++;
            }

            var campaignSummaries = new CheckpointRetentionCampaign[claimableCampaigns.Count];
            for (int i = 0; i < claimableCampaigns.Count; i++)
            {
                Guid campaignId = claimableCampaigns[i];
                campaignSummaries[i] = new CheckpointRetentionCampaign(campaignId,
                    heads[campaignId], floors[campaignId], retained[campaignId],
                    deletable[campaignId], scheduled[campaignId], unproven[campaignId],
                    floorCauses[campaignId],
                    headGrantLedgers.TryGetValue(campaignId, out GrantEventLedger summaryLedger)
                        ? summaryLedger : null);
            }

            plan = new CheckpointRetentionPlan(rootPath, files, policy, campaignSummaries,
                scheduledList.ToArray(), candidates.ToArray(), committedNames,
                safetyEvidence.ToArray(), candidateVerificationByteBudget,
                availableBytesAtPlan, policy.TargetFreeBytes,
                inspected, retainedTotal, deletableTotal,
                unprovenTotal, unreferencedCampaignTotal,
                candidates.Count - scheduledList.Count, floorAnchor,
                includeManagedStoreDependencies, managedDependencies.ToArray(),
                planNowUtc, selectionIdentity, orphanAckDirectories.ToArray(),
                unverifiedTotal, leftoverPendingGrants.ToArray());
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static string ExactPinKey(Guid campaignId, ulong revision)
            => campaignId.ToString("N") + ":" +
               revision.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Reads every stored campaign head under the caller's lease. Journal
        /// entries, journal-shaped directories and malformed names are refusal
        /// evidence, never cleanup input. A null evidence list is allowed for a
        /// read-only derivative inventory.
        /// </summary>
        private static bool TryReadHeadsUnderLease(string rootPath,
            ICheckpointPublicationFiles files, List<string> safetyEvidence,
            out Dictionary<Guid, CampaignRevisionReference> heads,
            out CheckpointRetentionFailure failure)
        {
            heads = new Dictionary<Guid, CampaignRevisionReference>();
            failure = CheckpointRetentionFailure.InvalidRoot;
            string headsPath = CheckpointPublicationStore.HeadsPath(rootPath);
            if (!files.DirectoryExists(headsPath))
            {
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            string[] names = files.ListFiles(headsPath);
            string[] directories = Directory.GetDirectories(headsPath);
            if (names.Length + directories.Length > CheckpointRetentionPlan.MaximumInspectableHeads)
            {
                failure = CheckpointRetentionFailure.EntryLimitReached;
                return false;
            }
            bool journalDirectory = false;
            for (int d = 0; d < directories.Length; d++)
            {
                string directoryName = Path.GetFileName(directories[d]);
                journalDirectory |= directoryName.EndsWith(".journal",
                    StringComparison.Ordinal);
            }
            if (directories.Length != 0)
            {
                // A journal-shaped directory is in-flight recovery evidence;
                // any other directory in the heads store is ambiguous.
                failure = journalDirectory
                    ? CheckpointRetentionFailure.JournalInFlight
                    : CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            Array.Sort(names, StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (name.EndsWith(".journal", StringComparison.Ordinal))
                {
                    // In-flight intent is recovery evidence, never a cleanup input.
                    failure = CheckpointRetentionFailure.JournalInFlight;
                    return false;
                }
                if (!name.EndsWith(".head", StringComparison.Ordinal))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                string stem = name.Substring(0, name.Length - ".head".Length);
                if (!Guid.TryParseExact(stem, "N", out Guid campaignId) ||
                    campaignId == Guid.Empty ||
                    !string.Equals(stem, campaignId.ToString("N"), StringComparison.Ordinal))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                if (files.DirectoryExists(CheckpointPublicationStore.JournalPath(
                        rootPath, campaignId)))
                {
                    // A directory in a journal's place is unresolved intent, not a
                    // file the listing above could see.
                    failure = CheckpointRetentionFailure.JournalInFlight;
                    return false;
                }
                CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                    CheckpointPublicationStore.HeadPath(rootPath, campaignId), files,
                    out bool present);
                if (!present || head == null || head.CampaignId != campaignId)
                {
                    failure = CheckpointRetentionFailure.InvalidHead;
                    return false;
                }
                heads.Add(campaignId, head);
                safetyEvidence?.Add("head:" + ReferenceKey(head));
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        /// <summary>
        /// Keeps every revision named by a durable pending grant-append directory.
        /// Those records replay onto the exact head ledger, so deleting that
        /// container would destroy the base the append is proved against. A
        /// pending directory for a campaign with no head points at containers that
        /// are already retained as headless evidence.
        /// </summary>
        private static bool TryAddPendingGrantFloors(string rootPath,
            Dictionary<Guid, CampaignRevisionReference> heads,
            Dictionary<Guid, List<LiveRevisionDependency>> liveRevisions,
            List<string> safetyEvidence,
            List<CheckpointRetentionPlan.LeftoverPendingGrant> leftovers,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.None;
            string grantRoot = Path.Combine(rootPath,
                CampaignGrantAppendStore.ManagedDirectoryName);
            if (File.Exists(grantRoot))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            if (!Directory.Exists(grantRoot)) return true;
            if (!IsSafeManagedDirectory(grantRoot))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }

            string[] campaignDirectories;
            try { campaignDirectories = Directory.GetDirectories(grantRoot); }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
            if (campaignDirectories.Length > CheckpointRetentionPlan.MaximumInspectableHeads)
            {
                failure = CheckpointRetentionFailure.EntryLimitReached;
                return false;
            }
            string[] grantRootFiles = Directory.GetFiles(grantRoot);
            for (int i = 0; i < grantRootFiles.Length; i++)
            {
                if (!IsValidatedDirectoryMarkerForChildren(grantRoot,
                        campaignDirectories, grantRootFiles[i]))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
            }
            Array.Sort(campaignDirectories, StringComparer.Ordinal);
            int inspected = 0;
            int inspectedRecords = 0;
            for (int i = 0; i < campaignDirectories.Length; i++)
            {
                string name = Path.GetFileName(campaignDirectories[i]);
                if (!Guid.TryParseExact(name, "N", out Guid campaignId) ||
                    campaignId == Guid.Empty ||
                    !string.Equals(name, campaignId.ToString("N"), StringComparison.Ordinal) ||
                    !IsSafeManagedDirectory(campaignDirectories[i]))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                if (!heads.ContainsKey(campaignId)) continue;
                string[] headDirectories;
                try { headDirectories = Directory.GetDirectories(campaignDirectories[i]); }
                catch (Exception)
                {
                    failure = CheckpointRetentionFailure.StorageFailure;
                    return false;
                }
                string[] campaignFiles = Directory.GetFiles(campaignDirectories[i]);
                for (int f = 0; f < campaignFiles.Length; f++)
                {
                    if (!IsValidatedDirectoryMarkerForChildren(
                            campaignDirectories[i], headDirectories, campaignFiles[f]))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                }
                if (headDirectories.Length >
                    CheckpointRetentionPlan.MaximumPendingGrantHeadDirectories)
                {
                    failure = CheckpointRetentionFailure.EntryLimitReached;
                    return false;
                }
                for (int h = 0; h < headDirectories.Length; h++)
                {
                    inspected++;
                    if (inspected >
                        CheckpointRetentionPlan.MaximumPendingGrantHeadDirectories)
                    {
                        failure = CheckpointRetentionFailure.EntryLimitReached;
                        return false;
                    }
                    if (!TryParsePendingHeadDirectoryName(
                            Path.GetFileName(headDirectories[h]), out ulong revision,
                            out string manifestHashText) ||
                        !IsSafeManagedDirectory(headDirectories[h]))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    if (Directory.GetDirectories(headDirectories[h]).Length != 0)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    string[] records;
                    try { records = Directory.GetFiles(headDirectories[h]); }
                    catch (Exception)
                    {
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                    if (records.Length >
                            CheckpointRetentionPlan.MaximumPendingGrantRecords - inspectedRecords)
                    {
                        failure = CheckpointRetentionFailure.EntryLimitReached;
                        return false;
                    }
                    inspectedRecords += records.Length;
                    bool hasRecord = false;
                    // A canonical append record, an exact proof file or a scratch sibling of an
                    // append record is handled by the apply step (a scratch file is removed when
                    // that can lose no record, and counted as kept otherwise).
                    bool hasRetirable = false;
                    for (int r = 0; r < records.Length; r++)
                    {
                        string recordName = Path.GetFileName(records[r]);
                        if (!TryClassifyPendingRecordName(recordName,
                                out PendingRecordKind recordKind))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        if (recordKind == PendingRecordKind.DropRetirementWitness ||
                            recordKind == PendingRecordKind.DropRetirementWitnessScratch)
                        {
                            if (!TryGetSafePendingGrantWitnessLength(records[r],
                                    CampaignGrantAppendStore.MaximumDropRetirementWitnessBytes,
                                    out _))
                            {
                                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                return false;
                            }
                            if (recordKind == PendingRecordKind.DropRetirementWitness)
                            {
                                if (!TryReadBoundedPendingGrantWitness(records[r],
                                        CampaignGrantAppendStore.MaximumDropRetirementWitnessBytes,
                                        out byte[] witnessBytes) ||
                                    !CampaignGrantAppendStore.TryValidateDropRetirementWitnessForRetention(
                                        witnessBytes, out CampaignRevisionReference witnessParent) ||
                                    witnessParent == null ||
                                    witnessParent.CampaignId != campaignId ||
                                    witnessParent.Revision != revision ||
                                    !string.Equals(witnessParent.ManifestHashText,
                                        manifestHashText, StringComparison.Ordinal))
                                {
                                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                    return false;
                                }
                                // A canonical witness is durable retirement evidence, so
                                // retain the exact parent until retirement completes.
                                hasRecord = true;
                                hasRetirable = true;
                            }
                        }
                        safetyEvidence.Add("grant:" + campaignId.ToString("N") + ":" +
                            Path.GetFileName(headDirectories[h]) + ":" + recordName);
                        // Any canonical or interrupted .gkpa append may be the
                        // only surviving grant evidence and keeps its exact base.
                        // A retirement witness scratch sibling is validated and
                        // counted, but does not prove custody or pin its parent.
                        if (recordKind == PendingRecordKind.GrantAppend ||
                            recordKind == PendingRecordKind.GrantAppendScratch)
                            hasRecord = true;
                        if (recordKind == PendingRecordKind.GrantAppend ||
                            recordKind == PendingRecordKind.GrantAppendScratch)
                            hasRetirable = true;
                    }
                    // A retired head keeps its empty directories; they name no
                    // obligation and must not hold the floor forever.
                    if (hasRecord) AddLiveRevision(liveRevisions, campaignId, revision,
                        CheckpointRetentionFloorSource.PendingGrant);
                    // The head's own pending directory is live append custody, never a leftover.
                    if (hasRetirable && revision < heads[campaignId].Revision &&
                        CampaignRevisionReference.TryParse(campaignId.ToString("N"), revision,
                            manifestHashText, out CampaignRevisionReference leftoverParent, out _))
                        leftovers.Add(new CheckpointRetentionPlan.LeftoverPendingGrant(
                            leftoverParent));
                }
            }
            return true;
        }

        /// <summary>
        /// Carries fork ancestry from the permanent pre-capture reservation ledger.
        /// A campaign head can advance from Fork to Continue, so its current
        /// manifest alone no longer names the source. Older stores without a
        /// durable origin reservation are walked to their lineage root under a
        /// strict record and byte bound; incomplete evidence refuses cleanup.
        /// </summary>
        private static bool TryAddForkReservationFloors(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            Dictionary<Guid, CheckpointManifest> headManifests,
            Dictionary<Guid, List<LiveRevisionDependency>> liveRevisions,
            List<string> safetyEvidence,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.None;
            if (!CheckpointPublicationReservationStore.TryReadRetentionOrigins(rootPath,
                    files, out Dictionary<Guid, CampaignLineageKind> reservedOrigins,
                    out Dictionary<Guid, CampaignRevisionReference> forkSources,
                    out string[] reservationEvidence, out failure)) return false;
            for (int i = 0; i < reservationEvidence.Length; i++)
                safetyEvidence.Add(reservationEvidence[i]);
            foreach (KeyValuePair<Guid, CampaignRevisionReference> pair in forkSources)
            {
                CampaignRevisionReference source = pair.Value;
                AddLiveRevision(liveRevisions, source.CampaignId, source.Revision,
                    CheckpointRetentionFloorSource.ForkSource, source.CampaignIdText);
            }

            List<Guid> campaigns = new List<Guid>(heads.Keys);
            campaigns.Sort(CompareCampaignIds);
            for (int i = 0; i < campaigns.Count; i++)
            {
                Guid campaignId = campaigns[i];
                CheckpointManifest current = headManifests[campaignId];
                CampaignLineageKind currentKind = current.Lineage.Kind;
                if (reservedOrigins.TryGetValue(campaignId, out CampaignLineageKind reservedKind))
                {
                    if (current.Lineage.Revision == 1UL && currentKind != reservedKind)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    continue;
                }

                if (currentKind == CampaignLineageKind.NewCampaign ||
                    currentKind == CampaignLineageKind.Fork) continue;

                // A legacy or imported campaign has no reservation that proves
                // whether an older Fork origin was since advanced to Continue.
                if (!TryFindCampaignOriginUnderLease(rootPath, files, campaignId,
                        heads[campaignId], current, liveRevisions, safetyEvidence,
                        out failure)) return false;
            }
            return true;
        }

        private static bool TryFindCampaignOriginUnderLease(string rootPath,
            ICheckpointPublicationFiles files, Guid campaignId,
            CampaignRevisionReference head, CheckpointManifest current,
            Dictionary<Guid, List<LiveRevisionDependency>> liveRevisions,
            List<string> safetyEvidence,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            int walked = 1;
            long bytes = 0;
            CampaignRevisionReference reference = head;
            CheckpointManifest manifest = current;
            while (manifest != null)
            {
                // Without a durable origin reservation, every visited container
                // is part of the proof that this Continue chain reaches its
                // original NewCampaign or Fork manifest. Keep that proof chain
                // intact so a later cleanup can repeat the same bounded walk.
                AddLiveRevision(liveRevisions, campaignId, reference.Revision,
                    CheckpointRetentionFloorSource.AncestryProof);
                CampaignLineage lineage = manifest.Lineage;
                if (lineage == null || lineage.CampaignId != campaignId ||
                    lineage.Revision != reference.Revision) return false;
                CampaignRevisionReference parent = lineage.Parent;
                if (lineage.Kind == CampaignLineageKind.NewCampaign)
                    return parent == null && lineage.Revision == 1UL;
                if (lineage.Kind == CampaignLineageKind.Fork)
                {
                    if (parent == null || parent.CampaignId == campaignId) return false;
                    AddLiveRevision(liveRevisions, parent.CampaignId, parent.Revision,
                        CheckpointRetentionFloorSource.ForkSource, parent.CampaignIdText);
                    safetyEvidence.Add("origin-fork:" + campaignId.ToString("N") + ":" +
                        ReferenceKey(parent));
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                if (lineage.Kind != CampaignLineageKind.Continue || parent == null ||
                    parent.CampaignId != campaignId || lineage.Revision <= 1UL ||
                    parent.Revision != lineage.Revision - 1UL ||
                    walked >= CheckpointRetentionPlan.MaximumForkOriginWalkRecords)
                    return false;

                long parentLength = FileLength(
                    CheckpointPublicationStore.CommittedPath(rootPath, parent));
                if (parentLength <= 0 || parentLength >
                    CheckpointRetentionPlan.MaximumForkOriginWalkBytes - bytes) return false;
                bytes += parentLength;
                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(rootPath,
                        parent, files, out CheckpointStagedCandidate verified))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                using (verified)
                {
                    manifest = verified.Manifest;
                    reference = parent;
                    if (manifest == null || manifest.Lineage == null ||
                        manifest.Lineage.CampaignId != campaignId ||
                        manifest.Lineage.Revision != parent.Revision)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                }
                walked++;
            }
            return false;
        }

        private static bool TryProveHistoricalMembership(CheckpointManifest currentManifest,
            CampaignRevisionReference reference, CheckpointHistoryStore historyStore)
        {
            if (currentManifest == null || !currentManifest.HasHistory ||
                currentManifest.HistoryStartRevision != 1UL || historyStore == null ||
                reference == null || reference.CampaignId != currentManifest.Lineage.CampaignId ||
                reference.Revision < currentManifest.HistoryStartRevision ||
                reference.Revision >= currentManifest.Lineage.Revision) return false;
            return CheckpointHistory.TryCreateMembershipProof(currentManifest, reference,
                    historyStore, out CheckpointHistoryMembershipProof proof, out _) &&
                CheckpointHistory.TryVerifyMembership(currentManifest, proof,
                    out VerifiedCheckpointAncestry ancestry, out _) && ancestry != null;
        }

        private enum PendingRecordKind
        {
            GrantAppend,
            GrantAppendScratch,
            DropRetirementWitness,
            DropRetirementWitnessScratch
        }

        private static bool IsSafePendingGrantWitnessFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryGetSafePendingGrantWitnessLength(string path,
            int maximumBytes, out long length)
        {
            length = 0;
            if (!IsSafePendingGrantWitnessFile(path)) return false;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return false;
                length = info.Length;
                return length >= 0 && length <= maximumBytes &&
                    IsSafePendingGrantWitnessFile(path);
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadBoundedPendingGrantWitness(string path,
            int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (!TryGetSafePendingGrantWitnessLength(path, maximumBytes, out long length) ||
                length <= 0) return false;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != length || stream.Length > maximumBytes) return false;
                    var buffer = new byte[(int)length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1 ||
                        !IsSafePendingGrantWitnessFile(path)) return false;
                    bytes = buffer;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool TryClassifyPendingRecordName(string name,
            out PendingRecordKind recordKind)
        {
            recordKind = default(PendingRecordKind);
            const string suffix = ".gkpa";
            const string temporaryMarker = ".tmp-";
            const string reaffirmMarker = ".reaffirm-";
            const int recordNameBytes = 8 + 1 + 32 + 5;
            if (string.IsNullOrEmpty(name)) return false;
            const string witnessName = CampaignGrantAppendStore.DropRetirementWitnessFileName;
            if (string.Equals(name, witnessName, StringComparison.Ordinal))
            {
                recordKind = PendingRecordKind.DropRetirementWitness;
                return true;
            }
            const string witnessTemporaryName =
                CampaignGrantAppendStore.DropRetirementWitnessFileName +
                ".tmp-00000000000000000000000000000000";
            if (string.Equals(name, witnessTemporaryName, StringComparison.Ordinal))
            {
                recordKind = PendingRecordKind.DropRetirementWitnessScratch;
                return true;
            }
            string witnessReaffirmPrefix = witnessName + ".reaffirm-";
            if (name.StartsWith(witnessReaffirmPrefix, StringComparison.Ordinal) &&
                name.Length == witnessReaffirmPrefix.Length + 32 &&
                IsLowerHex(name, witnessReaffirmPrefix.Length, 32))
            {
                recordKind = PendingRecordKind.DropRetirementWitnessScratch;
                return true;
            }
            if (name.Length == recordNameBytes)
            {
                if (!name.EndsWith(suffix, StringComparison.Ordinal) || name[8] != '_')
                    return false;
                if (!IsLowerHex(name, 9, 32) || !IsDecimalDigits(name, 0, 8)) return false;
                recordKind = PendingRecordKind.GrantAppend;
                return true;
            }
            int markerLength = -1;
            if (name.Length == recordNameBytes + temporaryMarker.Length + 32 &&
                string.Equals(name.Substring(recordNameBytes, temporaryMarker.Length),
                    temporaryMarker, StringComparison.Ordinal))
                markerLength = temporaryMarker.Length;
            else if (name.Length == recordNameBytes + reaffirmMarker.Length + 32 &&
                string.Equals(name.Substring(recordNameBytes, reaffirmMarker.Length),
                    reaffirmMarker, StringComparison.Ordinal))
                markerLength = reaffirmMarker.Length;
            if (markerLength >= 0)
            {
                if (!IsLowerHex(name, recordNameBytes + markerLength, 32))
                    return false;
                string prefix = name.Substring(0, recordNameBytes);
                if (!TryClassifyPendingRecordName(prefix, out _)) return false;
                recordKind = PendingRecordKind.GrantAppendScratch;
                return true;
            }
            return false;
        }

        private static bool IsLowerHex(string text, int offset, int length)
        {
            for (int i = offset; i < offset + length; i++)
            {
                char c = text[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static bool IsDecimalDigits(string text, int offset, int length)
        {
            for (int i = offset; i < offset + length; i++)
                if (text[i] < '0' || text[i] > '9') return false;
            return true;
        }

        private static bool TryParsePendingHeadDirectoryName(string name,
            out ulong revision, out string manifestHashText)
        {
            revision = 0;
            manifestHashText = null;
            if (string.IsNullOrEmpty(name)) return false;
            int separator = name.IndexOf('_');
            if (separator <= 0 || name.Length != separator + 1 + 64) return false;
            string revisionText = name.Substring(0, separator);
            for (int i = 0; i < revisionText.Length; i++)
                if (revisionText[i] < '0' || revisionText[i] > '9') return false;
            if (!ulong.TryParse(revisionText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out revision) || revision == 0 ||
                !string.Equals(revisionText,
                    revision.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            for (int i = separator + 1; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            manifestHashText = name.Substring(separator + 1);
            return true;
        }

        private static bool IsSafeManagedDirectory(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != FileAttributes.Directory ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                return CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsValidatedDirectoryMarkerForChildren(string parentPath,
            string[] childDirectories, string entryPath)
        {
            if (childDirectories == null || string.IsNullOrEmpty(entryPath)) return false;
            string entryName = Path.GetFileName(entryPath);
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            for (int i = 0; i < childDirectories.Length; i++)
            {
                string child = childDirectories[i];
                string expectedName = ".checkpoint-durable-" + Path.GetFileName(child) + ".v1";
                if (!string.Equals(entryName, expectedName, comparison)) continue;
                string expectedParent = Path.GetFullPath(Path.GetDirectoryName(child));
                if (!string.Equals(Path.GetFullPath(parentPath), expectedParent, comparison))
                    return false;
                return CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                    child, entryPath);
            }
            return false;
        }

        /// <summary>
        /// An elapsed source that reads zero now: the same source measured from this
        /// moment. Null stays null (a limit with no clock refuses, as before). If the
        /// source cannot be read, it is returned unchanged.
        /// </summary>
        internal static Func<long> RebaseElapsed(Func<long> source)
        {
            if (source == null) return null;
            long start;
            try { start = source(); }
            catch (Exception) { return source; }
            return () => source() - start;
        }

        private static bool TryRevalidatePlanEvidence(CheckpointRetentionPlan plan,
            string rootPath, ICheckpointPublicationFiles files,
            Func<long> elapsedMilliseconds,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.PlanStale;
            var missingScheduled = new List<CheckpointRetentionPlan.Candidate>();
            CheckpointRetentionPlan.Candidate[] scheduled = plan.ScheduledDeletions;
            for (int i = 0; i < scheduled.Length; i++)
            {
                if (!TryCheckPlanTime(plan.Policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                CheckpointRetentionPlan.Candidate candidate = scheduled[i];
                if (!files.FileExists(candidate.Path) &&
                    !files.DirectoryExists(candidate.Path))
                    missingScheduled.Add(candidate);
            }
            if (!CheckpointPublicationStore.TryValidateManagedDirectories(rootPath) ||
                !TryPlanUnderLease(rootPath, plan.Policy, files,
                    plan.CandidateVerificationByteBudget,
                    plan.AvailableBytesAtPlan,
                    elapsedMilliseconds,
                    missingScheduled.ToArray(),
                    plan.FloorAnchor, plan.IncludeManagedStoreDependencies,
                    plan.NowUtcAtPlan, null, plan.SelectionIdentity,
                    out CheckpointRetentionPlan current, out failure))
            {
                if (failure == CheckpointRetentionFailure.None)
                    failure = CheckpointRetentionFailure.PlanStale;
                return false;
            }
            if (!SameCampaignDependencies(plan, current) ||
                !SameManagedDependencies(plan, current) ||
                !SameStringArray(plan.SafetyEvidence, current.SafetyEvidence) ||
                !SameCommittedEntriesAfterScheduledRemovals(plan, current, files) ||
                !SameDeletableCandidatesAfterScheduledRemovals(plan, current, files))
            {
                failure = CheckpointRetentionFailure.PlanStale;
                return false;
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool SameCampaignDependencies(CheckpointRetentionPlan planned,
            CheckpointRetentionPlan current)
        {
            if (planned.CampaignCount != current.CampaignCount) return false;
            for (int i = 0; i < planned.CampaignCount; i++)
            {
                CheckpointRetentionCampaign before = planned.GetCampaign(i);
                CheckpointRetentionCampaign after = current.GetCampaign(i);
                if (before.CampaignId != after.CampaignId ||
                    !before.Head.Equals(after.Head) ||
                    before.RetainedFloor != after.RetainedFloor) return false;
            }
            return true;
        }

        /// <summary>
        /// Order-insensitive comparison of the managed store-local artifacts that
        /// pinned revisions. Directory enumeration order is not part of the
        /// evidence; the exact kind, campaign, revision and hash are.
        /// </summary>
        private static bool SameManagedDependencies(CheckpointRetentionPlan planned,
            CheckpointRetentionPlan current)
        {
            if (planned.ManagedDependencyCount != current.ManagedDependencyCount)
                return false;
            var expected = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < planned.ManagedDependencyCount; i++)
                expected.Add(ManagedDependencyKey(planned.GetManagedDependency(i)));
            for (int i = 0; i < current.ManagedDependencyCount; i++)
                if (!expected.Remove(ManagedDependencyKey(
                        current.GetManagedDependency(i)))) return false;
            return expected.Count == 0;
        }

        private static string ManagedDependencyKey(CheckpointRetentionDependency dependency)
            => ((int)dependency.Kind).ToString(CultureInfo.InvariantCulture) + ":" +
                dependency.CampaignIdText + ":" +
                dependency.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                dependency.ManifestHashText;

        private static bool SameCommittedEntriesAfterScheduledRemovals(
            CheckpointRetentionPlan planned, CheckpointRetentionPlan current,
            ICheckpointPublicationFiles files)
        {
            var expected = new HashSet<string>(planned.CommittedEntryNames,
                StringComparer.Ordinal);
            CheckpointRetentionPlan.Candidate[] scheduled = planned.ScheduledDeletions;
            for (int i = 0; i < scheduled.Length; i++)
            {
                CheckpointRetentionPlan.Candidate candidate = scheduled[i];
                if (files.FileExists(candidate.Path)) continue;
                if (files.DirectoryExists(candidate.Path) ||
                    !expected.Remove(Path.GetFileName(candidate.Path))) return false;
            }
            string[] actual = current.CommittedEntryNames;
            if (expected.Count != actual.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (!expected.Contains(actual[i])) return false;
            return true;
        }

        private static bool SameDeletableCandidatesAfterScheduledRemovals(
            CheckpointRetentionPlan planned, CheckpointRetentionPlan current,
            ICheckpointPublicationFiles files)
        {
            var scheduledPaths = new HashSet<string>(StringComparer.Ordinal);
            CheckpointRetentionPlan.Candidate[] scheduled = planned.ScheduledDeletions;
            for (int i = 0; i < scheduled.Length; i++) scheduledPaths.Add(scheduled[i].Path);

            var expected = new List<CheckpointRetentionPlan.Candidate>();
            CheckpointRetentionPlan.Candidate[] original = planned.DeletableCandidates;
            for (int i = 0; i < original.Length; i++)
            {
                CheckpointRetentionPlan.Candidate candidate = original[i];
                if (files.FileExists(candidate.Path))
                {
                    expected.Add(candidate);
                    continue;
                }
                if (files.DirectoryExists(candidate.Path) || !scheduledPaths.Contains(candidate.Path))
                    return false;
            }

            CheckpointRetentionPlan.Candidate[] refreshed = current.DeletableCandidates;
            if (expected.Count != refreshed.Length) return false;
            for (int i = 0; i < expected.Count; i++)
                if (!SameCandidate(expected[i], refreshed[i])) return false;
            return true;
        }

        private static bool SameCandidate(CheckpointRetentionPlan.Candidate left,
            CheckpointRetentionPlan.Candidate right)
            => left.Reference.Equals(right.Reference) &&
                string.Equals(left.Path, right.Path, StringComparison.Ordinal) &&
                left.ByteLength == right.ByteLength;

        private static bool SameStringArray(string[] left, string[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool TryRevalidateCandidate(string rootPath, CheckpointRetentionPlan plan,
            CheckpointRetentionPlan.Candidate candidate, ICheckpointPublicationFiles files,
            out bool present, out CheckpointRetentionFailure failure)
        {
            present = false;
            failure = CheckpointRetentionFailure.PlanStale;
            CampaignRevisionReference reference = candidate.Reference;
            if (reference == null) return false;
            CheckpointRetentionCampaign campaign = TryFindCampaign(plan, reference.CampaignId);
            if (campaign == null || reference.Revision >= campaign.RetainedFloor) return false;
            string expectedPath = CheckpointPublicationStore.CommittedPath(rootPath, reference);
            if (!string.Equals(expectedPath, candidate.Path, StringComparison.Ordinal)) return false;
            if (files.DirectoryExists(candidate.Path)) return false;
            if (!files.FileExists(candidate.Path))
            {
                // Already removed by an interrupted apply of this same plan.
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            if (!TryProveDeletable(rootPath, reference, candidate.Path, files,
                    plan.Policy.AllowsReceiptHistoryPruning, campaign.HeadGrantLedger))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            present = true;
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static CheckpointRetentionCampaign TryFindCampaign(CheckpointRetentionPlan plan,
            Guid campaignId)
        {
            for (int i = 0; i < plan.CampaignCount; i++)
            {
                CheckpointRetentionCampaign campaign = plan.GetCampaign(i);
                if (campaign.CampaignId == campaignId) return campaign;
            }
            return null;
        }

        /// <summary>
        /// Opens exact verified custody of one stored container and proves that its
        /// obligations component is present, decodable, holds no grant record the head
        /// lacks, and holds no artifact, escrow or retired projection. Anything else (a
        /// missing file, tampered bytes, an unknown payload shape, an artifact, escrow or
        /// retired projection) is evidence this cleanup will not delete. Grant events are
        /// the one record the proof can clear: an empty ledger always, a non-empty one
        /// only when it is an exact in-order prefix of <paramref name="headGrantLedger"/>,
        /// the ledger of the same campaign's current head (null means unknown, which keeps
        /// the container). Craft custody and the campaign records sections of newer
        /// bundles are not compared: every checkpoint carries their current state, no
        /// reader takes them from a non-head revision, and a finished row leaves the head
        /// on purpose.
        /// </summary>
        private static bool TryProveDeletable(string rootPath, CampaignRevisionReference reference,
            string path, ICheckpointPublicationFiles files, bool allowReceiptHistoryPruning,
            GrantEventLedger headGrantLedger)
        {
            if (!string.Equals(CheckpointPublicationStore.CommittedPath(rootPath, reference),
                    path, StringComparison.Ordinal)) return false;
            if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(rootPath,
                    reference, files, out CheckpointStagedCandidate verified)) return false;
            try
            {
                if (verified.Manifest == null ||
                    !verified.Reference.Equals(reference) ||
                    !string.Equals(verified.Reference.CampaignIdText,
                        reference.CampaignIdText, StringComparison.Ordinal)) return false;
                CheckpointManifest manifest = verified.Manifest;
                if (manifest.Lineage == null ||
                    manifest.Lineage.CampaignId != reference.CampaignId ||
                    manifest.Lineage.Revision != reference.Revision) return false;
                if (manifest.GetComponent(3) == null) return false;
                if (!TryReadComponentBytes(verified, manifest.GetComponent(3),
                        (int)CheckpointManifest.MaxGrantLedgerBytes, out byte[] bytes)) return false;
                if (!CampaignObligationsCodec.TryDecode(bytes,
                        out CampaignObligationsBundle obligations, out _) ||
                    obligations == null ||
                    obligations.CampaignId != reference.CampaignId) return false;
                if (!IsExactGrantPrefix(obligations.GrantEvents, headGrantLedger,
                        reference.CampaignId) ||
                    obligations.ArtifactCustody.ArtifactCount != 0 ||
                    obligations.ArtifactCustody.TurnInEscrowCount != 0 ||
                    obligations.ArtifactCustody.RetiredProjectionCount != 0) return false;

                if (manifest.GetComponent(4) == null) return false;
                if (!TryReadComponentBytes(verified, manifest.GetComponent(4),
                        (int)CheckpointManifest.MaxMutationReceiptsBytes,
                        out byte[] receiptBytes)) return false;
                if (!MutationReceiptsCodec.TryDecode(receiptBytes,
                        out MutationReceipts receipts, out _) ||
                    receipts == null ||
                    receipts.EncodingVersion != manifest.MutationReceipts.FormatVersion ||
                    !receipts.TryValidateOuterLineage(manifest.Lineage, out _) ||
                    receipts.CampaignId != reference.CampaignId ||
                    receipts.OuterRevision != reference.Revision ||
                    receipts.Journal == null ||
                    receipts.TerminalReceipts == null ||
                    receipts.SupersededIntentCount != 0) return false;
                if (receipts.Journal.Count == 0)
                    return receipts.TerminalReceipts.Count == 0;
                if (!allowReceiptHistoryPruning ||
                    receipts.Mode != MutationReceiptsMode.ClosedInterval ||
                    receipts.TerminalReceipts.Count != receipts.Journal.Count ||
                    !receipts.TerminalReceipts.TryValidateIntentBindings(
                        receipts.Journal, out _)) return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                try { verified.Dispose(); }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// Decodes the grant event ledger of a campaign's current head from the verified
        /// head snapshot the planner already holds under the store lease. Returns null for
        /// anything but a complete, canonical ledger of exactly this campaign: a missing or
        /// oversized component, a format the manifest does not declare as the obligations
        /// version, a decode failure, a bundle or ledger of another campaign, or any
        /// exception. Null means "unknown" and keeps every container that holds grants.
        /// </summary>
        private static GrantEventLedger TryReadHeadGrantLedger(CheckpointCommittedSnapshot snapshot,
            CheckpointManifest manifest, Guid campaignId)
        {
            try
            {
                if (snapshot == null || manifest == null || campaignId == Guid.Empty)
                    return null;
                CheckpointComponentReference component = manifest.GetComponent(3);
                if (component == null || manifest.GrantLedger == null ||
                    manifest.GrantLedger.FormatVersion != CampaignObligationsCodec.Version)
                    return null;
                if (!TryReadComponentBytes(snapshot.OpenComponentRead, component,
                        (int)CheckpointManifest.MaxGrantLedgerBytes, out byte[] bytes))
                    return null;
                if (!CampaignObligationsCodec.TryDecode(bytes,
                        out CampaignObligationsBundle bundle, out _) ||
                    bundle == null || bundle.CampaignId != campaignId ||
                    bundle.GrantEvents == null || bundle.GrantEvents.CampaignId != campaignId)
                    return null;
                return bundle.GrantEvents;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// True when every grant record of <paramref name="candidate"/> is provably also
        /// in <paramref name="head"/>: the candidate is empty (the explicit primitive's
        /// rule), or the head ledger is known, both ledgers belong to
        /// <paramref name="campaignId"/>, the candidate is no longer than the head, and
        /// at every position the origin campaign, event id, ordinal and 32-byte event
        /// digest are equal. The digest commits to the producer, occurrence, adapter and
        /// reward bytes. Counts alone never prove anything; any doubt is false.
        /// </summary>
        private static bool IsExactGrantPrefix(GrantEventLedger candidate,
            GrantEventLedger head, Guid campaignId)
        {
            if (candidate == null) return false;
            if (candidate.Count == 0) return true;
            try
            {
                if (head == null || campaignId == Guid.Empty ||
                    candidate.CampaignId != campaignId || head.CampaignId != campaignId ||
                    candidate.Count > GrantEventLedger.MaximumEvents ||
                    head.Count > GrantEventLedger.MaximumEvents ||
                    candidate.Count > head.Count) return false;
                for (int i = 0; i < candidate.Count; i++)
                {
                    GrantEventRecord own = candidate.GetEvent(i);
                    GrantEventRecord newest = head.GetEvent(i);
                    if (own == null || newest == null ||
                        own.OriginCampaignId != newest.OriginCampaignId ||
                        own.EventId != newest.EventId ||
                        own.Ordinal != newest.Ordinal) return false;
                    byte[] ownDigest = own.GetEventDigest();
                    byte[] newestDigest = newest.GetEventDigest();
                    if (ownDigest == null || newestDigest == null ||
                        ownDigest.Length != 32 || newestDigest.Length != 32 ||
                        !DurableOperationEncoding.BytesEqual(ownDigest, newestDigest))
                        return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadComponentBytes(CheckpointStagedCandidate candidate,
            CheckpointComponentReference component, int maximum, out byte[] bytes)
        {
            bytes = null;
            if (candidate == null) return false;
            return TryReadComponentBytes(candidate.OpenComponentRead, component, maximum,
                out bytes);
        }

        /// <summary>
        /// Reads one exact component whole through a verified stream factory (a staged
        /// candidate's or a committed snapshot's <c>OpenComponentRead</c>), bounded by the
        /// declared blob length and <paramref name="maximum"/>. Anything short, long,
        /// writable or thrown is a failed read.
        /// </summary>
        private static bool TryReadComponentBytes(
            Func<CheckpointComponentReference, Stream> open,
            CheckpointComponentReference component, int maximum, out byte[] bytes)
        {
            bytes = null;
            if (open == null || component == null || component.Blob == null ||
                component.Blob.ByteLength == 0 ||
                component.Blob.ByteLength > (ulong)maximum) return false;
            int length = checked((int)component.Blob.ByteLength);
            try
            {
                using (Stream stream = open(component))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var buffer = new byte[length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = buffer;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        /// <summary>
        /// Collects the per-revision dependencies that live beside a managed
        /// store's committed containers while the store lease is held. A local
        /// genesis/fork anchor sidecar pins the container it names, a
        /// passive-install receipt pins the exact revision it records, and a
        /// replica-ACK commit directory pins the revision whose digest its
        /// evidence names. Every
        /// entry in these dependency directories must have a canonical name; a
        /// malformed, dangling or beyond-head entry refuses the plan instead of
        /// being ignored. These three scans share one entry allowance for the
        /// whole selected-store plan, so nested directories cannot multiply the
        /// work bound.
        /// </summary>
        private static bool TryCheckManagedDependencyTime(
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            if (TryCheckPlanTime(policy, elapsedMilliseconds)) return true;
            failure = CheckpointRetentionFailure.BudgetExceeded;
            return false;
        }

        private static bool TryConsumeManagedDependencyEntries(int count,
            ref int remainingEntries)
        {
            if (count < 0 || count > remainingEntries) return false;
            remainingEntries -= count;
            return true;
        }

        private static bool TryReadManagedStoreDependencyPins(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            List<CheckpointRetentionDependency> pins, List<string> safetyEvidence,
            List<string> orphanAckDirectories,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            // Pass the remaining allowance through every managed dependency
            // namespace; nested receipt and ACK directories do not reset it.
            int remainingEntries = CheckpointRetentionPlan.MaximumManagedDependencyEntries;
            try
            {
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string committedPath = CheckpointPublicationStore.CommittedDirectoryPath(rootPath);
                bool hasCommittedDirectory = files.DirectoryExists(committedPath);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string[] names = hasCommittedDirectory
                    ? files.ListFiles(committedPath)
                    : new string[0];
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (names == null || !TryConsumeManagedDependencyEntries(names.Length,
                        ref remainingEntries)) return false;
                for (int i = 0; i < names.Length; i++)
                {
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    string name = names[i];
                    if (!name.EndsWith(".local-anchor", StringComparison.Ordinal)) continue;
                    string containerName = name.Substring(0,
                        name.Length - ".local-anchor".Length);
                    if (!TryParseCommittedName(containerName,
                            out CampaignRevisionReference reference)) return false;
                    string anchorPath = Path.Combine(committedPath, name);
                    string containerPath = Path.Combine(committedPath, containerName);
                    bool validAnchor = TryValidateDerivativeFile(files, anchorPath) &&
                        TryValidateDerivativeFile(files, containerPath);
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    if (!validAnchor) return false;
                    if (!heads.TryGetValue(reference.CampaignId, out var head) ||
                        reference.Revision > head.Revision) return false;
                    pins.Add(new CheckpointRetentionDependency(
                        CheckpointRetentionDependencyKind.LocalAnchor, reference));
                    safetyEvidence.Add("local-anchor:" + reference.CampaignIdText + ":" +
                        reference.Revision.ToString(CultureInfo.InvariantCulture));
                }
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!TryReadReplicaReceiptPins(rootPath, files, heads, policy,
                        elapsedMilliseconds, ref remainingEntries, pins, safetyEvidence,
                        out failure) ||
                    !(policy.ExactPins
                        ? TryReadReplicaAckPinsByPeer(rootPath, files, heads, policy,
                            elapsedMilliseconds, ref remainingEntries, pins,
                            safetyEvidence, orphanAckDirectories, out failure)
                        : TryReadReplicaAckPins(rootPath, files, heads, policy,
                            elapsedMilliseconds, ref remainingEntries, pins,
                            safetyEvidence, out failure)) ||
                    !TryReadNativeMaterializationIntentPins(rootPath, files, heads,
                        policy, elapsedMilliseconds, ref remainingEntries, pins,
                        safetyEvidence, out failure)) return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                if (TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out CheckpointRetentionFailure timeFailure))
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                else
                    failure = timeFailure;
                return false;
            }
        }

        private static bool TryReadReplicaReceiptPins(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            ref int remainingEntries,
            List<CheckpointRetentionDependency> pins, List<string> safetyEvidence,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                string recordsRoot = Path.Combine(rootPath, ".replica-installs");
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                bool isFile = files.FileExists(recordsRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (isFile) return false;
                bool exists = files.DirectoryExists(recordsRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!exists)
                {
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                bool safe = IsSafeManagedDirectory(recordsRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!safe) return false;
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string[] campaignDirectories = Directory.GetDirectories(recordsRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string[] entries = Directory.GetFileSystemEntries(recordsRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!TryConsumeManagedDependencyEntries(entries.Length,
                        ref remainingEntries)) return false;
                for (int e = 0; e < entries.Length; e++)
                {
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    string entry = entries[e];
                    string entryName = Path.GetFileName(entry);
                    bool isDirectory = Directory.Exists(entry);
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    if (isDirectory)
                    {
                        if (!Guid.TryParseExact(entryName, "N", out Guid campaignId) ||
                            campaignId == Guid.Empty ||
                            !string.Equals(entryName, campaignId.ToString("N"),
                                StringComparison.Ordinal)) return false;
                        bool safeEntry = IsSafeManagedDirectory(entry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        if (!safeEntry) return false;
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        string[] recordNames = files.ListFiles(entry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        if (recordNames == null ||
                            recordNames.Length > remainingEntries) return false;
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        string[] recordEntries = Directory.GetFileSystemEntries(entry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        if (recordEntries.Length > remainingEntries ||
                            recordEntries.Length != recordNames.Length) return false;
                        remainingEntries -= recordEntries.Length;
                        var listedRecordNames = new HashSet<string>(StringComparer.Ordinal);
                        for (int r = 0; r < recordNames.Length; r++)
                        {
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (string.IsNullOrEmpty(recordNames[r]) ||
                                !listedRecordNames.Add(Path.GetFileName(recordNames[r])))
                                return false;
                        }
                        for (int r = 0; r < recordEntries.Length; r++)
                        {
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            string recordEntry = recordEntries[r];
                            string recordName = Path.GetFileName(recordEntry);
                            bool isNestedDirectory = Directory.Exists(recordEntry);
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (isNestedDirectory ||
                                !listedRecordNames.Remove(recordName)) return false;
                        }
                        if (listedRecordNames.Count != 0) return false;
                        for (int r = 0; r < recordNames.Length; r++)
                        {
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (!TryParseInstallRecordName(entryName, recordNames[r],
                                    out CampaignRevisionReference reference)) return false;
                            string recordPath = Path.Combine(entry, recordNames[r]);
                            string containerPath = CheckpointPublicationStore
                                .CommittedPath(rootPath, reference);
                            bool validFiles = TryValidateDerivativeFile(files, recordPath) &&
                                TryValidateDerivativeFile(files, containerPath);
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (!validFiles ||
                                !heads.TryGetValue(reference.CampaignId, out var head) ||
                                reference.Revision > head.Revision) return false;
                            pins.Add(new CheckpointRetentionDependency(
                                CheckpointRetentionDependencyKind.InstallReceipt,
                                reference));
                            safetyEvidence.Add("replica-receipt:" +
                                reference.CampaignIdText + ":" +
                                reference.Revision.ToString(
                                    CultureInfo.InvariantCulture) + ":" +
                                reference.ManifestHashText);
                        }
                        continue;
                    }
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    bool marker = CheckpointRetention.IsValidatedDirectoryMarkerForChildren(
                        recordsRoot, campaignDirectories, entry);
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    if (!marker) return false;
                }
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                if (TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out CheckpointRetentionFailure timeFailure))
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                else
                    failure = timeFailure;
                return false;
            }
        }

        private static bool TryReadNativeMaterializationIntentPins(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            ref int remainingEntries,
            List<CheckpointRetentionDependency> pins, List<string> safetyEvidence,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                    out failure)) return false;
            if (!CheckpointNativeMaterializationIntentCodec.TryListUnderLease(rootPath,
                    files, out CheckpointNativeMaterializationIntent[] intents) ||
                intents == null || intents.Length > remainingEntries) return false;
            remainingEntries -= intents.Length;
            if (intents.Length == 0)
            {
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out string catalogRoot, out Guid storeId)) return false;

            foreach (CheckpointNativeMaterializationIntent intent in intents)
            {
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (intent == null || intent.StoreId != storeId ||
                    !SameRetentionPath(intent.CatalogRoot, catalogRoot) ||
                    !SameRetentionPath(intent.StoreRoot, rootPath)) return false;

                CampaignRevisionReference pin;
                if (intent.Kind == CheckpointMaterializationIntentKind.Continue)
                {
                    if (!heads.TryGetValue(intent.TargetHead.CampaignId,
                            out CampaignRevisionReference current) || current == null ||
                        !current.Equals(intent.TargetHead) &&
                            !current.Equals(intent.ParentHead)) return false;
                    pin = current.Equals(intent.TargetHead)
                        ? intent.TargetHead : intent.ParentHead;
                }
                else if (intent.Kind == CheckpointMaterializationIntentKind.Fork)
                {
                    if (!heads.TryGetValue(intent.ParentHead.CampaignId,
                            out CampaignRevisionReference source) || source == null ||
                        source.Revision < intent.ParentHead.Revision ||
                        source.Revision == intent.ParentHead.Revision &&
                            !source.Equals(intent.ParentHead) ||
                        !CheckpointPublicationStore.TryVerifyHistoricalForkParentUnderLease(
                            rootPath, intent.ParentHead, files) ||
                        !CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                            rootPath, intent.ParentHead, files,
                            out CheckpointStagedCandidate parentContainer)) return false;
                    using (parentContainer)
                    {
                        CampaignLineage parentLineage = parentContainer.Manifest?.Lineage;
                        if (parentLineage == null || parentLineage.CampaignId !=
                                intent.ParentHead.CampaignId ||
                            parentLineage.Revision != intent.ParentHead.Revision ||
                            !parentContainer.Reference.Equals(intent.ParentHead)) return false;
                    }

                    // A pending fork depends on both the new campaign head and
                    // the exact source checkpoint recorded by its immutable
                    // lineage. The latter remains a retention dependency even
                    // after the source campaign has continued to a newer head.
                    pins.Add(new CheckpointRetentionDependency(
                        CheckpointRetentionDependencyKind.NativeMaterializationIntent,
                        intent.ParentHead));
                    safetyEvidence.Add("native-materialization-intent:" +
                        intent.OperationId.ToString("N") + ":" +
                        intent.ParentHead.CampaignIdText + ":" +
                        intent.ParentHead.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                        intent.ParentHead.ManifestHashText);

                    if (heads.TryGetValue(intent.TargetHead.CampaignId,
                            out CampaignRevisionReference forkHead))
                    {
                        if (forkHead == null || !forkHead.Equals(intent.TargetHead)) return false;
                        pin = intent.TargetHead;
                    }
                    else pin = null;

                    if (pin != null)
                    {
                        pins.Add(new CheckpointRetentionDependency(
                            CheckpointRetentionDependencyKind.NativeMaterializationIntent, pin));
                        safetyEvidence.Add("native-materialization-intent:" +
                            intent.OperationId.ToString("N") + ":" + pin.CampaignIdText + ":" +
                            pin.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                            pin.ManifestHashText);
                    }
                    continue;
                }
                else return false;

                pins.Add(new CheckpointRetentionDependency(
                    CheckpointRetentionDependencyKind.NativeMaterializationIntent, pin));
                safetyEvidence.Add("native-materialization-intent:" +
                    intent.OperationId.ToString("N") + ":" + pin.CampaignIdText + ":" +
                    pin.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                    pin.ManifestHashText);
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool SameRetentionPath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), comparison);
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadReplicaAckPins(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            ref int remainingEntries,
            List<CheckpointRetentionDependency> pins, List<string> safetyEvidence,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                string ackRoot = Path.Combine(rootPath, ".replica-acks");
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                bool isFile = files.FileExists(ackRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (isFile) return false;
                bool exists = files.DirectoryExists(ackRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!exists)
                {
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                bool safe = IsSafeManagedDirectory(ackRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!safe) return false;
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string[] campaignDirectories = Directory.GetDirectories(ackRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                string[] campaignEntries = Directory.GetFileSystemEntries(ackRoot);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (!TryConsumeManagedDependencyEntries(campaignEntries.Length,
                        ref remainingEntries)) return false;
                for (int c = 0; c < campaignEntries.Length; c++)
                {
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    string campaignEntry = campaignEntries[c];
                    string campaignName = Path.GetFileName(campaignEntry);
                    bool isDirectory = Directory.Exists(campaignEntry);
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    if (isDirectory)
                    {
                        if (!Guid.TryParseExact(campaignName, "N", out Guid campaignId) ||
                            campaignId == Guid.Empty ||
                            !string.Equals(campaignName, campaignId.ToString("N"),
                                StringComparison.Ordinal)) return false;
                        bool safeCampaign = IsSafeManagedDirectory(campaignEntry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        if (!safeCampaign) return false;
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        string[] commitDirectories = Directory.GetDirectories(campaignEntry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        string[] commitEntries = Directory.GetFileSystemEntries(campaignEntry);
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        if (!TryConsumeManagedDependencyEntries(commitEntries.Length,
                                ref remainingEntries)) return false;
                        for (int r = 0; r < commitEntries.Length; r++)
                        {
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            string commitEntry = commitEntries[r];
                            string commitName = Path.GetFileName(commitEntry);
                            bool isCommitDirectory = Directory.Exists(commitEntry);
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (isCommitDirectory)
                            {
                                if (!TryParseAckCommitDirectoryName(campaignName,
                                        commitName, out CampaignRevisionReference reference))
                                    return false;
                                bool safeCommit = IsSafeManagedDirectory(commitEntry);
                                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                        out failure)) return false;
                                if (!safeCommit) return false;
                                bool validContainer = TryValidateDerivativeFile(files,
                                    CheckpointPublicationStore.CommittedPath(rootPath,
                                        reference));
                                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                        out failure)) return false;
                                if (!validContainer ||
                                    !heads.TryGetValue(reference.CampaignId, out var head) ||
                                    reference.Revision > head.Revision) return false;
                                pins.Add(new CheckpointRetentionDependency(
                                    CheckpointRetentionDependencyKind.ReplicaAck, reference));
                                safetyEvidence.Add("replica-ack:" +
                                    reference.CampaignIdText + ":" +
                                    reference.Revision.ToString(
                                        CultureInfo.InvariantCulture) + ":" +
                                    reference.ManifestHashText);
                                continue;
                            }
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            bool commitMarker =
                                CheckpointRetention.IsValidatedDirectoryMarkerForChildren(
                                    campaignEntry, commitDirectories, commitEntry);
                            if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                    out failure)) return false;
                            if (!commitMarker) return false;
                        }
                        continue;
                    }
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    bool campaignMarker = CheckpointRetention
                        .IsValidatedDirectoryMarkerForChildren(ackRoot,
                            campaignDirectories, campaignEntry);
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    if (!campaignMarker) return false;
                }
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                if (TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out CheckpointRetentionFailure timeFailure))
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                else
                    failure = timeFailure;
                return false;
            }
        }

        /// <summary>
        /// Automatic-cleanup reading of the replica-ACK records. Each roster peer
        /// pins exactly one revision per campaign: the last revision it durably
        /// confirmed (an acknowledged entry), or, when it never confirmed one, the
        /// first revision whose roster required it. A roster that cannot be read
        /// exactly pins its own revision, because any of its peers might have
        /// confirmed it. A commit directory whose container is gone is an orphan
        /// from an interrupted cleanup: it pins nothing and is queued for removal.
        /// A malformed name, a damaged container or a revision beyond the head
        /// refuses the whole plan, so nothing is deleted on doubt.
        /// </summary>
        private static bool TryReadReplicaAckPinsByPeer(string rootPath,
            ICheckpointPublicationFiles files,
            Dictionary<Guid, CampaignRevisionReference> heads,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            ref int remainingEntries,
            List<CheckpointRetentionDependency> pins, List<string> safetyEvidence,
            List<string> orphanAckDirectories,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                string ackRoot = Path.Combine(rootPath, ".replica-acks");
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                if (files.FileExists(ackRoot)) return false;
                if (!files.DirectoryExists(ackRoot))
                {
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                if (!IsSafeManagedDirectory(ackRoot)) return false;
                string[] campaignDirectories = Directory.GetDirectories(ackRoot);
                string[] campaignEntries = Directory.GetFileSystemEntries(ackRoot);
                if (!TryConsumeManagedDependencyEntries(campaignEntries.Length,
                        ref remainingEntries)) return false;
                Array.Sort(campaignEntries, StringComparer.Ordinal);

                // (campaign, peer) -> last confirmed / first required reference.
                var confirmed = new Dictionary<string, CampaignRevisionReference>(
                    StringComparer.Ordinal);
                var required = new Dictionary<string, CampaignRevisionReference>(
                    StringComparer.Ordinal);
                var unreadable = new Dictionary<string, CampaignRevisionReference>(
                    StringComparer.Ordinal);
                for (int c = 0; c < campaignEntries.Length; c++)
                {
                    if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                            out failure)) return false;
                    string campaignEntry = campaignEntries[c];
                    string campaignName = Path.GetFileName(campaignEntry);
                    if (!Directory.Exists(campaignEntry))
                    {
                        if (!IsValidatedDirectoryMarkerForChildren(ackRoot,
                                campaignDirectories, campaignEntry)) return false;
                        continue;
                    }
                    if (!Guid.TryParseExact(campaignName, "N", out Guid campaignId) ||
                        campaignId == Guid.Empty ||
                        !string.Equals(campaignName, campaignId.ToString("N"),
                            StringComparison.Ordinal) ||
                        !IsSafeManagedDirectory(campaignEntry)) return false;
                    string[] commitDirectories = Directory.GetDirectories(campaignEntry);
                    string[] commitEntries = Directory.GetFileSystemEntries(campaignEntry);
                    if (!TryConsumeManagedDependencyEntries(commitEntries.Length,
                            ref remainingEntries)) return false;
                    Array.Sort(commitEntries, StringComparer.Ordinal);
                    for (int r = 0; r < commitEntries.Length; r++)
                    {
                        if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                                out failure)) return false;
                        string commitEntry = commitEntries[r];
                        string commitName = Path.GetFileName(commitEntry);
                        if (!Directory.Exists(commitEntry))
                        {
                            if (!IsValidatedDirectoryMarkerForChildren(campaignEntry,
                                    commitDirectories, commitEntry))
                            {
                                // A marker whose folder is gone is the trace of an
                                // interrupted cleanup, not damaged evidence.
                                if (!TryClassifyOrphanAckCommitMarker(campaignName,
                                        campaignEntry, commitEntry, commitDirectories,
                                        out string orphanCommit)) return false;
                                orphanAckDirectories.Add(orphanCommit);
                            }
                            continue;
                        }
                        if (!TryParseAckCommitDirectoryName(campaignName, commitName,
                                out CampaignRevisionReference reference) ||
                            !IsSafeManagedDirectory(commitEntry)) return false;
                        string containerPath = CheckpointPublicationStore.CommittedPath(
                            rootPath, reference);
                        if (!TryValidateDerivativeFile(files, containerPath))
                        {
                            // Absent: an orphan of an interrupted cleanup. Present
                            // but unusable: damaged evidence, refuse.
                            if (files.FileExists(containerPath) ||
                                files.DirectoryExists(containerPath)) return false;
                            orphanAckDirectories.Add(commitEntry);
                            continue;
                        }
                        if (!heads.TryGetValue(reference.CampaignId, out var head) ||
                            reference.Revision > head.Revision) return false;

                        if (!CheckpointReplicaAckStore.TryRead(rootPath, reference, files,
                                out CheckpointReplicaAckRoster roster, out _) ||
                            roster == null)
                        {
                            unreadable[ExactPinKey(campaignId, reference.Revision)] =
                                reference;
                            continue;
                        }
                        for (int e = 0; e < roster.Count; e++)
                        {
                            CheckpointReplicaAckEntry entry = roster.GetEntry(e);
                            string peerKey = campaignName + ":" +
                                entry.SteamId.ToString(CultureInfo.InvariantCulture);
                            if (!required.TryGetValue(peerKey, out var first) ||
                                reference.Revision < first.Revision)
                                required[peerKey] = reference;
                            if (entry.State == CheckpointReplicaAckState.Acknowledged &&
                                (!confirmed.TryGetValue(peerKey, out var last) ||
                                 reference.Revision > last.Revision))
                                confirmed[peerKey] = reference;
                        }
                    }
                }

                var pinned = new Dictionary<string, CampaignRevisionReference>(
                    StringComparer.Ordinal);
                foreach (KeyValuePair<string, CampaignRevisionReference> pair in required)
                {
                    CampaignRevisionReference pin = confirmed.TryGetValue(pair.Key,
                        out var last) ? last : pair.Value;
                    pinned[ExactPinKey(pin.CampaignId, pin.Revision)] = pin;
                }
                foreach (KeyValuePair<string, CampaignRevisionReference> pair in unreadable)
                    pinned[pair.Key] = pair.Value;
                var keys = new List<string>(pinned.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int k = 0; k < keys.Count; k++)
                {
                    CampaignRevisionReference pin = pinned[keys[k]];
                    pins.Add(new CheckpointRetentionDependency(
                        CheckpointRetentionDependencyKind.ReplicaAck, pin));
                    safetyEvidence.Add("replica-ack:" + pin.CampaignIdText + ":" +
                        pin.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                        pin.ManifestHashText);
                }
                orphanAckDirectories.Sort(StringComparer.Ordinal);
                if (!TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out failure)) return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                if (TryCheckManagedDependencyTime(policy, elapsedMilliseconds,
                        out CheckpointRetentionFailure timeFailure))
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                else
                    failure = timeFailure;
                return false;
            }
        }

        /// <summary>
        /// Canonical ACK commit directory name: a twenty-digit revision, an
        /// underscore and the manifest hash. The campaign identity comes from
        /// the exact parent directory name.
        /// </summary>
        private static bool TryParseAckCommitDirectoryName(string campaignIdText,
            string name, out CampaignRevisionReference reference)
        {
            reference = null;
            if (string.IsNullOrEmpty(name) || name.Length != 20 + 1 + 64 ||
                name[20] != '_') return false;
            string revisionText = name.Substring(0, 20);
            if (!ulong.TryParse(revisionText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong revision) || revision == 0)
                return false;
            if (!string.Equals(revisionText,
                    revision.ToString("D20", CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            return CampaignRevisionReference.TryParse(campaignIdText, revision,
                name.Substring(21), out reference, out _);
        }

        /// <summary>
        /// Canonical passive-install record name: a twenty-digit revision, a
        /// dash, the manifest hash and <c>.record</c>. The campaign identity
        /// comes from the exact parent directory name.
        /// </summary>
        private static bool TryParseInstallRecordName(string campaignIdText, string name,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (string.IsNullOrEmpty(name) ||
                !name.EndsWith(".record", StringComparison.Ordinal)) return false;
            string stem = name.Substring(0, name.Length - ".record".Length);
            if (stem.Length != 20 + 1 + 64 || stem[20] != '-') return false;
            string revisionText = stem.Substring(0, 20);
            if (!ulong.TryParse(revisionText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong revision) || revision == 0)
                return false;
            if (!string.Equals(revisionText,
                    revision.ToString("D20", CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            return CampaignRevisionReference.TryParse(campaignIdText, revision,
                stem.Substring(21), out reference, out _);
        }

        private static bool TryParseCommittedName(string name,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (string.IsNullOrEmpty(name) ||
                !name.EndsWith(".gkcp", StringComparison.Ordinal)) return false;
            string stem = name.Substring(0, name.Length - ".gkcp".Length);
            string[] parts = stem.Split('_');
            if (parts.Length != 3 || parts[0].Length != 32 || parts[2].Length != 64) return false;
            if (!ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture,
                    out ulong revision) || revision == 0) return false;
            if (!string.Equals(parts[1], revision.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            return CampaignRevisionReference.TryParse(parts[0], revision, parts[2],
                out reference, out _);
        }

        /// <summary>
        /// Reads one candidate's last-write time for the age horizon. The caller
        /// may supply a probe for tests; otherwise the filesystem timestamp is
        /// used. An unknown, default or throwing result is unproven evidence.
        /// </summary>
        private static bool TryReadLastWriteUtc(string path,
            Func<string, DateTime?> lastWriteUtc, out DateTime value)
        {
            value = default(DateTime);
            try
            {
                DateTime? observed = lastWriteUtc == null
                    ? File.GetLastWriteTimeUtc(path)
                    : lastWriteUtc(path);
                if (!observed.HasValue || observed.Value == default(DateTime))
                    return false;
                value = observed.Value.Kind == DateTimeKind.Utc
                    ? observed.Value
                    : observed.Value.ToUniversalTime();
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void AddLiveRevision(
            Dictionary<Guid, List<LiveRevisionDependency>> revisions,
            Guid campaignId, ulong revision, CheckpointRetentionFloorSource source,
            string detail = null)
        {
            if (campaignId == Guid.Empty || revision == 0) return;
            if (!revisions.TryGetValue(campaignId, out List<LiveRevisionDependency> list))
            {
                list = new List<LiveRevisionDependency>(8);
                revisions.Add(campaignId, list);
            }
            for (int i = 0; i < list.Count; i++)
                if (list[i].Revision == revision && list[i].Source == source) return;
            list.Add(new LiveRevisionDependency(revision, source, detail));
        }

        /// <summary>
        /// Builds the deterministic explanation for one campaign's retained floor.
        /// Every live dependency, the recent window and every managed pin whose
        /// revision equals the final floor is reported; sources with a higher
        /// revision still appear in safety evidence but do not explain this floor.
        /// </summary>
        private static CheckpointRetentionFloorCause[] BuildFloorCauses(Guid campaignId,
            ulong floor, ulong recentWindow, int keepRecentRevisions,
            List<LiveRevisionDependency> liveRevisions,
            CampaignRevisionReference floorAnchor,
            List<CheckpointRetentionDependency> managedDependencies)
        {
            var causes = new List<CheckpointRetentionFloorCause>();
            for (int i = 0; i < liveRevisions.Count; i++)
            {
                LiveRevisionDependency dependency = liveRevisions[i];
                if (dependency.Revision == floor)
                    causes.Add(new CheckpointRetentionFloorCause(dependency.Source, floor,
                        dependency.Detail));
            }
            if (recentWindow == floor)
                causes.Add(new CheckpointRetentionFloorCause(
                    CheckpointRetentionFloorSource.RecentWindow, floor,
                    keepRecentRevisions.ToString(CultureInfo.InvariantCulture)));
            if (floorAnchor != null && floorAnchor.CampaignId == campaignId &&
                floorAnchor.Revision == floor)
                causes.Add(new CheckpointRetentionFloorCause(
                    CheckpointRetentionFloorSource.SelectionAnchor, floor,
                    floorAnchor.ManifestHashText));
            for (int i = 0; i < managedDependencies.Count; i++)
            {
                CheckpointRetentionDependency dependency = managedDependencies[i];
                if (dependency.CampaignId != campaignId || dependency.Revision != floor)
                    continue;
                causes.Add(new CheckpointRetentionFloorCause(
                    ManagedDependencyFloorSource(dependency.Kind), floor,
                    dependency.ManifestHashText));
            }
            causes.Sort(CompareFloorCauses);
            return causes.ToArray();
        }

        private static CheckpointRetentionFloorSource ManagedDependencyFloorSource(
            CheckpointRetentionDependencyKind kind)
        {
            switch (kind)
            {
                case CheckpointRetentionDependencyKind.LocalAnchor:
                    return CheckpointRetentionFloorSource.LocalAnchor;
                case CheckpointRetentionDependencyKind.InstallReceipt:
                    return CheckpointRetentionFloorSource.InstallReceipt;
                case CheckpointRetentionDependencyKind.ReplicaAck:
                    return CheckpointRetentionFloorSource.ReplicaAck;
                case CheckpointRetentionDependencyKind.NativeMaterializationIntent:
                    return CheckpointRetentionFloorSource.NativeMaterializationIntent;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        private static int CompareFloorCauses(CheckpointRetentionFloorCause left,
            CheckpointRetentionFloorCause right)
        {
            int comparison = ((int)left.Source).CompareTo((int)right.Source);
            if (comparison != 0) return comparison;
            comparison = left.Revision.CompareTo(right.Revision);
            if (comparison != 0) return comparison;
            return StringComparer.Ordinal.Compare(left.Detail, right.Detail);
        }

        private static ulong RecentWindowFloor(ulong headRevision, int keepRecentRevisions)
        {
            ulong window = (ulong)keepRecentRevisions;
            return headRevision <= window ? 1UL : headRevision - window + 1UL;
        }

        private static ulong Minimum(List<LiveRevisionDependency> values)
        {
            ulong minimum = ulong.MaxValue;
            for (int i = 0; i < values.Count; i++)
                if (values[i].Revision < minimum) minimum = values[i].Revision;
            return minimum == ulong.MaxValue ? 1UL : minimum;
        }

        private static long FileLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (Exception) { return 0; }
        }

        private static string ReferenceKey(CampaignRevisionReference reference)
        {
            byte[] hash = reference.GetManifestHash();
            const string digits = "0123456789abcdef";
            var text = new char[hash.Length * 2];
            for (int i = 0; i < hash.Length; i++)
            {
                text[i * 2] = digits[hash[i] >> 4];
                text[i * 2 + 1] = digits[hash[i] & 0x0f];
            }
            return reference.CampaignId.ToString("N") + ":" +
                reference.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                new string(text);
        }

        private static int CompareCampaignIds(Guid left, Guid right)
            => string.CompareOrdinal(left.ToString("N"), right.ToString("N"));

        private static int CompareCandidates(CheckpointRetentionPlan.Candidate left,
            CheckpointRetentionPlan.Candidate right)
        {
            int order = CompareCampaignIds(left.Reference.CampaignId, right.Reference.CampaignId);
            return order != 0 ? order : left.Reference.Revision.CompareTo(right.Reference.Revision);
        }

        private static CheckpointRetentionFailure MapRootFailure(
            CheckpointPublicationFailure failure)
        {
            switch (failure)
            {
                case CheckpointPublicationFailure.PublicationBusy:
                    return CheckpointRetentionFailure.PublicationBusy;
                case CheckpointPublicationFailure.PublicationLockUnavailable:
                    return CheckpointRetentionFailure.PublicationLockUnavailable;
                case CheckpointPublicationFailure.StorageFailure:
                    return CheckpointRetentionFailure.StorageFailure;
                case CheckpointPublicationFailure.InvalidHead:
                    return CheckpointRetentionFailure.InvalidHead;
                default:
                    return CheckpointRetentionFailure.InvalidRoot;
            }
        }

        private sealed class ParsedContainer
        {
            internal ParsedContainer(CampaignRevisionReference reference,
                string entryName, long reservedVerificationBytes)
            {
                Reference = reference;
                EntryName = entryName;
                ReservedVerificationBytes = reservedVerificationBytes;
            }

            internal CampaignRevisionReference Reference { get; }
            internal string EntryName { get; }
            internal long ReservedVerificationBytes { get; }
        }

        /// <summary>
        /// One live revision and the dependency that named it. The plan converts
        /// every entry whose revision equals the final floor into a public
        /// explanation.
        /// </summary>
        private sealed class LiveRevisionDependency
        {
            internal LiveRevisionDependency(ulong revision,
                CheckpointRetentionFloorSource source, string detail)
            {
                Revision = revision;
                Source = source;
                Detail = detail ?? string.Empty;
            }

            internal ulong Revision { get; }
            internal CheckpointRetentionFloorSource Source { get; }
            internal string Detail { get; }
        }

        /// <summary>
        /// Oldest first within each campaign: campaign id, then numeric revision.
        /// The entry name only breaks a tie between two containers that claim one
        /// revision, so the order stays deterministic for ambiguous evidence.
        /// </summary>
        private static int CompareParsedContainers(ParsedContainer left,
            ParsedContainer right)
        {
            int comparison = CompareCampaignIds(left.Reference.CampaignId,
                right.Reference.CampaignId);
            if (comparison != 0) return comparison;
            comparison = left.Reference.Revision.CompareTo(right.Reference.Revision);
            if (comparison != 0) return comparison;
            return StringComparer.Ordinal.Compare(left.EntryName, right.EntryName);
        }
    }

    internal static partial class CheckpointPublicationReservationStore
    {
        private const int MaximumRetentionReservationEntries = 4096;

        /// <summary>
        /// Returns durable campaign origin reservations. Fork reservations remain
        /// after publication and are the only durable source reference after a fork
        /// campaign's head advances to Continue. The pending directory is rejected
        /// while it contains any entry because reservation installation is then
        /// incomplete and its dependencies are not stable.
        /// </summary>
        internal static bool TryReadRetentionOrigins(string rootPath,
            ICheckpointPublicationFiles files,
            out Dictionary<Guid, CampaignLineageKind> origins,
            out Dictionary<Guid, CampaignRevisionReference> forkSources,
            out string[] evidence, out CheckpointRetentionFailure failure)
        {
            origins = new Dictionary<Guid, CampaignLineageKind>();
            forkSources = new Dictionary<Guid, CampaignRevisionReference>();
            var evidenceList = new List<string>();
            evidence = new string[0];
            failure = CheckpointRetentionFailure.None;
            if (files == null || string.IsNullOrEmpty(rootPath))
            {
                failure = CheckpointRetentionFailure.InvalidRoot;
                return false;
            }
            string directory = Path.Combine(rootPath, ManagedDirectoryName);
            try
            {
                if (files.FileExists(directory))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                if (!files.DirectoryExists(directory)) return true;
                if (!IsSafeRetentionDirectory(directory))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length > MaximumRetentionReservationEntries)
                {
                    failure = CheckpointRetentionFailure.EntryLimitReached;
                    return false;
                }
                string[] filesInDirectory = files.ListFiles(directory);
                string[] directories = Directory.GetDirectories(directory);
                string pendingDirectory = Path.Combine(directory, "pending");
                bool sawPending = false;
                for (int i = 0; i < directories.Length; i++)
                {
                    string child = Path.GetFileName(directories[i]);
                    if (!string.Equals(child, "pending", StringComparison.Ordinal) ||
                        sawPending || !IsSafeRetentionDirectory(directories[i]))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    sawPending = true;
                }
                if (sawPending && Directory.GetFileSystemEntries(pendingDirectory).Length != 0)
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }

                var reservationFiles = new List<string>();
                for (int i = 0; i < filesInDirectory.Length; i++)
                {
                    string name = filesInDirectory[i];
                    string path = Path.Combine(directory, name);
                    if (CheckpointRetention.IsValidatedDirectoryMarkerForChildren(
                            directory, directories, path))
                        continue;
                    reservationFiles.Add(name);
                }
                filesInDirectory = reservationFiles.ToArray();

                Array.Sort(filesInDirectory, StringComparer.Ordinal);
                var operationIds = new HashSet<Guid>();
                var stageIds = new HashSet<Guid>();
                for (int i = 0; i < filesInDirectory.Length; i++)
                {
                    string name = filesInDirectory[i];
                    if (string.Equals(name, "identity-registry.v1", StringComparison.Ordinal) ||
                        string.Equals(name, "legacy-import-required.v1", StringComparison.Ordinal))
                        continue;

                    if (TryParseRetentionClaimGuid(name, "operation-", out Guid operationId))
                    {
                        string operationPath = Path.Combine(directory, name);
                        if (!IsSafeRetentionFile(operationPath) ||
                            !TryReadInitial(files, operationPath,
                                out CheckpointPublicationReservation reservation,
                                out byte[] initial) || reservation.OperationId != operationId ||
                            !FileBytesEqual(files, CompletePath(directory, operationId),
                                CompleteBytes(operationId, initial)))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        if (!operationIds.Add(operationId))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        stageIds.Add(reservation.StageId);
                        if (reservation.LineageKind == CampaignLineageKind.NewCampaign ||
                            reservation.LineageKind == CampaignLineageKind.Fork)
                        {
                            if (origins.TryGetValue(reservation.CampaignId,
                                    out CampaignLineageKind existingKind) &&
                                existingKind != reservation.LineageKind)
                            {
                                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                return false;
                            }
                            origins[reservation.CampaignId] = reservation.LineageKind;
                            if (reservation.LineageKind == CampaignLineageKind.Fork)
                            {
                                CampaignRevisionReference selected = reservation.SelectedParent;
                                if (selected == null || reservation.ObservedSourceHead == null ||
                                    forkSources.TryGetValue(reservation.CampaignId,
                                        out CampaignRevisionReference priorSource) &&
                                    !priorSource.Equals(selected))
                                {
                                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                    return false;
                                }
                                forkSources[reservation.CampaignId] = selected;
                                evidenceList.Add("fork-reservation:" +
                                    reservation.CampaignId.ToString("N") + ":" +
                                    operationId.ToString("N") + ":" +
                                    RetentionReferenceKey(selected) + ":" +
                                    RetentionReferenceKey(reservation.ObservedSourceHead));
                            }
                            else
                            {
                                evidenceList.Add("new-campaign-reservation:" +
                                    reservation.CampaignId.ToString("N") + ":" +
                                    operationId.ToString("N"));
                            }
                        }
                        continue;
                    }

                    if (TryParseRetentionClaimGuid(name, "stage-", out Guid stageId))
                    {
                        if (!IsSafeRetentionFile(Path.Combine(directory, name)))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        continue;
                    }
                    if (TryParseRetentionClaimGuid(name, "complete-", out Guid completeId) ||
                        TryParseRetentionClaimGuid(name, "final-", out completeId))
                    {
                        if (!IsSafeRetentionFile(Path.Combine(directory, name)))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        continue;
                    }
                    if (TryParseRetentionClaimGuid(name, "campaign-", out _) ||
                        TryParseRetentionClaimGuid(name, "protected-", out _))
                    {
                        if (!IsSafeRetentionFile(Path.Combine(directory, name)))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        continue;
                    }

                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }

                // Stage claims are separate because their filename uses StageId,
                // but every one must still belong to a decoded durable reservation.
                for (int i = 0; i < filesInDirectory.Length; i++)
                {
                    if (TryParseRetentionClaimGuid(filesInDirectory[i], "stage-",
                            out Guid stageId) && !stageIds.Contains(stageId))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    if ((TryParseRetentionClaimGuid(filesInDirectory[i], "complete-",
                            out Guid operationId) ||
                         TryParseRetentionClaimGuid(filesInDirectory[i], "final-",
                            out operationId)) && !operationIds.Contains(operationId))
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                }

                evidenceList.Sort(StringComparer.Ordinal);
                evidence = evidenceList.ToArray();
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                origins = new Dictionary<Guid, CampaignLineageKind>();
                forkSources = new Dictionary<Guid, CampaignRevisionReference>();
                evidence = new string[0];
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool IsSafeRetentionDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path);
            }
            catch (Exception) { return false; }
        }

        private static bool IsSafeRetentionFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryParseRetentionClaimGuid(string name, string prefix,
            out Guid id)
        {
            id = Guid.Empty;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix,
                    StringComparison.Ordinal) || !name.EndsWith(".claim",
                    StringComparison.Ordinal)) return false;
            string text = name.Substring(prefix.Length,
                name.Length - prefix.Length - ".claim".Length);
            return Guid.TryParseExact(text, "N", out id) && id != Guid.Empty &&
                string.Equals(text, id.ToString("N"), StringComparison.Ordinal);
        }

        private static string RetentionReferenceKey(CampaignRevisionReference reference)
        {
            byte[] hash = reference.GetManifestHash();
            const string digits = "0123456789abcdef";
            var text = new char[hash.Length * 2];
            for (int i = 0; i < hash.Length; i++)
            {
                text[i * 2] = digits[hash[i] >> 4];
                text[i * 2 + 1] = digits[hash[i] & 0x0f];
            }
            return reference.CampaignId.ToString("N") + ":" +
                reference.Revision.ToString(CultureInfo.InvariantCulture) + ":" +
                new string(text);
        }
    }
}
