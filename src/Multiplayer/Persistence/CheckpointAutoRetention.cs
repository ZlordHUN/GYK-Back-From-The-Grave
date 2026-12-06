using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointAutoRetentionTrigger : byte
    {
        Startup,
        AfterPublication
    }

    internal enum CheckpointAutoRetentionOutcome : byte
    {
        /// <summary>The run read the catalog and every planned store was applied or had nothing to delete.</summary>
        Completed,

        /// <summary>The run did not start (a cut, round or held checkpoint was open, or there was no catalog).</summary>
        Skipped,

        /// <summary>At least one store was refused or the run ran out of budget; nothing unproven was deleted.</summary>
        Partial,

        /// <summary>The catalog could not be read; nothing was touched.</summary>
        Failed
    }

    /// <summary>
    /// The automatic cleanup setting (slice A22). Cleanup keeps the newest
    /// <see cref="KeepRecentRevisions"/> revisions of every campaign, plus every
    /// revision something still depends on (see <see cref="CheckpointAutoRetention"/>).
    /// <para>
    /// The minimum is 2 because the head and its immediate parent are the pair a
    /// crash-recovery or a rolled-back publication can fall back to: a window of
    /// one would let a single bad publication leave nothing to fall back on. The
    /// default is 5, which leaves several saves of undo for a player who notices
    /// a mistake late. Retention already pins the head and its parent whatever
    /// this says, so a smaller value could never delete them; the minimum states
    /// that out loud and refuses a configuration that implies otherwise.
    /// </para>
    /// </summary>
    internal sealed class CheckpointAutoRetentionSettings
    {
        internal const int DefaultKeepRecentRevisions = 5;
        internal const int MinimumKeepRecentRevisions = 2;
        internal const int MaximumKeepRecentRevisions = CheckpointRetentionPolicy.MaximumKeepRecentRevisions;

        /// <summary>Containers one store loses in one run; more wait for the next run.</summary>
        internal const int MaximumDeletionsPerRun = 16;

        /// <summary>
        /// Containers one store's plan fully verifies as deletable, oldest revision
        /// first. It is the deletion bound: a plan never verifies more than it can
        /// schedule, so a large backlog shrinks by this many per run instead of
        /// every run reading all of it.
        /// </summary>
        internal const int MaximumVerifiedCandidatesPerRun = MaximumDeletionsPerRun;

        /// <summary>
        /// Containers one store's plan puts through the history proof and the full
        /// verification in all, provable or not. The difference to
        /// <see cref="MaximumVerifiedCandidatesPerRun"/> is the failed-attempt
        /// allowance: a stretch of damaged or otherwise unprovable old containers
        /// is stepped over, but never read without end. Every run starts again at
        /// the oldest container, so a stretch of this many unprovable containers
        /// at the oldest end stops every run before any newer container is verified.
        /// </summary>
        internal const int MaximumVerificationAttemptsPerRun = 64;

        /// <summary>Selected stores one run visits; more wait for the next run.</summary>
        internal const int MaximumStoresPerRun = 8;

        /// <summary>Each plan's own time bound.</summary>
        internal const long PlanMilliseconds = 3000L;

        /// <summary>Each apply's own time bound.</summary>
        internal const long ApplyMilliseconds = 5000L;

        /// <summary>The whole run's time bound, checked between stores.</summary>
        internal const long RunMilliseconds = 15000L;

        /// <summary>Detail lines one run logs after its summary line.</summary>
        internal const int MaximumDetailLines = 6;

        private CheckpointAutoRetentionSettings(int keepRecentRevisions)
        {
            KeepRecentRevisions = keepRecentRevisions;
        }

        internal static CheckpointAutoRetentionSettings Default { get; } =
            new CheckpointAutoRetentionSettings(DefaultKeepRecentRevisions);

        internal int KeepRecentRevisions { get; }

        /// <summary>True when the value came from a refused configuration.</summary>
        internal bool UsedDefaultBecauseRefused { get; private set; }

        internal string RefusedValueText { get; private set; } = string.Empty;

        /// <summary>Accepts only a value in [<see cref="MinimumKeepRecentRevisions"/>, <see cref="MaximumKeepRecentRevisions"/>].</summary>
        internal static bool TryCreate(int keepRecentRevisions,
            out CheckpointAutoRetentionSettings settings)
        {
            settings = null;
            if (keepRecentRevisions < MinimumKeepRecentRevisions ||
                keepRecentRevisions > MaximumKeepRecentRevisions) return false;
            settings = keepRecentRevisions == DefaultKeepRecentRevisions
                ? Default
                : new CheckpointAutoRetentionSettings(keepRecentRevisions);
            return true;
        }

        /// <summary>
        /// The configured value, or the default when the value is refused. A refused
        /// value never deletes more than the default would: the default is larger
        /// than the minimum and a too-large value is clamped to the same default.
        /// </summary>
        internal static CheckpointAutoRetentionSettings FromConfiguredValue(int configured)
        {
            if (TryCreate(configured, out CheckpointAutoRetentionSettings accepted))
                return accepted;
            return new CheckpointAutoRetentionSettings(DefaultKeepRecentRevisions)
            {
                UsedDefaultBecauseRefused = true,
                RefusedValueText = configured.ToString(CultureInfo.InvariantCulture)
            };
        }

        /// <summary>The retention policy this setting means: exact pins, bounded per run.</summary>
        internal bool TryBuildPolicy(out CheckpointRetentionPolicy policy)
        {
            policy = null;
            if (!CheckpointRetentionPolicy.TryCreate(KeepRecentRevisions,
                    MaximumDeletionsPerRun, out CheckpointRetentionPolicy created, out _) ||
                !created.TryWithMaximumPlanMilliseconds(PlanMilliseconds,
                    out CheckpointRetentionPolicy planned) ||
                !planned.TryWithMaximumApplyMilliseconds(ApplyMilliseconds,
                    out CheckpointRetentionPolicy applied)) return false;
            policy = applied.WithExactPins().WithVerificationCaps(
                MaximumVerifiedCandidatesPerRun, MaximumVerificationAttemptsPerRun)
                .WithGrantPrefixProof();
            return true;
        }
    }

    /// <summary>The numbers and the outcome of one automatic cleanup run.</summary>
    internal sealed class CheckpointAutoRetentionRun
    {
        internal CheckpointAutoRetentionRun(CheckpointAutoRetentionTrigger trigger,
            CheckpointAutoRetentionOutcome outcome, string reason, int keepRecentRevisions,
            int stores, int containersRemoved, int recordsRemoved, int refusedStores,
            long elapsedMilliseconds, string[] detail, DateTime utcNow,
            int leftoverRetired = 0, int leftoverKept = 0)
        {
            LeftoverRetired = leftoverRetired;
            LeftoverKept = leftoverKept;
            Trigger = trigger;
            Outcome = outcome;
            Reason = reason ?? string.Empty;
            KeepRecentRevisions = keepRecentRevisions;
            Stores = stores;
            ContainersRemoved = containersRemoved;
            RecordsRemoved = recordsRemoved;
            RefusedStores = refusedStores;
            ElapsedMilliseconds = elapsedMilliseconds;
            Detail = detail ?? new string[0];
            UtcNow = utcNow;
        }

        internal CheckpointAutoRetentionTrigger Trigger { get; }
        internal CheckpointAutoRetentionOutcome Outcome { get; }
        internal string Reason { get; }
        internal int KeepRecentRevisions { get; }
        internal int Stores { get; }
        internal int ContainersRemoved { get; }
        internal int RecordsRemoved { get; }
        internal int RefusedStores { get; }

        /// <summary>
        /// Pending pickup-evidence directories of earlier revisions (left by an interrupted
        /// post-publish retirement) this run retired, and the ones it looked at and kept
        /// because their exact successor did not prove them.
        /// </summary>
        internal int LeftoverRetired { get; }
        internal int LeftoverKept { get; }
        internal long ElapsedMilliseconds { get; }
        internal string[] Detail { get; }
        internal DateTime UtcNow { get; }

        internal string SummaryLine()
            => "run trigger=" + Trigger + " outcome=" + Outcome +
               (Reason.Length == 0 ? string.Empty : " reason=" + Reason) +
               " keep=" + KeepRecentRevisions.ToString(CultureInfo.InvariantCulture) +
               " stores=" + Stores.ToString(CultureInfo.InvariantCulture) +
               " removed=" + ContainersRemoved.ToString(CultureInfo.InvariantCulture) +
               " records=" + RecordsRemoved.ToString(CultureInfo.InvariantCulture) +
               " refused=" + RefusedStores.ToString(CultureInfo.InvariantCulture) +
               (LeftoverRetired + LeftoverKept == 0 ? string.Empty
                   : " leftover-retired=" + LeftoverRetired.ToString(CultureInfo.InvariantCulture) +
                     " leftover-kept=" + LeftoverKept.ToString(CultureInfo.InvariantCulture)) +
               " ms=" + ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Automatic checkpoint cleanup (slice A22; user decision 2026-11-04: cleanup
    /// is automatic and keeps the newest few revisions).
    /// <para>
    /// What it keeps, whatever <see cref="CheckpointAutoRetentionSettings.KeepRecentRevisions"/> says:
    /// the head and its immediate parent; a fork's source; the base of a pending
    /// grant append; the history bridge and ancestry the head still needs; the
    /// revision the active selection names as its anchor; the local genesis/fork
    /// anchors; every passive-install receipt; pending materialization intents;
    /// each roster player's last durably confirmed revision (or, for a player that
    /// never confirmed one, the first revision that required it); and any revision
    /// whose ACK record cannot be read. Every one of those is kept as that exact
    /// revision, so an anchor on revision 1 keeps revision 1 and nothing above it
    /// is held back. A pin that cannot be read keeps its revision, and a store
    /// whose evidence cannot be read at all is not touched.
    /// </para>
    /// <para>
    /// Grant records (slice WP-12-S2): a revision below the floor that carries grant
    /// events is deleted only when its grant ledger is an exact in-order prefix of the
    /// ledger of the campaign's newest checkpoint, so no record exists only in a
    /// deleted container; any unknown keeps the revision, and a pending grant append
    /// still floors its base.
    /// </para>
    /// <para>
    /// How it runs: after a successful publication of the campaign (on a worker,
    /// never inside the save), and once at startup after recovery. It does not
    /// start while a cut, a round or a held checkpoint is open; it claims the
    /// coordinator's maintenance slot so a save cannot start under it. Each store
    /// is planned and applied under the catalog lease then the store lease with
    /// the existing plan, revalidation and per-candidate verification; the
    /// container goes first and its ACK records after, so every crash point is
    /// either the old state or a finished deletion and the next run redoes the
    /// rest. A returning player's character is untouched: it is carried forward in
    /// the newest checkpoint, which this never deletes.
    /// </para>
    /// </summary>
    internal static class CheckpointAutoRetention
    {
        private static readonly object LastSync = new object();
        private static CheckpointAutoRetentionRun last;

        /// <summary>The newest run of this process, or null before the first.</summary>
        internal static CheckpointAutoRetentionRun Last
        {
            get { lock (LastSync) return last; }
        }

        // Where the next run starts in the catalog's stores when the last one could not
        // visit them all (the per-run store bound or the run limit).
        private static int resumeAtStore;

        internal static void ResetLastForTests()
        {
            lock (LastSync) { last = null; resumeAtStore = 0; }
        }

        /// <summary>
        /// Runs one cleanup over every selected store of the catalog. The gate, when
        /// given, is entered before anything is read and left afterwards; a refused
        /// gate skips the run. The log sink receives one summary line and at most
        /// <see cref="CheckpointAutoRetentionSettings.MaximumDetailLines"/> detail lines.
        /// <paramref name="elapsedMilliseconds"/> is the run's elapsed-time source; production
        /// passes nothing and gets a <see cref="Stopwatch"/>. Tests pass their own so the plan,
        /// apply and run limits never depend on machine speed.
        /// <paramref name="stillAdmitted"/> is the lifecycle gate: when it answers false,
        /// the run stops before its next store or deletion and leaves the remaining work
        /// for a later run. A refused or faulting gate stops the run; it never starts a
        /// deletion. The startup trigger supplies the checkpoint load admission here.
        /// </summary>
        internal static CheckpointAutoRetentionRun Run(string catalogRoot,
            CheckpointAutoRetentionSettings settings, ICheckpointPublicationFiles files,
            CheckpointAutoRetentionTrigger trigger, Func<bool> tryEnter, Action leave,
            Action<string> log, Func<long> elapsedMilliseconds = null,
            Func<bool> stillAdmitted = null)
        {
            Func<long> clock = elapsedMilliseconds ?? StartStopwatchClock();
            CheckpointAutoRetentionRun result;
            bool entered = false;
            try
            {
                if (settings == null) settings = CheckpointAutoRetentionSettings.Default;
                if (tryEnter != null && !tryEnter())
                {
                    result = Finish(trigger, CheckpointAutoRetentionOutcome.Skipped, "Busy",
                        settings, 0, 0, 0, 0, clock, new List<string>());
                }
                else
                {
                    entered = tryEnter != null;
                    result = IsStillAdmitted(stillAdmitted)
                        ? RunEntered(catalogRoot, settings, files, trigger, clock, stillAdmitted)
                        : Finish(trigger, CheckpointAutoRetentionOutcome.Skipped, "LoadStarted",
                            settings, 0, 0, 0, 0, clock, new List<string>());
                }
            }
            catch (Exception exception)
            {
                result = Finish(trigger, CheckpointAutoRetentionOutcome.Failed,
                    exception.GetType().Name, settings ?? CheckpointAutoRetentionSettings.Default,
                    0, 0, 0, 0, clock, new List<string>());
            }
            finally
            {
                if (entered)
                {
                    try { leave?.Invoke(); }
                    catch (Exception) { /* leaving must not hide the result */ }
                }
            }
            lock (LastSync) last = result;
            Emit(log, result);
            return result;
        }

        private static CheckpointAutoRetentionRun RunEntered(string catalogRoot,
            CheckpointAutoRetentionSettings settings, ICheckpointPublicationFiles files,
            CheckpointAutoRetentionTrigger trigger, Func<long> clock,
            Func<bool> stillAdmitted)
        {
            var detail = new List<string>();
            if (!IsStillAdmitted(stillAdmitted))
                return FinishSuperseded(trigger, settings, 0, 0, 0, 0, clock, detail);
            if (string.IsNullOrWhiteSpace(catalogRoot) || files == null)
                return Finish(trigger, CheckpointAutoRetentionOutcome.Failed, "InvalidInput",
                    settings, 0, 0, 0, 0, clock, detail);
            if (!settings.TryBuildPolicy(out CheckpointRetentionPolicy policy))
                return Finish(trigger, CheckpointAutoRetentionOutcome.Failed, "InvalidPolicy",
                    settings, 0, 0, 0, 0, clock, detail);
            if (!files.DirectoryExists(catalogRoot))
                return Finish(trigger, CheckpointAutoRetentionOutcome.Skipped, "NoCatalog",
                    settings, 0, 0, 0, 0, clock, detail);

            // Each phase (the catalog read, every plan, every apply) is measured from its
            // own start, so a large backlog cannot use the time of an earlier phase; only
            // the run limit below is measured from the start of the run.
            if (!CheckpointCatalogRetentionPreview.TryBuild(catalogRoot, policy, files,
                    CheckpointRetention.RebaseElapsed(clock), out CheckpointCatalogRetentionPreview preview,
                    out CheckpointCatalogDependencyFailure inventoryFailure))
                return Finish(trigger, CheckpointAutoRetentionOutcome.Failed,
                    "Catalog" + inventoryFailure, settings, 0, 0, 0, 0, clock, detail);
            if (!IsStillAdmitted(stillAdmitted))
                return FinishSuperseded(trigger, settings, 0, 0, 0, 0, clock, detail);

            int stores = 0;
            int removed = 0;
            int records = 0;
            int refused = 0;
            int leftoverRetired = 0;
            int leftoverKept = 0;
            bool deferred = false;
            bool superseded = false;
            int visit = preview.Count;
            if (visit > CheckpointAutoRetentionSettings.MaximumStoresPerRun)
            {
                visit = CheckpointAutoRetentionSettings.MaximumStoresPerRun;
                deferred = true;
            }
            // Start where the last run stopped, so stores past the per-run bound are
            // reached on a later run instead of never.
            int start;
            lock (LastSync) start = resumeAtStore < preview.Count ? resumeAtStore : 0;
            for (int k = 0; k < visit; k++)
            {
                int i = (start + k) % preview.Count;
                if (clock() > CheckpointAutoRetentionSettings.RunMilliseconds)
                {
                    deferred = true;
                    break;
                }
                if (!IsStillAdmitted(stillAdmitted))
                {
                    superseded = true;
                    break;
                }
                stores++;
                string campaign = ShortCampaign(preview.GetEntry(i).CampaignIdText);
                if (!preview.TryPlanEntry(i, policy, files, CheckpointRetention.RebaseElapsed(clock),
                        out CheckpointRetentionPlan plan, out CheckpointRetentionFailure planFailure))
                {
                    refused++;
                    AddDetail(detail, "store campaign=" + campaign + " plan-refused=" + planFailure);
                    continue;
                }
                if (plan.ScheduledDeletionCount == 0 && plan.OrphanAckDirectories.Length == 0 &&
                    plan.LeftoverPendingGrants.Length == 0)
                {
                    // Nothing was proven deletable, but a bounded plan may have stopped
                    // verifying: say so, so the run is not reported as complete. The
                    // unproven count tells a store that no longer shrinks (the same
                    // containers every run) from a backlog that is still draining.
                    if (plan.UnverifiedContainerCount > 0)
                    {
                        AddDetail(detail, "store campaign=" + campaign +
                            " removed=0 unverified-containers=" +
                            plan.UnverifiedContainerCount.ToString(CultureInfo.InvariantCulture) +
                            (plan.UnprovenContainerCount > 0 ? " unproven-containers=" +
                                plan.UnprovenContainerCount.ToString(CultureInfo.InvariantCulture)
                                : string.Empty));
                        deferred = true;
                    }
                    continue;
                }
                if (!IsStillAdmitted(stillAdmitted))
                {
                    superseded = true;
                    break;
                }
                bool applied = CheckpointRetention.TryApplySelectedStore(plan,
                    CheckpointRetention.RebaseElapsed(clock),
                    out int storeRemoved, out int storeRecords,
                    out int deferredAckDirectories, out int storeLeftoverRetired,
                    out int storeLeftoverKept,
                    out CheckpointRetentionFailure applyFailure,
                    stillAdmitted);
                removed += storeRemoved;
                records += storeRecords;
                leftoverRetired += storeLeftoverRetired;
                leftoverKept += storeLeftoverKept;
                if (applied)
                {
                    // A store that retired leftover evidence waited with its container
                    // deletions: that work is left for the next run.
                    bool waited = storeLeftoverRetired > 0 &&
                        (plan.ScheduledDeletionCount > 0 || plan.OrphanAckDirectories.Length > 0);
                    AddDetail(detail, "store campaign=" + campaign + " head=" +
                        plan.GetCampaign(0).Head.Revision.ToString(CultureInfo.InvariantCulture) +
                        " removed=" + storeRemoved.ToString(CultureInfo.InvariantCulture) +
                        " records=" + storeRecords.ToString(CultureInfo.InvariantCulture) +
                        (storeLeftoverRetired + storeLeftoverKept > 0
                            ? " leftover-retired=" +
                              storeLeftoverRetired.ToString(CultureInfo.InvariantCulture) +
                              " leftover-kept=" +
                              storeLeftoverKept.ToString(CultureInfo.InvariantCulture)
                            : string.Empty) +
                        (plan.DeferredDeletionCount > 0 ? " deferred-containers=" +
                            plan.DeferredDeletionCount.ToString(CultureInfo.InvariantCulture)
                            : string.Empty) +
                        (plan.UnverifiedContainerCount > 0 ? " unverified-containers=" +
                            plan.UnverifiedContainerCount.ToString(CultureInfo.InvariantCulture)
                            : string.Empty) +
                        (plan.UnverifiedContainerCount > 0 && plan.UnprovenContainerCount > 0
                            ? " unproven-containers=" +
                                plan.UnprovenContainerCount.ToString(CultureInfo.InvariantCulture)
                            : string.Empty) +
                        (deferredAckDirectories > 0 ? " deferred-ack-dirs=" +
                            deferredAckDirectories.ToString(CultureInfo.InvariantCulture)
                            : string.Empty));
                    if (plan.DeferredDeletionCount > 0 || plan.UnverifiedContainerCount > 0 ||
                        deferredAckDirectories > 0 || waited)
                        deferred = true;
                }
                else
                {
                    refused++;
                    AddDetail(detail, "store campaign=" + campaign + " apply-refused=" +
                        applyFailure + " removed=" +
                        storeRemoved.ToString(CultureInfo.InvariantCulture) +
                        (storeLeftoverRetired > 0
                            ? " leftover-retired=" +
                              storeLeftoverRetired.ToString(CultureInfo.InvariantCulture)
                            : string.Empty));
                    if (applyFailure == CheckpointRetentionFailure.Superseded)
                    {
                        superseded = true;
                        break;
                    }
                }
            }
            if (superseded)
                return FinishSuperseded(trigger, settings, stores, removed, records, refused,
                    clock, detail, leftoverRetired, leftoverKept);
            lock (LastSync)
                resumeAtStore = stores < preview.Count ? (start + stores) % preview.Count : 0;
            CheckpointAutoRetentionOutcome outcome = refused > 0 || deferred
                ? CheckpointAutoRetentionOutcome.Partial
                : CheckpointAutoRetentionOutcome.Completed;
            return Finish(trigger, outcome, deferred && refused == 0 ? "Deferred" : string.Empty,
                settings, stores, removed, records, refused, clock, detail,
                leftoverRetired, leftoverKept);
        }

        private static CheckpointAutoRetentionRun Finish(CheckpointAutoRetentionTrigger trigger,
            CheckpointAutoRetentionOutcome outcome, string reason,
            CheckpointAutoRetentionSettings settings, int stores, int removed, int records,
            int refused, Func<long> clock, List<string> detail,
            int leftoverRetired = 0, int leftoverKept = 0)
            => new CheckpointAutoRetentionRun(trigger, outcome, reason,
                settings.KeepRecentRevisions, stores, removed, records, refused,
                clock(), detail.ToArray(), DateTime.UtcNow, leftoverRetired, leftoverKept);

        /// <summary>
        /// A load admitted while the run was reading or applying stops the run.
        /// Nothing already deleted is undone; the remaining evidence is retryable.
        /// </summary>
        private static CheckpointAutoRetentionRun FinishSuperseded(
            CheckpointAutoRetentionTrigger trigger, CheckpointAutoRetentionSettings settings,
            int stores, int removed, int records, int refused, Func<long> clock,
            List<string> detail, int leftoverRetired = 0, int leftoverKept = 0)
            => Finish(trigger,
                stores == 0 && removed == 0 && records == 0 && leftoverRetired == 0
                    ? CheckpointAutoRetentionOutcome.Skipped
                    : CheckpointAutoRetentionOutcome.Partial,
                "LoadStarted", settings, stores, removed, records, refused, clock, detail,
                leftoverRetired, leftoverKept);

        /// <summary>A missing gate is open; a faulting gate is closed.</summary>
        private static bool IsStillAdmitted(Func<bool> stillAdmitted)
        {
            if (stillAdmitted == null) return true;
            try { return stillAdmitted(); }
            catch (Exception) { return false; }
        }

        private static Func<long> StartStopwatchClock()
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            return () => stopwatch.ElapsedMilliseconds;
        }

        private static void AddDetail(List<string> detail, string line)
        {
            if (detail.Count < CheckpointAutoRetentionSettings.MaximumDetailLines)
                detail.Add(line);
            else if (!string.Equals(detail[detail.Count - 1], "more=true",
                         StringComparison.Ordinal))
                // The overflow marker replaces the last detail line so the
                // configured cap includes it as well.
                detail[detail.Count - 1] = "more=true";
        }

        private static string ShortCampaign(string text)
            => string.IsNullOrEmpty(text) ? "?" : text.Length > 8 ? text.Substring(0, 8) : text;

        private static void Emit(Action<string> log, CheckpointAutoRetentionRun run)
        {
            if (log == null) return;
            try
            {
                // A run that found nothing to do is still one summary line, so the
                // operator can see that the cleanup ran; it adds no chat line.
                log(run.SummaryLine());
                for (int i = 0; i < run.Detail.Length; i++) log("  " + run.Detail[i]);
            }
            catch (Exception) { /* a logging fault never changes the result */ }
        }

        /// <summary>
        /// The policy and the last run, for the host's <c>/retention</c> review. Never
        /// reads storage.
        /// </summary>
        internal static string[] DescribePolicyAndLastRun(CheckpointAutoRetentionSettings settings)
        {
            if (settings == null) settings = CheckpointAutoRetentionSettings.Default;
            var lines = new List<string>(4)
            {
                "auto-cleanup keep=" + settings.KeepRecentRevisions.ToString(CultureInfo.InvariantCulture) +
                " minimum=" + CheckpointAutoRetentionSettings.MinimumKeepRecentRevisions.ToString(CultureInfo.InvariantCulture) +
                " pins=anchors,receipts,peer-acks,forks,grants" +
                (settings.UsedDefaultBecauseRefused
                    ? " configured=" + settings.RefusedValueText + " refused=true"
                    : string.Empty)
            };
            CheckpointAutoRetentionRun run = Last;
            if (run == null)
            {
                lines.Add("auto-cleanup last-run=none");
                return lines.ToArray();
            }
            lines.Add("auto-cleanup last-" + run.SummaryLine() + " at=" +
                run.UtcNow.ToString("u", CultureInfo.InvariantCulture));
            return lines.ToArray();
        }
    }

    /// <summary>
    /// Queues automatic cleanup runs on a worker so they never sit inside a save.
    /// Requests coalesce: while one is queued or running, a further request of the
    /// same kind is dropped (the running pass already reads the newest state, and
    /// the next publication asks again).
    /// </summary>
    internal sealed class CheckpointAutoRetentionRunner
    {
        private readonly Func<string> catalogRoot;
        private readonly Func<CheckpointAutoRetentionSettings> settings;
        private readonly ICheckpointPublicationFiles files;
        private readonly Action<string> log;
        private readonly Action<Action> schedule;
        private readonly Func<long> elapsedMilliseconds;
        private int queued;

        internal CheckpointAutoRetentionRunner(Func<string> catalogRoot,
            Func<CheckpointAutoRetentionSettings> settings, ICheckpointPublicationFiles files,
            Action<string> log, Action<Action> schedule, Func<long> elapsedMilliseconds = null)
        {
            // Null in production: every run measures itself with a Stopwatch.
            this.elapsedMilliseconds = elapsedMilliseconds;
            this.catalogRoot = catalogRoot ?? throw new ArgumentNullException(nameof(catalogRoot));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.files = files ?? throw new ArgumentNullException(nameof(files));
            this.log = log;
            this.schedule = schedule ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        }

        /// <summary>
        /// Queues one run. Returns false when one is already queued.
        /// <paramref name="stillAdmitted"/> is the lifecycle gate checked before the
        /// run's next store or deletion; null leaves the run ungated.
        /// </summary>
        internal bool Request(CheckpointAutoRetentionTrigger trigger, Func<bool> tryEnter,
            Action leave, Func<bool> stillAdmitted = null)
        {
            if (Interlocked.CompareExchange(ref queued, 1, 0) != 0) return false;
            try
            {
                // The root and the setting are read here, on the requesting thread:
                // both come from game or configuration state the worker must not touch.
                string root = SafeRoot();
                CheckpointAutoRetentionSettings configured = SafeSettings();
                schedule(() =>
                {
                    try
                    {
                        CheckpointAutoRetention.Run(root, configured, files, trigger,
                            tryEnter, leave, log, elapsedMilliseconds, stillAdmitted);
                    }
                    finally
                    {
                        // Keep the single-flight reservation until the run, including
                        // its gate, file and log callbacks, has completely returned.
                        Interlocked.Exchange(ref queued, 0);
                    }
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref queued, 0);
                return false;
            }
            return true;
        }

        private string SafeRoot()
        {
            try { return catalogRoot(); }
            catch (Exception) { return null; }
        }

        private CheckpointAutoRetentionSettings SafeSettings()
        {
            try { return settings() ?? CheckpointAutoRetentionSettings.Default; }
            catch (Exception) { return CheckpointAutoRetentionSettings.Default; }
        }
    }
}
