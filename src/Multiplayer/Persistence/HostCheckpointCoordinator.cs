using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Where the coordinator is in one checkpoint. A finished checkpoint rests at
    /// <see cref="Released"/> or <see cref="Aborted"/>; a committed head whose native
    /// slot is not yet materialized rests at <see cref="Published"/> until a later
    /// request completes it.
    /// </summary>
    internal enum HostCheckpointState : byte
    {
        /// <summary>No checkpoint has started, or admission is still reading.</summary>
        Idle,

        /// <summary>The stopped-save cut is open, ids are reserved and the stopped world is being captured.</summary>
        CutOpen,

        /// <summary>Native bytes and every active member's fresh record are in hand.</summary>
        Captured,

        /// <summary>The candidate is composed and the cut is sealed: the writer gate is released.</summary>
        Composed,

        /// <summary>The typed publisher moved the campaign head.</summary>
        Published,

        /// <summary>The published head's native slot is materialized.</summary>
        Materialized,

        /// <summary>The checkpoint is complete and the coordinator is free.</summary>
        Released,

        /// <summary>The checkpoint did not complete; the cut and the writer gate are released.</summary>
        Aborted
    }

    /// <summary>The one answer every request gets.</summary>
    internal enum HostCheckpointResultKind : byte
    {
        /// <summary>The checkpoint is published and materialized, or an identical one was just completed.</summary>
        Accepted = 1,

        /// <summary>Another checkpoint, or another save cut, holds the host right now. Nothing started.</summary>
        Busy,

        /// <summary>The request itself is refused for a stated reason. Nothing started.</summary>
        Rejected,

        /// <summary>A checkpoint started and stopped at a stated stage.</summary>
        Failed
    }

    /// <summary>Why a request was answered Busy or Rejected.</summary>
    internal enum HostCheckpointReason : byte
    {
        None = 0,

        // Busy.
        InFlight,
        OtherCutOpen,

        // Rejected.
        InvalidRequest,
        CensusUnavailable,
        NotHost,
        SessionMismatch,
        RequesterNotAdmitted,
        NoCampaignHead,
        RateLimited,

        // Rejected by the multiplayer save lane itself (never by the coordinator): the host's
        // EnableMultiplayerTypedSave setting is off.
        SavingDisabled
    }

    /// <summary>
    /// The step a failed checkpoint stopped at. The numbers travel in the save result, so
    /// they never change; the order the coordinator runs the steps in is not the order
    /// of these numbers: GrantTip runs right after Reserve, before Records, and is
    /// closed by a second look after Positions.
    /// </summary>
    internal enum HostCheckpointStage : byte
    {
        None = 0,
        Parent,
        Cut,
        Reserve,
        Records,
        Capture,
        GrantTip,
        Receipts,
        Positions,
        Compose,
        Seal,
        Publish,
        Materialize
    }

    /// <summary>What kind of problem stopped a failed checkpoint.</summary>
    internal enum HostCheckpointCause : byte
    {
        None = 0,

        /// <summary>A seam or the store said no, with a reason.</summary>
        Refused,

        /// <summary>A seam threw.</summary>
        Fault,

        /// <summary>A seam answered with something the coordinator will not use.</summary>
        InvalidOutput,

        /// <summary>The authenticated active roster no longer equals the cut's roster.</summary>
        CensusChanged,

        /// <summary>The accepted session, the host or the local-host fact no longer holds.</summary>
        AuthorityLost,

        /// <summary>The live campaign head is no longer the cut's parent.</summary>
        HeadChanged,

        /// <summary>The checkpoint was aborted or replaced from outside.</summary>
        Aborted
    }

    /// <summary>Why <see cref="HostCheckpointCoordinator.Abort"/> was called.</summary>
    internal enum HostCheckpointAbortReason : byte
    {
        Cancelled = 1,
        Replaced = 2,
        Shutdown = 3
    }

    /// <summary>
    /// How <see cref="HostCheckpointCoordinator.Request"/> would begin for a request, read
    /// without beginning it.
    /// </summary>
    internal enum HostCheckpointPreflight : byte
    {
        /// <summary>It would start a checkpoint, which needs every active member's fresh record.</summary>
        WouldStart = 1,

        /// <summary>It would only finish the native slot a committed head still owes, and capture nothing.</summary>
        CompletesOwedSlot,

        /// <summary>It would answer at once and start nothing: Busy, Rejected or a coalesced Accepted.</summary>
        Answered
    }

    /// <summary>
    /// One any-player Save request, already bound by the caller to an authenticated
    /// admitted sender and the session that sender is in. The coordinator checks both
    /// against its own census; it never trusts the claim.
    /// </summary>
    internal sealed class HostCheckpointRequest
    {
        private HostCheckpointRequest(ulong requesterSteamId, Guid sessionId, Guid newCampaignId)
        {
            RequesterSteamId = requesterSteamId;
            SessionId = sessionId;
            NewCampaignId = newCampaignId;
        }

        internal ulong RequesterSteamId { get; }
        internal Guid SessionId { get; }

        /// <summary>
        /// Empty for a save of the running campaign (a continuation). Otherwise the save is
        /// published as a separate new campaign with this id (a fork of the running head, with
        /// every player's fresh record): the running campaign's head, slot and history are not
        /// written, and the session stays on it.
        /// </summary>
        internal Guid NewCampaignId { get; }

        internal bool IsNewCampaign => NewCampaignId != Guid.Empty;

        internal static bool TryCreate(ulong requesterSteamId, Guid sessionId,
            out HostCheckpointRequest request)
        {
            request = null;
            if (requesterSteamId == 0UL || sessionId == Guid.Empty) return false;
            request = new HostCheckpointRequest(requesterSteamId, sessionId, Guid.Empty);
            return true;
        }

        /// <summary>A request whose save becomes the new campaign <paramref name="newCampaignId"/>.</summary>
        internal static bool TryCreateNewCampaign(ulong requesterSteamId, Guid sessionId,
            Guid newCampaignId, out HostCheckpointRequest request)
        {
            request = null;
            if (requesterSteamId == 0UL || sessionId == Guid.Empty || newCampaignId == Guid.Empty)
                return false;
            request = new HostCheckpointRequest(requesterSteamId, sessionId, newCampaignId);
            return true;
        }
    }

    /// <summary>
    /// The deterministic rate limit and coalescing window, both in milliseconds of the
    /// injected clock. A request is rate limited when less than the minimum interval has
    /// passed since the last checkpoint began; it is answered with the checkpoint just
    /// completed when the live head is still that checkpoint and no more than the
    /// coalescing window has passed since it completed. Zero turns either off.
    /// </summary>
    internal sealed class HostCheckpointPolicy
    {
        internal const long MaximumWindowMilliseconds = 60L * 60L * 1000L;

        private HostCheckpointPolicy(long minimumIntervalMilliseconds,
            long coalesceWindowMilliseconds)
        {
            MinimumIntervalMilliseconds = minimumIntervalMilliseconds;
            CoalesceWindowMilliseconds = coalesceWindowMilliseconds;
        }

        /// <summary>Reviewable starting values; nothing in production uses them yet.</summary>
        internal static HostCheckpointPolicy Default { get; } =
            new HostCheckpointPolicy(5000L, 2000L);

        /// <summary>
        /// Neither limit. The host's own saves use it: they are one authenticated actor's
        /// requests, run one after another on the main thread, and each must capture the
        /// state of its own moment, so none may be answered "too soon" or with the
        /// checkpoint just completed. The limits above are for requests from other players.
        /// </summary>
        internal static HostCheckpointPolicy HostOwnSaves { get; } =
            new HostCheckpointPolicy(0L, 0L);

        internal long MinimumIntervalMilliseconds { get; }
        internal long CoalesceWindowMilliseconds { get; }

        internal static bool TryCreate(long minimumIntervalMilliseconds,
            long coalesceWindowMilliseconds, out HostCheckpointPolicy policy)
        {
            policy = null;
            if (minimumIntervalMilliseconds < 0L ||
                minimumIntervalMilliseconds > MaximumWindowMilliseconds ||
                coalesceWindowMilliseconds < 0L ||
                coalesceWindowMilliseconds > MaximumWindowMilliseconds) return false;
            policy = new HostCheckpointPolicy(minimumIntervalMilliseconds,
                coalesceWindowMilliseconds);
            return true;
        }
    }

    /// <summary>The single result of one request.</summary>
    internal sealed class HostCheckpointResult
    {
        internal const int MaximumDetailCharacters = 560;

        private HostCheckpointResult(HostCheckpointResultKind kind,
            HostCheckpointReason reason, HostCheckpointStage stage,
            HostCheckpointCause cause, string detail, Guid operationId,
            CampaignRevisionReference head, bool coalesced, bool completedPending,
            long retryAfterMilliseconds, int retiredAppends, bool retirementComplete,
            CompleteCheckpointAdmissionFailure admissionFailure,
            CheckpointPublicationFailure publicationFailure,
            CheckpointStagingFailure stagingFailure)
        {
            Kind = kind;
            Reason = reason;
            Stage = stage;
            Cause = cause;
            Detail = Bound(detail);
            OperationId = operationId;
            Head = head;
            Coalesced = coalesced;
            CompletedPendingMaterialization = completedPending;
            RetryAfterMilliseconds = retryAfterMilliseconds;
            RetiredAppends = retiredAppends;
            RetirementComplete = retirementComplete;
            AdmissionFailure = admissionFailure;
            PublicationFailure = publicationFailure;
            StagingFailure = stagingFailure;
        }

        internal HostCheckpointResultKind Kind { get; }
        internal HostCheckpointReason Reason { get; }
        internal HostCheckpointStage Stage { get; }
        internal HostCheckpointCause Cause { get; }

        /// <summary>Short bounded text from the refusing check; never payload content.</summary>
        internal string Detail { get; }

        /// <summary>The fresh operation id the attempt reserved; empty when none was reserved.</summary>
        internal Guid OperationId { get; }

        /// <summary>
        /// Accepted: the head the answer is about. Failed at Materialize: the committed
        /// head that still owes its native slot. Otherwise null.
        /// </summary>
        internal CampaignRevisionReference Head { get; }

        /// <summary>Accepted without starting a checkpoint: an identical one had just completed.</summary>
        internal bool Coalesced { get; }

        /// <summary>Accepted by materializing the slot a committed head still owed.</summary>
        internal bool CompletedPendingMaterialization { get; }

        internal long RetryAfterMilliseconds { get; }
        internal int RetiredAppends { get; }

        /// <summary>False when the head committed but retiring its covered grant appends failed.</summary>
        internal bool RetirementComplete { get; }

        internal CompleteCheckpointAdmissionFailure AdmissionFailure { get; }
        internal CheckpointPublicationFailure PublicationFailure { get; }
        internal CheckpointStagingFailure StagingFailure { get; }

        internal bool IsAccepted => Kind == HostCheckpointResultKind.Accepted;

        /// <summary>
        /// Accepted for a new-campaign request: the native slot the new campaign was written to.
        /// Empty for a save of the running campaign.
        /// </summary>
        internal string NewCampaignSlot { get; private set; } = string.Empty;

        internal bool IsNewCampaign => NewCampaignSlot.Length != 0;

        internal static HostCheckpointResult AcceptedNewCampaign(CampaignRevisionReference head,
            Guid operationId, string slotName)
        {
            HostCheckpointResult result = Accepted(head, operationId, false, false, 0, true);
            result.NewCampaignSlot = slotName ?? string.Empty;
            return result;
        }

        internal static HostCheckpointResult Accepted(CampaignRevisionReference head,
            Guid operationId, bool coalesced, bool completedPending, int retiredAppends,
            bool retirementComplete)
            => new HostCheckpointResult(HostCheckpointResultKind.Accepted,
                HostCheckpointReason.None, HostCheckpointStage.None,
                HostCheckpointCause.None, null, operationId, head, coalesced, completedPending,
                0L, retiredAppends, retirementComplete,
                CompleteCheckpointAdmissionFailure.None, CheckpointPublicationFailure.None,
                CheckpointStagingFailure.None);

        internal static HostCheckpointResult Busy(HostCheckpointReason reason)
            => new HostCheckpointResult(HostCheckpointResultKind.Busy, reason,
                HostCheckpointStage.None, HostCheckpointCause.None, null, Guid.Empty, null,
                false, false, 0L, 0, true, CompleteCheckpointAdmissionFailure.None,
                CheckpointPublicationFailure.None, CheckpointStagingFailure.None);

        internal static HostCheckpointResult Rejected(HostCheckpointReason reason,
            long retryAfterMilliseconds = 0L)
            => new HostCheckpointResult(HostCheckpointResultKind.Rejected, reason,
                HostCheckpointStage.None, HostCheckpointCause.None, null, Guid.Empty, null,
                false, false, retryAfterMilliseconds, 0, true,
                CompleteCheckpointAdmissionFailure.None, CheckpointPublicationFailure.None,
                CheckpointStagingFailure.None);

        internal static HostCheckpointResult Failed(HostCheckpointStage stage,
            HostCheckpointCause cause, string detail, Guid operationId,
            CampaignRevisionReference committedHead,
            CompleteCheckpointAdmissionFailure admissionFailure,
            CheckpointPublicationFailure publicationFailure,
            CheckpointStagingFailure stagingFailure)
            => new HostCheckpointResult(HostCheckpointResultKind.Failed,
                HostCheckpointReason.None, stage, cause, detail, operationId, committedHead,
                false, false, 0L, 0, true, admissionFailure, publicationFailure,
                stagingFailure);

        private static string Bound(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var clean = new StringBuilder(Math.Min(text.Length, MaximumDetailCharacters));
            for (int i = 0; i < text.Length && clean.Length < MaximumDetailCharacters; i++)
                clean.Append(char.IsControl(text[i]) ? ' ' : text[i]);
            return clean.ToString();
        }
    }

    /// <summary>
    /// The host-side coordinator of one typed continuation checkpoint, as a state
    /// machine over injected seams. One request runs the whole path or is answered
    /// without starting anything:
    /// <list type="number">
    /// <item>Admission reads the census, the live head, any committed head still owed its
    /// native slot, then the coalescing window and the rate limit. Busy, Rejected and
    /// coalesced answers change nothing.</item>
    /// <item>It reopens the exact parent, opens the stopped-save cut against the census,
    /// reserves a fresh operation id and, under the cut's writer scope, reads the one
    /// exact grant tip of the parent head, then collects every active member's own fresh
    /// record (whose grant receipts and artifact rows must resolve in that tip) and the
    /// native bytes, the receipts interval and the positions. After the last stage that
    /// can run game callbacks it reads the tip again and refuses if the parent head, the
    /// pending append count or the encoded obligations changed.</item>
    /// <item>It composes the candidate from that same tip, seals the cut (which releases the writer gate) and
    /// hands the sealed cut, the typed admission and the authority fence to the typed
    /// publisher, then materializes the published head.</item>
    /// </list>
    /// After every seam call the census, the accepted session, the host and the live head
    /// are read again; a change refuses the checkpoint. Any failure, abort or replacement
    /// releases the cut and the writer gate before the result is returned, and a refused
    /// attempt is never retried under its operation id.
    /// <para>
    /// A committed head is never withdrawn. If its materialization fails, the machine
    /// rests at <see cref="HostCheckpointState.Published"/> and the next request
    /// completes that materialization first, or discovers a newer head superseded it.
    /// </para>
    /// <para>
    /// This is a single-threaded main-thread machine: a concurrent or re-entrant request
    /// is answered Busy, and <see cref="Abort"/> from another thread only flags the
    /// attempt. It has no production caller, no wire message and no game type.
    /// </para>
    /// </summary>
    internal sealed class HostCheckpointCoordinator
    {
        private const int MaximumRecordedTransitions = 16;
        private const long UnsetMilliseconds = long.MinValue;

        private readonly object sync = new object();
        private readonly HostCheckpointSeams seams;
        private readonly HostCheckpointPolicy policy;
        private readonly string storeRoot;
        private readonly Func<long> nowMilliseconds;
        private readonly Func<Guid> newOperationId;
        private readonly List<HostCheckpointState> transitions = new List<HostCheckpointState>();

        private HostCheckpointState state = HostCheckpointState.Idle;
        private bool inFlight;
        private bool maintenance;
        // Set while a save (or the service's retirement) has asked the cleanup that holds the
        // maintenance slot to stop. A stopping cleanup no longer holds ordinary writers, and the
        // waits of every save that meets it end when the slot is released.
        private bool maintenanceStopRequested;
        private int maintenanceStopWaitMilliseconds = DefaultMaintenanceStopWaitMilliseconds;
        // Covers the part of a record round that must finish before it can publish its
        // current Open. Retention and standalone requests share this admission lock, so
        // callbacks in preflight/census/interval inspection cannot admit cleanup halfway
        // through opening a round.
        private bool recordRoundOpening;
        private Run current;
        private long lastStartMilliseconds = UnsetMilliseconds;
        private CampaignRevisionReference acceptedHead;
        private Guid acceptedOperation;
        private long acceptedMilliseconds;
        private CampaignRevisionReference pendingHead;
        private Guid pendingOperation;

        private HostCheckpointCoordinator(HostCheckpointSeams ownedSeams,
            HostCheckpointPolicy ownedPolicy, string root, Func<long> clock,
            Func<Guid> operationIds)
        {
            seams = ownedSeams;
            policy = ownedPolicy;
            storeRoot = root;
            nowMilliseconds = clock;
            newOperationId = operationIds;
        }

        /// <summary>
        /// Builds a coordinator over one publication store root. The clock is a
        /// monotonic millisecond counter and the id source must return a fresh id every
        /// time; both default to the real ones.
        /// </summary>
        internal static bool TryCreate(HostCheckpointSeams seams, HostCheckpointPolicy policy,
            string storeRoot, Func<long> nowMilliseconds, Func<Guid> newOperationId,
            out HostCheckpointCoordinator coordinator)
        {
            coordinator = null;
            if (seams == null || !seams.IsComplete || policy == null ||
                string.IsNullOrWhiteSpace(storeRoot)) return false;
            if (nowMilliseconds == null)
            {
                Stopwatch clock = Stopwatch.StartNew();
                nowMilliseconds = () => clock.ElapsedMilliseconds;
            }
            coordinator = new HostCheckpointCoordinator(seams.Copy(), policy, storeRoot,
                nowMilliseconds, newOperationId ?? Guid.NewGuid);
            return true;
        }

        internal HostCheckpointState State
        {
            get { lock (sync) return state; }
        }

        /// <summary>True from the moment a request is admitted to run until its result is returned.</summary>
        internal bool IsInFlight
        {
            get { lock (sync) return inFlight; }
        }

        /// <summary>
        /// The longest a save waits, on the calling thread, for a running cleanup to end after it has
        /// been asked to stop (the same bound as a load waiting for the startup cleanup).
        /// </summary>
        internal const int DefaultMaintenanceStopWaitMilliseconds = 5000;

        /// <summary>
        /// The wait a save grants a stopping cleanup; a negative value is zero. Production keeps the
        /// default; a test that holds the maintenance slot on the saving thread sets it to 0 or a few
        /// milliseconds so the wait does not run its whole bound.
        /// </summary>
        internal int MaintenanceStopWaitMilliseconds
        {
            get { lock (sync) return maintenanceStopWaitMilliseconds; }
            set { lock (sync) maintenanceStopWaitMilliseconds = value < 0 ? 0 : value; }
        }

        /// <summary>True while automatic cleanup holds the store (slice A22), stopping or not.</summary>
        internal bool IsInMaintenance
        {
            get { lock (sync) return maintenance; }
        }

        /// <summary>
        /// True while automatic cleanup holds the store and nobody has asked it to stop. This is the
        /// cleanup's own lifecycle gate and the part of it that holds ordinary writers: a cleanup that
        /// was asked to stop ends before its next deletion, so it no longer refuses a writer.
        /// </summary>
        internal bool IsInMaintenanceNotStopping
        {
            get { lock (sync) return maintenance && !maintenanceStopRequested; }
        }

        /// <summary>
        /// Claims the store for automatic checkpoint cleanup. It succeeds only while
        /// nothing is in flight and no committed head owes its native slot, and while
        /// it is held a request that does not stop it in time is answered Busy, so a save
        /// cannot start under the cleanup's lease. It is not a checkpoint: no state changes,
        /// no cut opens.
        /// </summary>
        internal bool TryBeginMaintenance()
        {
            lock (sync)
            {
                if (inFlight || maintenance || recordRoundOpening || pendingHead != null) return false;
                maintenance = true;
                maintenanceStopRequested = false;
                return true;
            }
        }

        /// <summary>
        /// Asks the cleanup that holds the maintenance slot to stop before its next deletion. False
        /// when no cleanup holds it. It does not wait: the cleanup's own gate reads
        /// <see cref="IsInMaintenanceNotStopping"/> and ends the run.
        /// </summary>
        internal bool RequestMaintenanceStop()
        {
            lock (sync)
            {
                if (!maintenance) return false;
                maintenanceStopRequested = true;
                return true;
            }
        }

        /// <summary>
        /// Asks a running cleanup to stop and waits, at most <see cref="MaintenanceStopWaitMilliseconds"/>,
        /// for it to release the slot. True when no cleanup holds the slot on return. The wait is under
        /// the coordinator's own lock, so a request that follows it claims atomically.
        /// </summary>
        internal bool StopMaintenanceAndWait()
        {
            lock (sync) return StopMaintenanceAndWaitLocked();
        }

        // The caller holds sync. Monitor.Wait releases it, so the cleanup's EndMaintenance and its gate
        // reads are never blocked by the waiter; a slot claimed again by a later cleanup is asked to stop
        // as well, inside the same bound.
        private bool StopMaintenanceAndWaitLocked()
        {
            if (!maintenance) return true;
            maintenanceStopRequested = true;
            Stopwatch waited = Stopwatch.StartNew();
            while (maintenance)
            {
                long remaining = maintenanceStopWaitMilliseconds - waited.ElapsedMilliseconds;
                if (remaining <= 0) return false;
                Monitor.Wait(sync, (int)Math.Min(remaining, int.MaxValue));
                // A cleanup that claimed the slot again meanwhile (TryBeginMaintenance cleared the flag) is
                // asked too. Production cannot reach this: the runner is single-flight and a new run needs
                // a publication or a startup, neither of which runs while the main thread waits here.
                if (maintenance) maintenanceStopRequested = true;
            }
            return true;
        }

        /// <summary>
        /// Reserves the coordinator while a record round performs preflight and binds its
        /// census, head, parent records, and interval writer. Retention cannot enter until
        /// the round either publishes its current Open or returns without opening. A cleanup that
        /// holds the store is asked to stop first and waited for, within the same bound as a request,
        /// but only for a requester the census admits (the same guard as <see cref="Request"/>): any
        /// other requester, or none, meets the maintenance slot as before and the answer is Busy.
        /// </summary>
        internal bool TryBeginRecordRoundOpening(HostCheckpointRequest request)
        {
            // Judged before the lock, and only while a cleanup holds the slot, as in Request.
            bool mayStopCleanup = IsInMaintenance && IsAdmittedRequester(request);
            lock (sync)
            {
                // A cleanup that holds the store is asked to stop and waited for (under this lock, so the
                // claim below is atomic with the wait); one that does not stop in time leaves the answer Busy.
                if (mayStopCleanup && maintenance) StopMaintenanceAndWaitLocked();
                if (inFlight || maintenance || recordRoundOpening) return false;
                recordRoundOpening = true;
                return true;
            }
        }

        /// <summary>Releases the reservation taken by <see cref="TryBeginRecordRoundOpening"/>.</summary>
        internal void EndRecordRoundOpening()
        {
            lock (sync) recordRoundOpening = false;
        }

        internal void EndMaintenance()
        {
            lock (sync)
            {
                maintenance = false;
                maintenanceStopRequested = false;
                Monitor.PulseAll(sync);
            }
        }

        /// <summary>True while a committed head still owes its native slot.</summary>
        internal bool HasPendingMaterialization
        {
            get { lock (sync) return pendingHead != null; }
        }

        internal CampaignRevisionReference PendingMaterializationHead
        {
            get { lock (sync) return pendingHead; }
        }

        /// <summary>The operation id the running attempt reserved; empty before the reservation.</summary>
        internal Guid CurrentOperationId
        {
            get
            {
                lock (sync) return current == null ? Guid.Empty : current.OperationId;
            }
        }

        /// <summary>
        /// Called as each stage of a checkpoint begins, before the stage does any work.
        /// It is for diagnostics and for tests that must act between two stages; an
        /// exception it throws is ignored.
        /// </summary>
        internal Action<HostCheckpointStage> StageObserver { get; set; }

        /// <summary>The states entered since the last request that started a checkpoint.</summary>
        internal HostCheckpointState[] CopyTransitions()
        {
            lock (sync) return transitions.ToArray();
        }

        /// <summary>
        /// Runs one request to its single result. The caller supplies an authenticated
        /// sender and its session; everything else is read from the seams.
        /// </summary>
        internal HostCheckpointResult Request(HostCheckpointRequest request)
            => Request(request, fromRecordRoundOpening: false);

        /// <summary>Runs the owed-slot completion while its record-round opening reservation is held.</summary>
        internal HostCheckpointResult RequestFromRecordRoundOpening(HostCheckpointRequest request)
            => Request(request, fromRecordRoundOpening: true);

        private HostCheckpointResult Request(HostCheckpointRequest request, bool fromRecordRoundOpening)
        {
            if (request == null || request.RequesterSteamId == 0UL ||
                request.SessionId == Guid.Empty)
                return HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest);

            // Only a request that the census admits (an actor of the accepted session, judged on the
            // host) may end a running cleanup. Any other request meets the maintenance slot as before: Busy.
            // The census is read only while a cleanup holds the slot, and before the lock is taken.
            bool mayStopCleanup = !fromRecordRoundOpening && IsInMaintenance &&
                IsAdmittedRequester(request);

            Run run;
            lock (sync)
            {
                // A save asks a running cleanup to stop and waits for it, under this lock, so the claim
                // below is atomic with the wait. A cleanup that does not stop in time is answered Busy.
                if (mayStopCleanup && maintenance) StopMaintenanceAndWaitLocked();
                if (inFlight || maintenance || (recordRoundOpening && !fromRecordRoundOpening) ||
                    (fromRecordRoundOpening && !recordRoundOpening))
                    return HostCheckpointResult.Busy(HostCheckpointReason.InFlight);
                inFlight = true;
                run = new Run { OwnerThreadId = Thread.CurrentThread.ManagedThreadId };
                current = run;
            }

            HostCheckpointResult result = null;
            try
            {
                result = Execute(run, request);
            }
            catch (Exception ex)
            {
                result = Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "unexpected " + ex.GetType().Name);
            }
            finally
            {
                Finish(run, result);
            }
            return result;
        }

        // The first four checks of Admit and nothing else: the host asking for its own session.
        private bool IsAdmittedRequester(HostCheckpointRequest request)
            => request != null && TryReadCensus(out HostCheckpointCensus census) && census.LocalIsHost &&
               census.LocalActorSteamId == census.HostSteamId &&
               request.SessionId == census.AcceptedSessionId &&
               census.ContainsActor(request.RequesterSteamId);

        /// <summary>
        /// Aborts or replaces the checkpoint in flight. Before the head commits this
        /// releases the cut and the writer gate at once when called on the checkpoint's
        /// own thread, and the checkpoint then ends as Failed(Aborted). Once the head has
        /// committed nothing can be withdrawn, so this returns false and the checkpoint
        /// completes.
        /// </summary>
        internal bool Abort(HostCheckpointAbortReason reason)
        {
            Run run;
            lock (sync)
            {
                run = current;
                if (!inFlight || run == null || state == HostCheckpointState.Published ||
                    state == HostCheckpointState.Materialized) return false;
                run.AbortRequested = true;
                run.AbortReason = reason;
            }
            if (Thread.CurrentThread.ManagedThreadId == run.OwnerThreadId)
                run.AbortCut();
            return true;
        }

        /// <summary>
        /// Reads how <see cref="Request"/> would begin for this request without beginning
        /// it: the same checks in the same order, no claim, no cut, no id, and no change to
        /// the machine, its clock stamps or its rest. A record round asks it before it
        /// freezes anyone, so a request that would be answered at once costs nobody a
        /// freeze. It is advice only: <see cref="Request"/> reads the world again and its
        /// answer is the one that counts.
        /// </summary>
        internal HostCheckpointPreflight Preflight(HostCheckpointRequest request,
            out HostCheckpointResult answer)
        {
            answer = null;
            if (request == null || request.RequesterSteamId == 0UL ||
                request.SessionId == Guid.Empty)
            {
                answer = HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest);
                return HostCheckpointPreflight.Answered;
            }
            lock (sync)
            {
                if (inFlight || maintenance)
                {
                    answer = HostCheckpointResult.Busy(HostCheckpointReason.InFlight);
                    return HostCheckpointPreflight.Answered;
                }
            }

            long now = nowMilliseconds();
            HostCheckpointResult refused = Admit(request, out _, out CampaignRevisionReference head);
            if (refused != null)
            {
                answer = refused;
                return HostCheckpointPreflight.Answered;
            }
            if (request.IsNewCampaign)
            {
                // Never coalesced and never an owed slot of the running campaign (see Execute).
                if (!seams.CanSaveAsNewCampaign || request.NewCampaignId == head.CampaignId)
                {
                    answer = HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest);
                    return HostCheckpointPreflight.Answered;
                }
                HostCheckpointResult limited = AnswerRateLimit(now);
                if (limited != null)
                {
                    answer = limited;
                    return HostCheckpointPreflight.Answered;
                }
                return HostCheckpointPreflight.WouldStart;
            }
            CampaignRevisionReference owed;
            lock (sync) owed = pendingHead;
            if (owed != null && owed.Equals(head)) return HostCheckpointPreflight.CompletesOwedSlot;
            HostCheckpointResult answered = AnswerWithoutStarting(head, now);
            if (answered != null)
            {
                answer = answered;
                return HostCheckpointPreflight.Answered;
            }
            return HostCheckpointPreflight.WouldStart;
        }

        // ------------------------------------------------------------------------
        // Admission and the pipeline

        private HostCheckpointResult Execute(Run run, HostCheckpointRequest request)
        {
            long now = nowMilliseconds();

            HostCheckpointResult refused = Admit(request, out HostCheckpointCensus census,
                out CampaignRevisionReference head);
            if (refused != null) return refused;
            run.Census = census;
            run.Head = head;

            // A save as a new campaign writes nothing of the running campaign: the slot the
            // running campaign may still owe is left to its own next save, and an earlier save of
            // the running campaign never stands in for it.
            if (request.IsNewCampaign)
            {
                if (!seams.CanSaveAsNewCampaign || request.NewCampaignId == head.CampaignId)
                    return HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest);
                run.NewCampaignId = request.NewCampaignId;
                HostCheckpointResult limited = AnswerRateLimit(now);
                if (limited != null) return limited;
                StartRun(run, now);
                return RunPipeline(run);
            }

            // A committed head that still owes its native slot comes first. A newer
            // head means another publication owns the slot now.
            CampaignRevisionReference owed;
            lock (sync) owed = pendingHead;
            if (owed != null)
            {
                if (owed.Equals(head)) return CompleteOwedMaterialization(run);
                lock (sync)
                {
                    Transition(HostCheckpointState.Aborted);
                    pendingHead = null;
                    pendingOperation = Guid.Empty;
                }
            }

            HostCheckpointResult answered = AnswerWithoutStarting(head, now);
            if (answered != null) return answered;

            StartRun(run, now);
            return RunPipeline(run);
        }

        private void StartRun(Run run, long now)
        {
            lock (sync)
            {
                run.PreviousStartMilliseconds = lastStartMilliseconds;
                run.PreviousState = state;
                run.PreviousTransitions = transitions.ToArray();
                lastStartMilliseconds = now;
                if (state == HostCheckpointState.Released || state == HostCheckpointState.Aborted)
                    state = HostCheckpointState.Idle;
                transitions.Clear();
                run.Started = true;
            }
        }

        // The sender, the session and the host against the census, then the live head.
        // It reads and changes nothing; it answers the Rejected result, or null to go on.
        private HostCheckpointResult Admit(HostCheckpointRequest request,
            out HostCheckpointCensus census, out CampaignRevisionReference head)
        {
            head = null;
            if (!TryReadCensus(out census))
                return HostCheckpointResult.Rejected(HostCheckpointReason.CensusUnavailable);
            if (!census.LocalIsHost || census.LocalActorSteamId != census.HostSteamId)
                return HostCheckpointResult.Rejected(HostCheckpointReason.NotHost);
            if (request.SessionId != census.AcceptedSessionId)
                return HostCheckpointResult.Rejected(HostCheckpointReason.SessionMismatch);
            if (!census.ContainsActor(request.RequesterSteamId))
                return HostCheckpointResult.Rejected(HostCheckpointReason.RequesterNotAdmitted);
            head = ReadLiveHead();
            if (head == null)
                return HostCheckpointResult.Rejected(HostCheckpointReason.NoCampaignHead);
            return null;
        }

        // The two answers that start nothing once the request is admitted: the checkpoint
        // just completed (coalesced) and the rate limit. Null means a checkpoint may start.
        private HostCheckpointResult AnswerWithoutStarting(CampaignRevisionReference head, long now)
        {
            CampaignRevisionReference recent;
            Guid recentOperation;
            long recentAt;
            lock (sync)
            {
                recent = acceptedHead;
                recentOperation = acceptedOperation;
                recentAt = acceptedMilliseconds;
            }
            if (recent != null && policy.CoalesceWindowMilliseconds > 0L &&
                recent.Equals(head) && Elapsed(now, recentAt) <= policy.CoalesceWindowMilliseconds)
                return HostCheckpointResult.Accepted(recent, recentOperation, true, false, 0, true);
            return AnswerRateLimit(now);
        }

        // The rate limit alone: null when a checkpoint may start.
        private HostCheckpointResult AnswerRateLimit(long now)
        {
            long started;
            lock (sync) started = lastStartMilliseconds;
            if (started != UnsetMilliseconds && policy.MinimumIntervalMilliseconds > 0L)
            {
                long elapsed = Elapsed(now, started);
                if (elapsed < policy.MinimumIntervalMilliseconds)
                    return HostCheckpointResult.Rejected(HostCheckpointReason.RateLimited,
                        policy.MinimumIntervalMilliseconds - elapsed);
            }
            return null;
        }

        private HostCheckpointResult RunPipeline(Run run)
        {
            HostCheckpointResult stop;
            if ((stop = OpenParent(run)) != null) return stop;
            if ((stop = OpenCut(run)) != null) return stop;
            if ((stop = Reserve(run)) != null) return stop;
            // The one grant tip of the attempt is read before any record is prepared, so
            // every record is derived from or checked against it, and it is read once more
            // after the last callback-capable stage that precedes the compose.
            if ((stop = ReadGrantTip(run)) != null) return stop;
            if ((stop = CollectRecords(run)) != null) return stop;
            if ((stop = CaptureNative(run)) != null) return stop;
            Transition(HostCheckpointState.Captured);
            if ((stop = run.IsNewCampaign ? BootstrapReceipts(run) : CloseReceipts(run)) != null)
                return stop;
            if ((stop = BuildPositions(run)) != null) return stop;
            if ((stop = RecheckGrantTip(run)) != null) return stop;
            if ((stop = Compose(run)) != null) return stop;
            if ((stop = Seal(run)) != null) return stop;
            Transition(HostCheckpointState.Composed);
            if ((stop = Publish(run)) != null) return stop;
            Transition(HostCheckpointState.Published);
            if ((stop = run.IsNewCampaign ? InstallNewCampaign(run)
                    : Materialize(run, run.PublishedHead)) != null) return stop;
            Transition(HostCheckpointState.Materialized);
            Transition(HostCheckpointState.Released);

            // The running campaign did not move: its accepted head (the coalescing answer) stays.
            if (run.IsNewCampaign)
                return HostCheckpointResult.AcceptedNewCampaign(run.PublishedHead, run.OperationId,
                    run.NewCampaignSlot);

            lock (sync)
            {
                acceptedHead = run.PublishedHead;
                acceptedOperation = run.OperationId;
                acceptedMilliseconds = nowMilliseconds();
            }
            return HostCheckpointResult.Accepted(run.PublishedHead, run.OperationId, false,
                false, run.Outcome == null ? 0 : run.Outcome.RetiredAppends,
                run.Outcome == null || run.Outcome.RetirementComplete);
        }

        private HostCheckpointResult CompleteOwedMaterialization(Run run)
        {
            lock (sync)
            {
                transitions.Clear();
                run.Started = true;
                run.OperationId = pendingOperation;
            }
            run.PublishedHead = run.Head;
            HostCheckpointResult stop = Materialize(run, run.Head);
            if (stop != null) return stop;
            Transition(HostCheckpointState.Materialized);
            Transition(HostCheckpointState.Released);
            lock (sync)
            {
                acceptedHead = run.Head;
                acceptedOperation = run.OperationId;
                acceptedMilliseconds = nowMilliseconds();
            }
            return HostCheckpointResult.Accepted(run.Head, run.OperationId, false, true, 0, true);
        }

        // ------------------------------------------------------------------------
        // Stages. Each returns null to continue or the failed result to stop with.

        private HostCheckpointResult OpenParent(Run run)
        {
            Enter(run, HostCheckpointStage.Parent);
            IHostCheckpointParent parent = null;
            try
            {
                string refusal;
                bool opened;
                try { opened = seams.Parents.TryOpen(run.Head, out parent, out refusal); }
                catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the parent source threw"); }
                if (!opened || parent == null)
                    return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);

                CheckpointManifest manifest = parent.Manifest;
                if (manifest == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference reference, out _) ||
                    !reference.Equals(run.Head))
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                        "the reopened parent is not the live head");
                run.ParentManifest = manifest;
                run.ActiveParentRecords = new byte[run.Census.RosterCount][];

                // Every enrolled character that is not active is carried exactly.
                for (int i = 0; i < manifest.CharacterCount; i++)
                {
                    CheckpointCharacterReference descriptor = manifest.GetCharacter(i);
                    if (run.Census.ContainsActor(descriptor.SteamId))
                    {
                        // An active member is re-recorded by its own source later; that
                        // source may need what the parent holds for it, so it is handed
                        // over only when it is exactly the record the descriptor names.
                        if (parent.TryReadCharacterRecord(descriptor.SteamId,
                                out byte[] activeBytes) &&
                            CompleteCheckpointCharacterRecord.TryCreate(activeBytes,
                                out CompleteCheckpointCharacterRecord activeParent, out _) &&
                            activeParent.Reference.Equals(descriptor))
                            run.ActiveParentRecords[
                                run.Census.IndexOfActor(descriptor.SteamId)] = activeBytes;
                        continue;
                    }
                    if (!parent.TryReadCharacterRecord(descriptor.SteamId, out byte[] bytes) ||
                        !CompleteCheckpointCharacterRecord.TryCreate(bytes,
                            out CompleteCheckpointCharacterRecord retained, out _) ||
                        !retained.Reference.Equals(descriptor))
                        return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                            "a retained record could not be carried exactly");
                    run.Carried.Add(retained);
                }
                return Revalidate(run);
            }
            finally
            {
                if (parent != null)
                {
                    try { parent.Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        private HostCheckpointResult OpenCut(Run run)
        {
            Enter(run, HostCheckpointStage.Cut);
            CampaignLineage lineage;
            if (run.IsNewCampaign)
            {
                // A new campaign: its own id, revision 1, whose parent is the exact running head.
                if (!CampaignLineage.TryFork(run.NewCampaignId, run.Head, out lineage, out _))
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        "the head cannot be forked");
            }
            else if (!CampaignLineage.TryContinue(run.Head, out lineage, out _))
                return Fail(run, run.Stage, HostCheckpointCause.Refused,
                    "the head cannot be continued");
            run.Lineage = lineage;

            HostCheckpointCensus census = run.Census;
            StoppedSaveCut cut;
            StoppedSaveCutFailure cutFailure;
            bool opened;
            try
            {
                opened = StoppedSaveCut.TryOpen(run.Head.CampaignId, run.Head,
                    run.ParentManifest, census.HostSteamId, census.LocalActorSteamId,
                    census.LocalIsHost, census.AcceptedSessionId, census.CopyRoster(),
                    () => IsPassivelyCurrent(run), ReadLiveHead, ReadHostSteamId,
                    out cut, out cutFailure);
            }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault, "opening the cut threw");
            }
            if (!opened)
            {
                if (cutFailure == StoppedSaveCutFailure.CutInProgress)
                {
                    // Another save cut holds the writer gate. Nothing was ours, so this
                    // attempt never counted against the rate limit and the machine
                    // keeps the rest and the record of its last run.
                    lock (sync)
                    {
                        lastStartMilliseconds = run.PreviousStartMilliseconds;
                        state = run.PreviousState;
                        transitions.Clear();
                        transitions.AddRange(run.PreviousTransitions);
                    }
                    run.Started = false;
                    return HostCheckpointResult.Busy(HostCheckpointReason.OtherCutOpen);
                }
                return Fail(run, run.Stage, CauseOfCut(run, cutFailure), "cut " + cutFailure);
            }
            run.Cut = cut;
            Transition(HostCheckpointState.CutOpen);
            return null;
        }

        private HostCheckpointResult Reserve(Run run)
        {
            Enter(run, HostCheckpointStage.Reserve);
            Guid operation;
            try { operation = newOperationId(); }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the operation id source threw"); }
            if (operation == Guid.Empty)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput, "no operation id");
            run.OperationId = operation;

            // The stage id is the operation id, exactly as the publisher derives it, so
            // the publisher's own reservation is an exact retry of this one.
            // A new campaign reserves its own id, with the running head as both the selected
            // parent and the observed source head (the fork route's own reservation).
            CheckpointPublicationFailure failure;
            bool reserved = run.IsNewCampaign
                ? CheckpointPublicationStore.TryReserveBeforeCapture(storeRoot,
                    run.NewCampaignId, operation, operation, CampaignLineageKind.Fork,
                    run.Head, run.Head, out _, out failure)
                : CheckpointPublicationStore.TryReserveBeforeCapture(storeRoot,
                    run.Head.CampaignId, operation, operation, CampaignLineageKind.Continue,
                    run.Head, null, out _, out failure);
            if (!reserved)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "reservation " + failure);

            run.Context = new HostCheckpointContext(run.Census, run.Head, operation,
                () => IsPassivelyCurrent(run));
            if (!run.Cut.TryEnterWriter(out StoppedSaveCut.WriterScope scope))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "the cut would not admit its own writer");
            run.Scope = scope;
            return Revalidate(run);
        }

        private HostCheckpointResult CollectRecords(Run run)
        {
            Enter(run, HostCheckpointStage.Records);
            HostCheckpointCensus census = run.Census;
            for (int i = 0; i < census.RosterCount; i++)
            {
                ulong actor = census.GetRosterMember(i);
                CheckpointCharacterReference parentRecord = null;
                bool enrolled = run.ParentManifest.TryGetCharacter(actor, out parentRecord);
                ulong expected = enrolled ? parentRecord.Revision + 1UL : 1UL;
                var query = new HostCheckpointMemberQuery(run.Context, actor, parentRecord,
                    expected, run.ActiveParentRecords[i]);

                byte[] bytes;
                string refusal;
                bool prepared;
                try { prepared = seams.Records.TryPrepare(query, out bytes, out refusal); }
                catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the record source threw"); }
                HostCheckpointResult stale = Revalidate(run);
                if (stale != null) return stale;
                if (!prepared)
                    return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);

                // The record must be this member's own and exactly one revision on; the
                // host's record never stands in for another member, and a record that
                // did not advance is stale state, not a save.
                if (!CompleteCheckpointCharacterRecord.TryCreate(bytes,
                        out CompleteCheckpointCharacterRecord record, out _) ||
                    record.SteamId != actor || record.Revision != expected)
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                        "a member's record is not its own fresh record");

                // The record's grant receipts and artifact rows must resolve in the one
                // tip this attempt reads, before anything is captured or cut-recorded.
                if (!TryValidateRecordAgainstTip(bytes, run.GrantTip, actor, out string tipRefusal))
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput, tipRefusal);
                if (!run.Cut.TryRecordMember(record.Reference,
                        out StoppedSaveCutFailure recordFailure))
                    return Fail(run, run.Stage, CauseOfCut(run, recordFailure),
                        "cut " + recordFailure);
                run.Active.Add(record);
            }
            return null;
        }

        private HostCheckpointResult CaptureNative(Run run)
        {
            Enter(run, HostCheckpointStage.Capture);
            HostCheckpointNativeCapture capture;
            string refusal;
            bool captured;
            try { captured = seams.Capture.TryCapture(run.Context, out capture, out refusal); }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the native capture threw"); }
            HostCheckpointResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!captured)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);
            if (capture == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the native capture produced nothing");
            run.NativeCapture = capture;
            return null;
        }

        // The grant tip is read once at the head of the attempt. Its read takes a store
        // lease, so it is a call between stages and never part of a fence.
        private HostCheckpointResult ReadGrantTip(Run run)
        {
            Enter(run, HostCheckpointStage.GrantTip);
            HostCheckpointResult stop = ReadTipOnce(run, out CampaignGrantTip tip);
            if (stop != null) return stop;
            run.GrantTip = tip;
            // From here on every seam is told this tip with the rest of the attempt.
            run.Context = new HostCheckpointContext(run.Census, run.Head, run.OperationId,
                () => IsPassivelyCurrent(run), tip);
            return null;
        }

        // The second look, after the last stage that can run game callbacks and before
        // anything is composed: the parent head, the pending append count and the
        // encoded obligations must be exactly what the records were derived from. It
        // closes the GrantTip stage, so a refusal is reported there and observers are
        // not told a second entry.
        private HostCheckpointResult RecheckGrantTip(Run run)
        {
            run.Stage = HostCheckpointStage.GrantTip;
            HostCheckpointResult stop = ReadTipOnce(run, out CampaignGrantTip current);
            if (stop != null) return stop;
            CampaignGrantTip first = run.GrantTip;
            if (first == null || current.PendingAppendCount != first.PendingAppendCount ||
                !SameBytes(current.EncodedObligations, first.EncodedObligations))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "the grant ledger changed during the checkpoint");
            return null;
        }

        private HostCheckpointResult ReadTipOnce(Run run, out CampaignGrantTip tip)
        {
            string refusal;
            bool read;
            tip = null;
            try { read = seams.GrantTips.TryRead(run.Head, out tip, out refusal); }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the grant tip source threw"); }
            HostCheckpointResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!read)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);
            if (tip == null || tip.ParentHead == null || !tip.ParentHead.Equals(run.Head))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the grant tip is not the parent head's");
            if (tip.Obligations == null || tip.Ledger == null || tip.EncodedObligations == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the grant tip is incomplete");
            return null;
        }

        // A version-2 record carries the grant receipts and artifact rows it was saved
        // with. Both must resolve in the attempt's tip; a version-1 record carries
        // neither section. Content only: this never decides who may be owed a grant.
        private static bool TryValidateRecordAgainstTip(byte[] encodedRecord,
            CampaignGrantTip tip, ulong actor, out string refusal)
        {
            refusal = null;
            string label = "member " + actor.ToString(CultureInfo.InvariantCulture);
            if (tip == null || tip.Obligations == null)
            {
                refusal = "no grant tip to check " + label + "'s record against";
                return false;
            }
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(encodedRecord,
                    out CampaignCharacterRecordFrame frame, out _) || frame == null)
            {
                refusal = label + "'s record could not be read for the grant tip check";
                return false;
            }
            if (!CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion)) return true;
            if (frame.GrantReceipts == null)
            {
                refusal = label + "'s record carries no grant receipt section";
                return false;
            }
            if (!frame.GrantReceipts.TryValidateAgainstLedger(tip.Obligations.GrantEvents,
                    out _, out DurableGrantFailure receiptFailure))
            {
                refusal = label + "'s grant receipts are not in the grant tip (" +
                    receiptFailure + ")";
                return false;
            }
            if (frame.ArtifactProjections == null)
            {
                refusal = label + "'s record carries no artifact projection section";
                return false;
            }
            if (!frame.ArtifactProjections.TryValidateAgainstLedger(
                    tip.Obligations.ArtifactCustody,
                    out CampaignCharacterCapsuleSidecarFailure artifactFailure))
            {
                refusal = label + "'s artifact rows are not in the grant tip (" +
                    artifactFailure + ")";
                return false;
            }
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        // A new campaign starts a fresh mutation interval of its own: the receipts are the empty
        // bootstrap set of its first checkpoint. The running campaign's interval is not closed.
        private HostCheckpointResult BootstrapReceipts(Run run)
        {
            Enter(run, HostCheckpointStage.Receipts);
            if (!MutationReceipts.TryCreateBootstrap(run.Lineage,
                    out MutationReceipts receipts, out _) || receipts == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the new campaign's receipts cannot be built");
            run.Receipts = receipts;
            return Revalidate(run);
        }

        private HostCheckpointResult CloseReceipts(Run run)
        {
            Enter(run, HostCheckpointStage.Receipts);
            var participants = new List<MutationReceiptParticipantRevision>(run.Census.RosterCount);
            for (int i = 0; i < run.Census.RosterCount; i++)
            {
                ulong actor = run.Census.GetRosterMember(i);
                MutationReceiptParticipantRevision participant;
                bool created = run.ParentManifest.TryGetCharacter(actor,
                        out CheckpointCharacterReference parentRecord)
                    ? MutationReceiptParticipantRevision.TryCreate(actor, parentRecord.Revision,
                        parentRecord.Revision + 1UL, out participant)
                    : MutationReceiptParticipantRevision.TryCreateEnrollment(actor,
                        out participant);
                if (!created)
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                        "a receipt participant cannot be described");
                participants.Add(participant);
            }

            MutationReceipts receipts;
            string refusal;
            bool closed;
            try { closed = seams.Receipts.TryClose(run.Context, run.Lineage, participants, out receipts, out refusal); }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the receipts source threw"); }
            HostCheckpointResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!closed)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);
            if (receipts == null || receipts.Mode != MutationReceiptsMode.ClosedInterval ||
                receipts.BaseHead == null || !receipts.BaseHead.Equals(run.Head))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the receipts are not a closed interval over the parent");
            run.Receipts = receipts;
            return null;
        }

        private HostCheckpointResult BuildPositions(Run run)
        {
            Enter(run, HostCheckpointStage.Positions);
            run.AllRecords = AllRecordsAscending(run);
            var characters = new List<CheckpointCharacterReference>(run.AllRecords.Count);
            var capsules = new List<byte[]>(run.AllRecords.Count);
            foreach (CompleteCheckpointCharacterRecord record in run.AllRecords)
            {
                characters.Add(record.Reference);
                capsules.Add(record.CopyBytes());
            }

            CheckpointCharacterPositions positions;
            CheckpointCharacterPositionsFailure failure;
            bool built;
            try
            {
                built = seams.Positions(run.NativeCapture.DiagnosticSlot,
                    run.NativeCapture.SavedAtUtc, characters, capsules,
                    run.Census.CopyRoster(), run.Census.HostSteamId, run.Context.IsCurrent,
                    out positions, out failure);
            }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the positions builder threw"); }
            HostCheckpointResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!built)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "positions " + failure);
            if (positions == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "no positions were built");
            run.Positions = positions;
            return null;
        }

        private HostCheckpointResult Compose(Run run)
        {
            Enter(run, HostCheckpointStage.Compose);
            // The writer scope belongs to the stopped-world reads above and must end
            // before the cut seals.
            run.ReleaseScope();

            HostCheckpointNativeCapture capture = run.NativeCapture;
            if (!CompleteCheckpointBlob.TryCreate(1, capture.CopyData(),
                    out CompleteCheckpointBlob nativeData, out _) ||
                !CompleteCheckpointBlob.TryCreate(capture.InfoFormatVersion, capture.CopyInfo(),
                    out CompleteCheckpointBlob nativeInfo, out _) ||
                !CompleteCheckpointBlob.TryCreate((ushort)CheckpointCharacterPositionsCodec.Version,
                    run.Positions.GetEncodedBytes(), out CompleteCheckpointBlob nativePositions,
                    out _))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "a native component is empty");

            if (!CompleteCheckpointComposer.TryComposeWithHistory(run.Lineage,
                    run.ParentManifest, run.GrantTip, nativeData, nativeInfo, nativePositions,
                    run.Receipts, run.AllRecords, run.Census.CopyRoster(),
                    run.NativeCapture.RootMemberDigests,
                    out CompleteCheckpointCandidate candidate,
                    out CompleteCheckpointFailure failure))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "compose " + failure);
            run.Candidate = candidate;
            return Revalidate(run);
        }

        private HostCheckpointResult Seal(Run run)
        {
            Enter(run, HostCheckpointStage.Seal);
            if (!run.Cut.TrySeal(out StoppedSaveCutSealed sealedCut,
                    out StoppedSaveCutFailure failure) || sealedCut == null)
                return Fail(run, run.Stage, CauseOfCut(run, failure), "cut " + failure);
            run.Sealed = sealedCut;
            return null;
        }

        private HostCheckpointResult Publish(Run run)
        {
            Enter(run, HostCheckpointStage.Publish);
            HostCheckpointResult stale = Revalidate(run);
            if (stale != null) return stale;

            // The managed native target is captured before the publisher can create
            // a journal, and the same evidence carries the passive fence the
            // publisher asks again under its lease. A coordinator with no target
            // source (the fork path) publishes without one.
            CompleteCheckpointNativeTarget nativeTarget = null;
            Func<bool> nativeTargetIsCurrent = null;
            // A new campaign states no managed target: it is not selected until its installer
            // runs after the commit (the fork route).
            if (seams.PublicationTarget != null && !run.IsNewCampaign)
            {
                string targetRefusal;
                bool captured;
                try
                {
                    captured = seams.PublicationTarget.TryCapture(out nativeTarget,
                        out targetRefusal);
                }
                catch (Exception)
                {
                    captured = false;
                    targetRefusal = "the native target source threw";
                }
                if (!captured || nativeTarget == null)
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        string.IsNullOrEmpty(targetRefusal)
                            ? "the managed native target could not be read" : targetRefusal);
                nativeTargetIsCurrent =
                    () => seams.PublicationTarget.IsCurrent(nativeTarget);
                stale = Revalidate(run);
                if (stale != null) return stale;
            }

            if (!CompleteCheckpointPublicationEvidence.TryCreate(run.Sealed, seams.Admission,
                    () => IsPassivelyCurrent(run), run.OperationId, nativeTarget,
                    nativeTargetIsCurrent,
                    out CompleteCheckpointPublicationEvidence evidence))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publication evidence is incomplete");

            ICheckpointMaterializationIntentOwner intent = IntentOf(run);
            if (intent != null)
            {
                string intentRefusal;
                bool prepared;
                try
                {
                    prepared = intent.TryPrepare(run.Head,
                        run.Candidate.Reference, run.OperationId, out intentRefusal);
                }
                catch (Exception)
                {
                    prepared = false;
                    intentRefusal = "the native-slot recovery intent threw";
                }
                if (!prepared)
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        string.IsNullOrEmpty(intentRefusal)
                            ? "the native-slot recovery intent could not be saved"
                            : intentRefusal);
            }

            CompleteCheckpointPublicationOutcome outcome;
            try
            {
                outcome = run.IsNewCampaign
                    ? seams.NewCampaignPublisher.TryPublish(storeRoot, run.Candidate,
                        run.ParentManifest, run.OperationId, evidence)
                    : seams.Publisher.TryPublish(storeRoot, run.Candidate,
                        run.ParentManifest, run.OperationId, evidence);
            }
            catch (Exception)
            {
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                return Fail(run, run.Stage, HostCheckpointCause.Fault, "the publisher threw");
            }
            run.Outcome = outcome;
            if (outcome == null)
            {
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publisher answered nothing");
            }

            if (!outcome.Published || outcome.Head == null)
            {
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                HostCheckpointCause cause = HostCheckpointCause.Refused;
                if (outcome.AdmissionFailure == CompleteCheckpointAdmissionFailure.AuthorityNotCurrent)
                    cause = Classify(run, HostCheckpointCause.AuthorityLost);
                else if (outcome.PublicationFailure == CheckpointPublicationFailure.HeadMismatch)
                    cause = HostCheckpointCause.HeadChanged;
                else cause = Classify(run, cause);
                // The refusal's own words say which check failed; the enum alone does not.
                string detail = outcome.AdmissionRefusal != null
                    ? "admission " + outcome.AdmissionFailure +
                        (string.IsNullOrEmpty(outcome.AdmissionRefusal.Detail)
                            ? string.Empty : ": " + outcome.AdmissionRefusal.Detail)
                    : outcome.BudgetExceeded ? "over budget"
                    : "publication " + outcome.PublicationFailure + "/" + outcome.StagingFailure;
                return Fail(run, run.Stage, cause, detail);
            }
            if (!outcome.Head.Equals(run.Candidate.Reference))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publisher committed a different head");
            if (run.IsNewCampaign &&
                (outcome.Head.CampaignId != run.NewCampaignId || outcome.Head.Revision != 1UL))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publisher committed a head that is not the new campaign's first");
            run.PublishedHead = outcome.Head;
            // A new campaign retires none of the running campaign's grants, so no retire
            // notice of the running campaign may go out for it.
            if (run.IsNewCampaign) return null;
            // WP-6 stage 2 (iv-b): the head is committed with this attempt's grant tip, so the retire notices cut before that tip's
            // snapshot may now go out. A failed publication never reaches this line.
            CraftRetireNoticeBook.Shared.Published(run.GrantTip == null ? null : run.GrantTip.EncodedObligations);
            return null;
        }

        private HostCheckpointResult Materialize(Run run, CampaignRevisionReference published)
        {
            Enter(run, HostCheckpointStage.Materialize);
            HostCheckpointMaterialization record;
            string refusal;
            bool materialized;
            try { materialized = seams.Materializer.TryMaterialize(published, out record, out refusal); }
            catch (Exception) { return Fail(run, run.Stage, HostCheckpointCause.Fault, "the materializer threw"); }
            if (!materialized)
                return Fail(run, run.Stage, HostCheckpointCause.Refused, refusal);
            if (record == null || record.SourceHead == null || !record.SourceHead.Equals(published))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the materialization record is not for the published head");
            if (seams.MaterializationIntent != null)
            {
                string intentRefusal;
                bool completed;
                try
                {
                    completed = seams.MaterializationIntent.TryComplete(published,
                        run.OperationId, out intentRefusal);
                }
                catch (Exception)
                {
                    completed = false;
                    intentRefusal = "the native-slot recovery intent could not be verified";
                }
                if (!completed)
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        string.IsNullOrEmpty(intentRefusal)
                            ? "the exact native-slot receipt could not be verified"
                            : intentRefusal);
            }
            return null;
        }

        private void TryAbandonUncommittedIntent(CampaignRevisionReference target,
            Guid operationId)
        {
            Run run;
            lock (sync) run = current;
            ICheckpointMaterializationIntentOwner intent = run != null && run.IsNewCampaign
                ? seams.NewCampaignMaterializationIntent : seams.MaterializationIntent;
            if (intent == null) return;
            try { intent.TryAbandonUncommitted(target, operationId); }
            catch (Exception) { }
        }

        private ICheckpointMaterializationIntentOwner IntentOf(Run run)
            => run.IsNewCampaign ? seams.NewCampaignMaterializationIntent : seams.MaterializationIntent;

        // Selects the committed new campaign by its own anchor and writes its own coop_<id> slot
        // (the fork installer). The running campaign's selection and slot are not touched.
        private HostCheckpointResult InstallNewCampaign(Run run)
        {
            Enter(run, HostCheckpointStage.Materialize);
            string slotName;
            string refusal;
            bool installed;
            try
            {
                installed = seams.NewCampaignInstaller.TryInstall(run.PublishedHead,
                    out slotName, out refusal);
            }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault, "the installer threw");
            }
            if (!installed || string.IsNullOrEmpty(slotName))
                return Fail(run, run.Stage, HostCheckpointCause.Refused,
                    string.IsNullOrEmpty(refusal) ? "the new campaign's save was not written"
                        : refusal);
            ICheckpointMaterializationIntentOwner intent = seams.NewCampaignMaterializationIntent;
            if (intent != null)
            {
                bool completed;
                try { completed = intent.TryComplete(run.PublishedHead, run.OperationId, out refusal); }
                catch (Exception)
                {
                    completed = false;
                    refusal = "the native-slot recovery intent could not be verified";
                }
                if (!completed)
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        string.IsNullOrEmpty(refusal)
                            ? "the exact native-slot receipt could not be verified" : refusal);
            }
            run.NewCampaignSlot = slotName;
            return null;
        }

        // ------------------------------------------------------------------------
        // Authority and currentness

        private HostCheckpointResult Revalidate(Run run)
        {
            HostCheckpointCause cause = Classify(run, HostCheckpointCause.None);
            return cause == HostCheckpointCause.None
                ? null
                : Fail(run, run.Stage, cause, "the world changed under the checkpoint");
        }

        private HostCheckpointCause Classify(Run run, HostCheckpointCause fallback)
        {
            if (run.AbortRequested) return HostCheckpointCause.Aborted;
            HostCheckpointCause authority = CheckAuthority(run);
            if (authority != HostCheckpointCause.None) return authority;
            CampaignRevisionReference head = ReadLiveHead();
            if (head == null || !head.Equals(run.Head)) return HostCheckpointCause.HeadChanged;
            return fallback;
        }

        // A cut refuses with a code; the census, the session and the live head say why.
        private HostCheckpointCause CauseOfCut(Run run, StoppedSaveCutFailure failure)
        {
            switch (failure)
            {
                case StoppedSaveCutFailure.HeadMismatch:
                    return Classify(run, HostCheckpointCause.HeadChanged);
                case StoppedSaveCutFailure.SessionChanged:
                case StoppedSaveCutFailure.CutAborted:
                case StoppedSaveCutFailure.CutClosed:
                    return Classify(run, HostCheckpointCause.AuthorityLost);
                default:
                    return Classify(run, HostCheckpointCause.Refused);
            }
        }

        // The passive fence: it reads only the census and the abort flag, so it is safe
        // inside the cut's callbacks and under the publication lease.
        private bool IsPassivelyCurrent(Run run)
            => !run.AbortRequested && CheckAuthority(run) == HostCheckpointCause.None;

        private HostCheckpointCause CheckAuthority(Run run)
        {
            if (!TryReadCensus(out HostCheckpointCensus now))
                return HostCheckpointCause.AuthorityLost;
            HostCheckpointCensus cut = run.Census;
            if (now.AcceptedSessionId != cut.AcceptedSessionId ||
                now.HostSteamId != cut.HostSteamId || !now.LocalIsHost ||
                now.LocalActorSteamId != cut.HostSteamId)
                return HostCheckpointCause.AuthorityLost;
            if (!now.SameRoster(cut)) return HostCheckpointCause.CensusChanged;
            return HostCheckpointCause.None;
        }

        private bool TryReadCensus(out HostCheckpointCensus census)
        {
            census = null;
            try
            {
                return seams.Census.TryRead(out census) && census != null;
            }
            catch (Exception)
            {
                census = null;
                return false;
            }
        }

        private CampaignRevisionReference ReadLiveHead()
        {
            try
            {
                return seams.LiveHead.TryRead(out CampaignRevisionReference head) ? head : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private ulong ReadHostSteamId()
            => TryReadCensus(out HostCheckpointCensus census) ? census.HostSteamId : 0UL;

        private static long Elapsed(long now, long then)
        {
            long elapsed = now - then;
            return elapsed < 0L ? 0L : elapsed;
        }

        // ------------------------------------------------------------------------
        // State and results

        private void Enter(Run run, HostCheckpointStage stage)
        {
            run.Stage = stage;
            Action<HostCheckpointStage> observer = StageObserver;
            if (observer == null) return;
            try { observer(stage); }
            catch (Exception) { }
        }

        private HostCheckpointResult Fail(Run run, HostCheckpointStage stage,
            HostCheckpointCause cause, string detail)
        {
            if (run.AbortRequested && run.PublishedHead == null)
            {
                cause = HostCheckpointCause.Aborted;
                detail = "aborted (" + run.AbortReason + ")";
            }
            CompleteCheckpointPublicationOutcome outcome = run.Outcome;
            return HostCheckpointResult.Failed(stage, cause, detail, run.OperationId,
                run.PublishedHead,
                outcome == null ? CompleteCheckpointAdmissionFailure.None : outcome.AdmissionFailure,
                outcome == null ? CheckpointPublicationFailure.None : outcome.PublicationFailure,
                outcome == null ? CheckpointStagingFailure.None : outcome.StagingFailure);
        }

        private void Transition(HostCheckpointState next)
        {
            lock (sync)
            {
                if (!IsLegal(state, next))
                    throw new InvalidOperationException(
                        "illegal checkpoint transition " + state + " -> " + next);
                state = next;
                if (transitions.Count < MaximumRecordedTransitions) transitions.Add(next);
            }
        }

        private static bool IsLegal(HostCheckpointState from, HostCheckpointState to)
        {
            if (to == HostCheckpointState.Aborted)
                return from != HostCheckpointState.Materialized &&
                    from != HostCheckpointState.Released && from != HostCheckpointState.Aborted;
            switch (from)
            {
                case HostCheckpointState.Idle: return to == HostCheckpointState.CutOpen;
                case HostCheckpointState.CutOpen: return to == HostCheckpointState.Captured;
                case HostCheckpointState.Captured: return to == HostCheckpointState.Composed;
                case HostCheckpointState.Composed: return to == HostCheckpointState.Published;
                case HostCheckpointState.Published: return to == HostCheckpointState.Materialized;
                case HostCheckpointState.Materialized: return to == HostCheckpointState.Released;
                default: return false;
            }
        }

        // Releases everything the attempt owns, then settles the machine. It never
        // throws: whatever happened, the cut, the writer gate and the claim are freed.
        private void Finish(Run run, HostCheckpointResult result)
        {
            run.ReleaseResources();
            lock (sync)
            {
                if (run.Started)
                {
                    if (state == HostCheckpointState.Published)
                    {
                        if (run.IsNewCampaign)
                        {
                            // A new campaign's unfinished slot is not the running campaign's owed
                            // slot (its own recovery intent finishes it): the machine rests as after
                            // any other failure, so the running campaign's next save starts afresh.
                            if (result == null || !result.IsAccepted)
                            {
                                state = HostCheckpointState.Aborted;
                                if (transitions.Count < MaximumRecordedTransitions)
                                    transitions.Add(HostCheckpointState.Aborted);
                            }
                        }
                        else if (result == null || !result.IsAccepted)
                        {
                            // Committed, not yet materialized: rest here until completed.
                            pendingHead = run.PublishedHead;
                            pendingOperation = run.OperationId;
                        }
                    }
                    else if (state == HostCheckpointState.Materialized)
                    {
                        state = HostCheckpointState.Released;
                        transitions.Add(HostCheckpointState.Released);
                    }
                    else if (state != HostCheckpointState.Released &&
                        state != HostCheckpointState.Aborted)
                    {
                        state = HostCheckpointState.Aborted;
                        if (transitions.Count < MaximumRecordedTransitions)
                            transitions.Add(HostCheckpointState.Aborted);
                    }
                    if (result != null && result.IsAccepted && !run.IsNewCampaign &&
                        state == HostCheckpointState.Released)
                    {
                        pendingHead = null;
                        pendingOperation = Guid.Empty;
                    }
                }
                inFlight = false;
                current = null;
            }
        }

        // ------------------------------------------------------------------------

        private List<CompleteCheckpointCharacterRecord> AllRecordsAscending(Run run)
        {
            var all = new List<CompleteCheckpointCharacterRecord>(run.Carried.Count +
                run.Active.Count);
            all.AddRange(run.Active);
            all.AddRange(run.Carried);
            all.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
            return all;
        }

        private sealed class Run
        {
            internal readonly List<CompleteCheckpointCharacterRecord> Carried =
                new List<CompleteCheckpointCharacterRecord>();
            internal readonly List<CompleteCheckpointCharacterRecord> Active =
                new List<CompleteCheckpointCharacterRecord>();
            internal byte[][] ActiveParentRecords;
            internal HostCheckpointCensus Census;
            internal CampaignRevisionReference Head;
            internal CheckpointManifest ParentManifest;
            internal CampaignLineage Lineage;
            internal StoppedSaveCut Cut;
            internal StoppedSaveCut.WriterScope Scope;
            internal StoppedSaveCutSealed Sealed;
            internal HostCheckpointContext Context;
            internal HostCheckpointNativeCapture NativeCapture;
            internal CampaignGrantTip GrantTip;
            internal MutationReceipts Receipts;
            internal CheckpointCharacterPositions Positions;
            internal List<CompleteCheckpointCharacterRecord> AllRecords;
            internal CompleteCheckpointCandidate Candidate;
            internal CompleteCheckpointPublicationOutcome Outcome;
            internal CampaignRevisionReference PublishedHead;
            internal Guid OperationId;
            internal HostCheckpointStage Stage;
            internal bool Started;
            internal long PreviousStartMilliseconds = UnsetMilliseconds;
            internal HostCheckpointState PreviousState;
            internal HostCheckpointState[] PreviousTransitions;
            internal volatile bool AbortRequested;
            internal HostCheckpointAbortReason AbortReason;
            internal int OwnerThreadId;
            internal Guid NewCampaignId;
            internal string NewCampaignSlot = string.Empty;

            internal bool IsNewCampaign => NewCampaignId != Guid.Empty;

            internal void ReleaseScope()
            {
                StoppedSaveCut.WriterScope scope = Scope;
                Scope = null;
                if (scope == null) return;
                try { scope.Dispose(); }
                catch (Exception) { }
            }

            internal void AbortCut()
            {
                StoppedSaveCut cut = Cut;
                if (cut == null || cut.IsSealed || cut.IsAborted) return;
                try { cut.TryAbort(out _); }
                catch (Exception) { }
            }

            internal void ReleaseResources()
            {
                ReleaseScope();
                AbortCut();
                CompleteCheckpointCandidate candidate = Candidate;
                Candidate = null;
                if (candidate == null) return;
                try { candidate.Dispose(); }
                catch (Exception) { }
            }
        }
    }
}
