using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Stable, bounded reasons the pending tracker refused a call or ignored
    /// a result frame. They never contain peer-controlled bytes.
    /// </summary>
    public enum HostCommandTrackerFailure : byte
    {
        None = 0,
        InvalidSessionEpoch,
        InvalidActor,
        InvalidHost,
        InvalidCapacity,
        Closed,
        MissingRequest,
        SessionEpochMismatch,
        ActorMismatch,
        OperationIdNotIncreasing,
        AcknowledgedFloorAhead,
        Full,
        EncodingFailed,
        SenderIsNotHost,
        UndecodableResult,
        UnknownOperation,
        ResultMismatch,
        InvalidRetryPolicy,
        NotAwaitingFreshOperationId,
        MissingAllocator,
        AllocatorMismatch,
        AllocatorExhausted,
        MetadataRejected
    }

    /// <summary>
    /// What the sender does after one refusal reason. This is the table in
    /// the host command contract, held as code so the tracker and the
    /// document cannot drift apart.
    /// </summary>
    public enum HostCommandRefusalRecovery : byte
    {
        /// <summary>Not a refusal.</summary>
        None = 0,

        /// <summary>
        /// The refused frame can never run when its stamp is behind the
        /// stated heads, so the operation ID is given up and the payload is
        /// sent under a fresh ID with those heads.
        /// </summary>
        FreshOperationId = 1,

        /// <summary>
        /// The refused frame can still run once the cause clears, so the
        /// identical frame is retried under the same ID. A second ID for the
        /// same intent could let both commit.
        /// </summary>
        SameFrame = 2,

        /// <summary>
        /// The sender stops and never sends the same intent under another
        /// ID. Every reason that is not known to be one of the other two is
        /// treated this way.
        /// </summary>
        Stop = 3
    }

    /// <summary>What one applied result or one local event did to an operation.</summary>
    public enum HostCommandOutcomeKind : byte
    {
        None = 0,

        /// <summary>
        /// The host holds a terminal receipt (committed or deterministically
        /// rejected). The operation is no longer tracked.
        /// </summary>
        Completed = 1,

        /// <summary>
        /// The operation is still tracked and its identical frame will be
        /// offered for retry: the host is busy with it, or refused it for a
        /// cause that can clear.
        /// </summary>
        Waiting = 2,

        /// <summary>
        /// The host refused the frame for a stamp behind its heads. The
        /// operation ID is given up for good and the payload waits for
        /// <see cref="HostCommandPendingTracker.TryResubmitFresh"/>.
        /// </summary>
        NeedsFreshOperationId = 3,

        /// <summary>
        /// The operation is no longer tracked and its outcome is not a
        /// receipt. Failed never means "did not happen and cannot happen":
        /// the host may have applied the command, or may still run a delayed
        /// copy of its frame. The caller must surface the failure and must
        /// not send the same intent again under another operation ID on its
        /// own.
        /// </summary>
        Failed = 4
    }

    /// <summary>Why an operation ended as <see cref="HostCommandOutcomeKind.Failed"/>.</summary>
    public enum HostCommandFailureKind : byte
    {
        None = 0,

        /// <summary>The host refused the frame for a reason the sender stops on.</summary>
        Refused = 1,

        /// <summary>
        /// The host holds this operation ID, or the semantic intent ID the
        /// request carries, for a different request.
        /// </summary>
        Conflict = 2,

        /// <summary>The host entered the handler and recorded no receipt.</summary>
        Indeterminate = 3,

        /// <summary>
        /// The host called the stamp stale but did not state heads that put
        /// it behind, so the frame may still run and the ID cannot be given
        /// up. A sender that stamps only heads the host stated never sees
        /// this.
        /// </summary>
        StaleStampNotBehind = 4,

        /// <summary>The frame was sent the allowed number of times without a final answer.</summary>
        RetryExhausted = 5
    }

    /// <summary>
    /// Why a tracker was closed. Zero means it is still open.
    /// </summary>
    public enum HostCommandTrackerCloseReason : byte
    {
        None = 0,
        EpochChanged = 1,
        Teardown = 2
    }

    /// <summary>
    /// One change to one tracked operation, handed to the caller exactly
    /// once. Result is the host's decoded answer when an answer caused the
    /// change and null when the cause was local (retries used up).
    /// </summary>
    public sealed class HostCommandOutcome
    {
        internal HostCommandOutcome(
            ulong operationId,
            ulong firstOperationId,
            HostCommandOutcomeKind kind,
            HostCommandFailureKind failureKind,
            HostCommandResult result,
            int attempts,
            int resubmissions)
        {
            OperationId = operationId;
            FirstOperationId = firstOperationId;
            Kind = kind;
            FailureKind = failureKind;
            Result = result;
            Attempts = attempts;
            Resubmissions = resubmissions;
        }

        /// <summary>The operation ID the change is about.</summary>
        public ulong OperationId { get; }

        /// <summary>
        /// The operation ID the same intent was first submitted under. It
        /// differs from OperationId once the intent has been resubmitted
        /// under a fresh ID, and lets a caller follow one intent across IDs.
        /// It is a local label only and is never sent.
        /// </summary>
        public ulong FirstOperationId { get; }

        public HostCommandOutcomeKind Kind { get; }
        public HostCommandFailureKind FailureKind { get; }
        public HostCommandResult Result { get; }

        /// <summary>How many times this operation's frame was handed out for sending.</summary>
        public int Attempts { get; }

        /// <summary>How many times the intent had already been moved to a fresh ID.</summary>
        public int Resubmissions { get; }

        /// <summary>The refusal the host stated, or None.</summary>
        public HostCommandRefusal Refusal =>
            Result == null ? HostCommandRefusal.None : Result.Refusal;

        /// <summary>
        /// The campaign head the host stated in its answer, or zero. It is
        /// the only campaign head the resubmitted command is stamped with.
        /// </summary>
        public ulong StatedCampaignRevision =>
            Result == null ? 0UL : Result.CampaignRevision;

        /// <summary>The acting character's head the host stated, or zero.</summary>
        public ulong StatedCharacterRevision =>
            Result == null ? 0UL : Result.CharacterRevision;
    }

    /// <summary>
    /// The sending side of the universal host command path, for one actor in
    /// one application session epoch. The host answers each request at most
    /// once per frame it receives and remembers nothing about a frame it
    /// refused, so everything that makes a command exactly-once under loss,
    /// duplication and reordering has to be kept by the sender: which
    /// operations are unanswered, the exact bytes they were sent as, and what
    /// each answer permits next.
    ///
    /// <list type="bullet">
    /// <item>Exact bytes. A retry hands back the stored frame unchanged. The
    /// host replays a receipt only for the identical request, so a retry
    /// that re-encoded anything could execute twice or be answered
    /// Conflict.</item>
    /// <item>One stamping per operation ID. An ID is submitted once and
    /// never restamped. After a stale-revision refusal that puts the stamp
    /// behind the host's heads the ID is given up, and the payload goes out
    /// under a fresh ID stamped with exactly the heads that refusal stated.
    /// A late answer for the given-up ID matches nothing and is counted.
    /// Nothing here stamps a head the host did not state.</item>
    /// <item>Other refusals never get a second ID. Their frame can still run
    /// when the cause clears, so the identical frame is retried or the
    /// operation is failed explicitly; see
    /// <see cref="GetRecovery"/>.</item>
    /// <item>Only the host is believed. A result is applied only when the
    /// transport says the host sent it, it names this epoch and this actor,
    /// its operation is in flight and it matches that request's payload.
    /// Everything else is ignored and counted, never applied.</item>
    /// <item>Bounded. A fixed number of operations is tracked; a further
    /// submit is refused so the caller sees back-pressure instead of a
    /// silent loss. Nothing a peer sends can add an entry.</item>
    /// <item>Explicit failure. An operation leaves the tracker only through
    /// an outcome the caller is handed: completed, failed, or failed in bulk
    /// when the epoch changes or the session is torn down.</item>
    /// <item>Time is the caller's. Nothing here reads a clock or starts a
    /// timer or thread; a reading earlier than the last send counts as no
    /// time passed.</item>
    /// </list>
    ///
    /// Not synchronized: it belongs to the one thread that sends this
    /// actor's host commands.
    /// </summary>
    public sealed class HostCommandPendingTracker
    {
        public const int DefaultCapacity = 64;

        /// <summary>
        /// Deliberately the receipt gate's per-actor quota rather than a
        /// second number: a sender holding more unanswered operations than
        /// the host keeps receipts for one actor could only be refused.
        /// </summary>
        public const int MaximumCapacity =
            ActorOperationReceiptGate.DefaultPerActorCapacity;

        private enum EntryState : byte
        {
            InFlight = 1,
            AwaitingFreshOperationId = 2
        }

        private sealed class Entry
        {
            public ulong OperationId;
            public ulong FirstOperationId;
            public EntryState State;
            public HostCommandRequest Request;
            public byte[] Frame;
            public long LastSentTicks;
            public int Attempts;
            public int Resubmissions;
            public ulong StatedCampaignRevision;
            public ulong StatedCharacterRevision;
        }

        private readonly ulong sessionEpoch;
        private readonly ulong actorSteamId;
        private readonly ulong hostSteamId;

        // Entries [0, count) are kept in ascending operation-ID order. That
        // holds without sorting because an ID is only ever added above every
        // ID submitted before it.
        private readonly Entry[] entries;
        private int count;
        private ulong highestSubmittedOperationId;
        private long ignoredResultCount;
        private HostCommandTrackerCloseReason closeReason;

        private HostCommandPendingTracker(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong hostSteamId,
            int capacity)
        {
            this.sessionEpoch = sessionEpoch;
            this.actorSteamId = actorSteamId;
            this.hostSteamId = hostSteamId;
            entries = new Entry[capacity];
        }

        public ulong SessionEpoch => sessionEpoch;
        public ulong ActorSteamId => actorSteamId;
        public ulong HostSteamId => hostSteamId;
        public int Capacity => entries.Length;

        /// <summary>Operations that still occupy a slot, in either state.</summary>
        public int TrackedCount => count;

        /// <summary>Operations whose frame is out and unanswered.</summary>
        public int InFlightCount => CountInState(EntryState.InFlight);

        /// <summary>Operations whose ID was given up and whose payload waits for a fresh one.</summary>
        public int AwaitingFreshOperationIdCount =>
            CountInState(EntryState.AwaitingFreshOperationId);

        public ulong HighestSubmittedOperationId => highestSubmittedOperationId;

        /// <summary>
        /// Result frames that were not applied to anything: wrong sender,
        /// undecodable, another epoch or actor, no operation in flight under
        /// that ID (a duplicate, or an answer for an ID that was given up),
        /// or a payload that does not match. It stops at long.MaxValue.
        /// </summary>
        public long IgnoredResultCount => ignoredResultCount;

        public bool IsClosed => closeReason != HostCommandTrackerCloseReason.None;
        public HostCommandTrackerCloseReason CloseReason => closeReason;

        /// <summary>
        /// The value for the next request's acknowledged result floor: every
        /// operation ID at or below it is settled for this sender. Settled
        /// means it is not in flight any more (completed, failed, or given
        /// up after a stale refusal) or it was never submitted at all and,
        /// because IDs only go up, never can be. The floor therefore moves
        /// only contiguously: one unanswered operation holds it below that
        /// operation's ID however many later ones complete.
        /// </summary>
        public ulong AcknowledgedFloor
        {
            get
            {
                for (int index = 0; index < count; index++)
                {
                    if (entries[index].State == EntryState.InFlight)
                        return entries[index].OperationId - 1UL;
                }
                return highestSubmittedOperationId;
            }
        }

        public static bool TryCreate(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong hostSteamId,
            out HostCommandPendingTracker tracker,
            out HostCommandTrackerFailure failure)
        {
            return TryCreate(
                sessionEpoch,
                actorSteamId,
                hostSteamId,
                DefaultCapacity,
                out tracker,
                out failure);
        }

        /// <summary>
        /// Create the tracker for one actor in one epoch. hostSteamId is the
        /// only transport sender whose result frames are applied. The host's
        /// own commands take the same path, so the actor may be the host.
        /// </summary>
        public static bool TryCreate(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong hostSteamId,
            int capacity,
            out HostCommandPendingTracker tracker,
            out HostCommandTrackerFailure failure)
        {
            tracker = null;
            if (sessionEpoch == 0UL)
            {
                failure = HostCommandTrackerFailure.InvalidSessionEpoch;
                return false;
            }
            if (actorSteamId == 0UL)
            {
                failure = HostCommandTrackerFailure.InvalidActor;
                return false;
            }
            if (hostSteamId == 0UL)
            {
                failure = HostCommandTrackerFailure.InvalidHost;
                return false;
            }
            if (capacity < 1 || capacity > MaximumCapacity)
            {
                failure = HostCommandTrackerFailure.InvalidCapacity;
                return false;
            }

            tracker = new HostCommandPendingTracker(
                sessionEpoch,
                actorSteamId,
                hostSteamId,
                capacity);
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// The contract's "after a refusal" table. Only the two stale-revision
        /// reasons may lead to a fresh operation ID, and only when the stated
        /// heads put the stamp behind. An undefined reason stops: a reason
        /// this build does not know must never be read as permission to send
        /// the intent again.
        /// </summary>
        public static HostCommandRefusalRecovery GetRecovery(
            HostCommandRefusal refusal)
        {
            switch (refusal)
            {
                case HostCommandRefusal.None:
                    return HostCommandRefusalRecovery.None;
                case HostCommandRefusal.StaleCampaignRevision:
                case HostCommandRefusal.StaleCharacterRevision:
                    return HostCommandRefusalRecovery.FreshOperationId;
                case HostCommandRefusal.RateLimited:
                case HostCommandRefusal.Capacity:
                case HostCommandRefusal.AuthorityUnavailable:
                case HostCommandRefusal.NotAdmitted:
                case HostCommandRefusal.ParentUnavailable:
                    return HostCommandRefusalRecovery.SameFrame;
                default:
                    return HostCommandRefusalRecovery.Stop;
            }
        }

        /// <summary>
        /// Start tracking one request and return the frame to send. The
        /// request must be this actor's, for this epoch, under an operation
        /// ID above every ID submitted before, and must not claim a higher
        /// acknowledged floor than <see cref="AcknowledgedFloor"/>. Nothing
        /// is stored when the call fails, so a refused request was never
        /// sent and its ID can simply be left unused.
        /// </summary>
        public bool TrySubmit(
            HostCommandRequest request,
            long nowTicks,
            out byte[] frame,
            out HostCommandTrackerFailure failure)
        {
            frame = null;
            if (IsClosed)
            {
                failure = HostCommandTrackerFailure.Closed;
                return false;
            }
            if (request == null)
            {
                failure = HostCommandTrackerFailure.MissingRequest;
                return false;
            }
            if (request.SessionEpoch != sessionEpoch)
            {
                failure = HostCommandTrackerFailure.SessionEpochMismatch;
                return false;
            }
            if (request.ActorSteamId != actorSteamId)
            {
                failure = HostCommandTrackerFailure.ActorMismatch;
                return false;
            }
            if (request.OperationId <= highestSubmittedOperationId)
            {
                failure = HostCommandTrackerFailure.OperationIdNotIncreasing;
                return false;
            }
            if (request.AcknowledgedResultFloor > AcknowledgedFloor)
            {
                failure = HostCommandTrackerFailure.AcknowledgedFloorAhead;
                return false;
            }
            if (count >= entries.Length)
            {
                failure = HostCommandTrackerFailure.Full;
                return false;
            }
            if (!HostCommandEnvelopeCodec.TryEncodeRequest(
                    request,
                    out byte[] encoded,
                    out HostCommandCodecFailure _))
            {
                failure = HostCommandTrackerFailure.EncodingFailed;
                return false;
            }

            var entry = new Entry();
            entry.OperationId = request.OperationId;
            entry.FirstOperationId = request.OperationId;
            entry.State = EntryState.InFlight;
            entry.Request = request;
            entry.Frame = encoded;
            entry.LastSentTicks = nowTicks;
            entry.Attempts = 1;
            entries[count] = entry;
            count++;
            highestSubmittedOperationId = request.OperationId;

            frame = (byte[])encoded.Clone();
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// Apply one result frame. authenticatedSenderSteamId is the
        /// transport's authenticated sender of the frame, never a value read
        /// from the frame. True, with an outcome, only when the frame changed
        /// or confirmed the state of an operation in flight; false when it
        /// was ignored, in which case nothing changed except the ignored
        /// count.
        /// </summary>
        public bool TryApplyResult(
            ulong authenticatedSenderSteamId,
            byte[] resultFrame,
            out HostCommandOutcome outcome,
            out HostCommandTrackerFailure failure)
        {
            outcome = null;
            if (IsClosed)
                return Ignore(HostCommandTrackerFailure.Closed, out failure);
            if (authenticatedSenderSteamId == 0UL ||
                authenticatedSenderSteamId != hostSteamId)
            {
                return Ignore(
                    HostCommandTrackerFailure.SenderIsNotHost,
                    out failure);
            }
            if (!HostCommandEnvelopeCodec.TryDecodeResult(
                    resultFrame,
                    out HostCommandResult result,
                    out HostCommandCodecFailure _))
            {
                return Ignore(
                    HostCommandTrackerFailure.UndecodableResult,
                    out failure);
            }
            if (result.SessionEpoch != sessionEpoch)
            {
                return Ignore(
                    HostCommandTrackerFailure.SessionEpochMismatch,
                    out failure);
            }
            if (result.ActorSteamId != actorSteamId)
            {
                return Ignore(
                    HostCommandTrackerFailure.ActorMismatch,
                    out failure);
            }

            // Only an operation in flight can be answered. An ID that was
            // given up is still in the table until its payload is
            // resubmitted, and must not match here: its late answers are
            // about a frame this sender no longer stands behind.
            int index = FindIndex(result.OperationId, EntryState.InFlight);
            if (index < 0)
            {
                return Ignore(
                    HostCommandTrackerFailure.UnknownOperation,
                    out failure);
            }

            Entry entry = entries[index];
            if (!result.MatchesRequest(entry.Request))
            {
                return Ignore(
                    HostCommandTrackerFailure.ResultMismatch,
                    out failure);
            }

            HostCommandOutcomeKind kind;
            HostCommandFailureKind failureKind = HostCommandFailureKind.None;
            switch (result.Disposition)
            {
                case HostCommandDisposition.Committed:
                case HostCommandDisposition.Rejected:
                    kind = HostCommandOutcomeKind.Completed;
                    break;
                case HostCommandDisposition.Busy:
                    kind = HostCommandOutcomeKind.Waiting;
                    break;
                case HostCommandDisposition.Refused:
                    kind = ClassifyRefusal(entry, result, out failureKind);
                    break;
                case HostCommandDisposition.Conflict:
                    kind = HostCommandOutcomeKind.Failed;
                    failureKind = HostCommandFailureKind.Conflict;
                    break;
                default:
                    // Indeterminate, and any disposition a later wire
                    // version might add: never a permission to send again.
                    kind = HostCommandOutcomeKind.Failed;
                    failureKind = HostCommandFailureKind.Indeterminate;
                    break;
            }

            outcome = new HostCommandOutcome(
                entry.OperationId,
                entry.FirstOperationId,
                kind,
                failureKind,
                result,
                entry.Attempts,
                entry.Resubmissions);

            if (kind == HostCommandOutcomeKind.NeedsFreshOperationId)
            {
                entry.State = EntryState.AwaitingFreshOperationId;
                entry.StatedCampaignRevision = result.CampaignRevision;
                entry.StatedCharacterRevision = result.CharacterRevision;
                entry.Frame = null;
            }
            else if (kind != HostCommandOutcomeKind.Waiting)
            {
                RemoveAt(index);
            }

            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// Hand back the stored frame of every operation in flight whose last
        /// send is at least retryIntervalTicks old, unchanged and in
        /// ascending operation-ID order. An operation that has already been
        /// sent maximumAttempts times is not sent again: it is failed with
        /// RetryExhausted, removed and returned in exhausted. The first send
        /// counts as one attempt.
        /// </summary>
        public bool TryCollectRetries(
            long nowTicks,
            long retryIntervalTicks,
            int maximumAttempts,
            out byte[][] frames,
            out HostCommandOutcome[] exhausted,
            out HostCommandTrackerFailure failure)
        {
            return TryCollectRetriesCore(nowTicks, retryIntervalTicks,
                maximumAttempts, cloneFrames: true, out frames, out exhausted,
                out failure);
        }

        /// <summary>
        /// Sender-only retry collection. The sender immediately wraps each
        /// stored frame into an owned transport message and never mutates this
        /// array, so it can avoid one redundant clone per ordinary retry. The
        /// public collection API continues to return defensive copies.
        /// </summary>
        internal bool TryCollectRetryFramesForSender(
            long nowTicks,
            long retryIntervalTicks,
            int maximumAttempts,
            out byte[][] frames,
            out HostCommandOutcome[] exhausted,
            out HostCommandTrackerFailure failure)
        {
            return TryCollectRetriesCore(nowTicks, retryIntervalTicks,
                maximumAttempts, cloneFrames: false, out frames, out exhausted,
                out failure);
        }

        private bool TryCollectRetriesCore(
            long nowTicks,
            long retryIntervalTicks,
            int maximumAttempts,
            bool cloneFrames,
            out byte[][] frames,
            out HostCommandOutcome[] exhausted,
            out HostCommandTrackerFailure failure)
        {
            frames = new byte[0][];
            exhausted = new HostCommandOutcome[0];
            if (IsClosed)
            {
                failure = HostCommandTrackerFailure.Closed;
                return false;
            }
            if (retryIntervalTicks < 1L || maximumAttempts < 1)
            {
                failure = HostCommandTrackerFailure.InvalidRetryPolicy;
                return false;
            }

            int due = 0;
            int spent = 0;
            for (int index = 0; index < count; index++)
            {
                Entry entry = entries[index];
                if (!IsDue(entry, nowTicks, retryIntervalTicks))
                    continue;
                if (entry.Attempts >= maximumAttempts)
                    spent++;
                else
                    due++;
            }

            var dueFrames = new byte[due][];
            var spentOutcomes = new HostCommandOutcome[spent];
            int dueIndex = 0;
            int spentIndex = 0;
            int scan = 0;
            while (scan < count)
            {
                Entry entry = entries[scan];
                if (!IsDue(entry, nowTicks, retryIntervalTicks))
                {
                    scan++;
                    continue;
                }
                if (entry.Attempts >= maximumAttempts)
                {
                    spentOutcomes[spentIndex++] = new HostCommandOutcome(
                        entry.OperationId,
                        entry.FirstOperationId,
                        HostCommandOutcomeKind.Failed,
                        HostCommandFailureKind.RetryExhausted,
                        null,
                        entry.Attempts,
                        entry.Resubmissions);
                    RemoveAt(scan);
                    continue;
                }

                entry.Attempts++;
                entry.LastSentTicks = nowTicks;
                dueFrames[dueIndex++] = cloneFrames
                    ? (byte[])entry.Frame.Clone()
                    : entry.Frame;
                scan++;
            }

            frames = dueFrames;
            exhausted = spentOutcomes;
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// Fail exactly one still-in-flight request after its captured local
        /// send admission expires. Its frame may already have reached the
        /// host, so the only safe local outcome is indeterminate; unrelated
        /// entries, the allocator and the contiguous acknowledged floor keep
        /// their ordinary rules.
        /// </summary>
        internal bool TryFailInFlightForAdmissionExpiry(
            ulong operationId,
            out HostCommandOutcome outcome,
            out HostCommandTrackerFailure failure)
        {
            outcome = null;
            if (IsClosed)
            {
                failure = HostCommandTrackerFailure.Closed;
                return false;
            }

            int index = FindIndex(operationId, EntryState.InFlight);
            if (index < 0)
            {
                failure = HostCommandTrackerFailure.UnknownOperation;
                return false;
            }

            Entry entry = entries[index];
            outcome = new HostCommandOutcome(
                entry.OperationId,
                entry.FirstOperationId,
                HostCommandOutcomeKind.Failed,
                HostCommandFailureKind.Indeterminate,
                null,
                entry.Attempts,
                entry.Resubmissions);
            RemoveAt(index);
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// Send the payload of a given-up operation again under a fresh
        /// operation ID. Valid only for an ID that
        /// <see cref="TryApplyResult"/> reported as NeedsFreshOperationId.
        /// The new request keeps the payload, trigger identity, parent and
        /// reserved intent ID, takes its ID from the allocator, and is
        /// stamped with exactly the two heads the refusal stated. There is
        /// deliberately no parameter for a head: the only heads this path
        /// can stamp are ones the host stated for this epoch.
        ///
        /// When the call fails the operation stays as it was and can be
        /// tried again; an ID the allocator issued for the failed attempt is
        /// simply left unused.
        /// </summary>
        public bool TryResubmitFresh(
            ulong abandonedOperationId,
            ActorOperationIdAllocator allocator,
            long nowTicks,
            out HostCommandRequest request,
            out byte[] frame,
            out HostCommandTrackerFailure failure)
        {
            request = null;
            frame = null;
            if (IsClosed)
            {
                failure = HostCommandTrackerFailure.Closed;
                return false;
            }

            int index = FindIndex(
                abandonedOperationId,
                EntryState.AwaitingFreshOperationId);
            if (index < 0)
            {
                failure = HostCommandTrackerFailure.NotAwaitingFreshOperationId;
                return false;
            }
            if (allocator == null)
            {
                failure = HostCommandTrackerFailure.MissingAllocator;
                return false;
            }
            if (allocator.SessionEpoch != sessionEpoch ||
                allocator.ActorSteamId != actorSteamId)
            {
                failure = HostCommandTrackerFailure.AllocatorMismatch;
                return false;
            }
            if (!allocator.TryNext(out ulong freshOperationId))
            {
                failure = HostCommandTrackerFailure.AllocatorExhausted;
                return false;
            }
            if (freshOperationId <= highestSubmittedOperationId)
            {
                failure = HostCommandTrackerFailure.OperationIdNotIncreasing;
                return false;
            }

            Entry entry = entries[index];
            ActorOperationMetadata previous = entry.Request.Metadata;
            if (!ActorOperationMetadata.TryCreate(
                    actorSteamId,
                    sessionEpoch,
                    freshOperationId,
                    previous.ParentOperationId,
                    entry.StatedCampaignRevision,
                    entry.StatedCharacterRevision,
                    previous.TriggerIdentity,
                    out ActorOperationMetadata metadata,
                    out ActorOperationFailure _))
            {
                failure = HostCommandTrackerFailure.MetadataRejected;
                return false;
            }

            // The given-up ID is settled, so the floor may already cover it.
            if (!HostCommandRequest.TryCreate(
                    metadata,
                    entry.Request.GetCanonicalPayload(),
                    AcknowledgedFloor,
                    entry.Request.GetSemanticIntentId(),
                    out HostCommandRequest fresh,
                    out HostCommandCodecFailure _) ||
                !HostCommandEnvelopeCodec.TryEncodeRequest(
                    fresh,
                    out byte[] encoded,
                    out HostCommandCodecFailure _))
            {
                failure = HostCommandTrackerFailure.EncodingFailed;
                return false;
            }

            // The fresh ID is above every tracked ID, so the entry moves to
            // the end to keep the table in ascending order.
            RemoveAt(index);
            entry.OperationId = freshOperationId;
            entry.State = EntryState.InFlight;
            entry.Request = fresh;
            entry.Frame = encoded;
            entry.LastSentTicks = nowTicks;
            entry.Attempts = 1;
            if (entry.Resubmissions < int.MaxValue)
                entry.Resubmissions++;
            entry.StatedCampaignRevision = 0UL;
            entry.StatedCharacterRevision = 0UL;
            entries[count] = entry;
            count++;
            highestSubmittedOperationId = freshOperationId;

            request = fresh;
            frame = (byte[])encoded.Clone();
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// Drop a given-up operation the caller decided not to send again.
        /// Only an operation awaiting a fresh ID can be dropped this way: its
        /// frame can never run, so forgetting it loses nothing the host could
        /// still apply. An operation in flight cannot be dropped, because
        /// its frame still can.
        /// </summary>
        public bool TryDiscardAbandoned(
            ulong abandonedOperationId,
            out HostCommandTrackerFailure failure)
        {
            if (IsClosed)
            {
                failure = HostCommandTrackerFailure.Closed;
                return false;
            }

            int index = FindIndex(
                abandonedOperationId,
                EntryState.AwaitingFreshOperationId);
            if (index < 0)
            {
                failure = HostCommandTrackerFailure.NotAwaitingFreshOperationId;
                return false;
            }

            RemoveAt(index);
            failure = HostCommandTrackerFailure.None;
            return true;
        }

        /// <summary>
        /// End every tracked operation and close the tracker for good, on an
        /// epoch change or a teardown. Returns each tracked operation ID
        /// exactly once, in ascending order, including IDs that were given
        /// up and not yet resubmitted: their intent is lost too. A second
        /// call returns nothing.
        ///
        /// Closing cannot be refused. An undefined reason is recorded as
        /// Teardown, because a tracker left open after its epoch ended would
        /// keep handing out frames for an epoch the host no longer serves.
        /// </summary>
        public ulong[] FailAll(HostCommandTrackerCloseReason reason)
        {
            var failed = new ulong[count];
            for (int index = 0; index < count; index++)
            {
                failed[index] = entries[index].OperationId;
                entries[index] = null;
            }
            count = 0;

            if (closeReason == HostCommandTrackerCloseReason.None)
            {
                closeReason =
                    reason == HostCommandTrackerCloseReason.EpochChanged
                        ? HostCommandTrackerCloseReason.EpochChanged
                        : HostCommandTrackerCloseReason.Teardown;
            }
            return failed;
        }

        public static string GetDiagnosticCode(HostCommandTrackerFailure failure)
        {
            switch (failure)
            {
                case HostCommandTrackerFailure.None:
                    return "host_command_tracker.ok";
                case HostCommandTrackerFailure.InvalidSessionEpoch:
                    return "host_command_tracker.invalid_session_epoch";
                case HostCommandTrackerFailure.InvalidActor:
                    return "host_command_tracker.invalid_actor";
                case HostCommandTrackerFailure.InvalidHost:
                    return "host_command_tracker.invalid_host";
                case HostCommandTrackerFailure.InvalidCapacity:
                    return "host_command_tracker.invalid_capacity";
                case HostCommandTrackerFailure.Closed:
                    return "host_command_tracker.closed";
                case HostCommandTrackerFailure.MissingRequest:
                    return "host_command_tracker.missing_request";
                case HostCommandTrackerFailure.SessionEpochMismatch:
                    return "host_command_tracker.session_epoch_mismatch";
                case HostCommandTrackerFailure.ActorMismatch:
                    return "host_command_tracker.actor_mismatch";
                case HostCommandTrackerFailure.OperationIdNotIncreasing:
                    return "host_command_tracker.operation_id_not_increasing";
                case HostCommandTrackerFailure.AcknowledgedFloorAhead:
                    return "host_command_tracker.acknowledged_floor_ahead";
                case HostCommandTrackerFailure.Full:
                    return "host_command_tracker.full";
                case HostCommandTrackerFailure.EncodingFailed:
                    return "host_command_tracker.encoding_failed";
                case HostCommandTrackerFailure.SenderIsNotHost:
                    return "host_command_tracker.sender_is_not_host";
                case HostCommandTrackerFailure.UndecodableResult:
                    return "host_command_tracker.undecodable_result";
                case HostCommandTrackerFailure.UnknownOperation:
                    return "host_command_tracker.unknown_operation";
                case HostCommandTrackerFailure.ResultMismatch:
                    return "host_command_tracker.result_mismatch";
                case HostCommandTrackerFailure.InvalidRetryPolicy:
                    return "host_command_tracker.invalid_retry_policy";
                case HostCommandTrackerFailure.NotAwaitingFreshOperationId:
                    return "host_command_tracker.not_awaiting_fresh_operation_id";
                case HostCommandTrackerFailure.MissingAllocator:
                    return "host_command_tracker.missing_allocator";
                case HostCommandTrackerFailure.AllocatorMismatch:
                    return "host_command_tracker.allocator_mismatch";
                case HostCommandTrackerFailure.AllocatorExhausted:
                    return "host_command_tracker.allocator_exhausted";
                case HostCommandTrackerFailure.MetadataRejected:
                    return "host_command_tracker.metadata_rejected";
                default:
                    return "host_command_tracker.unknown";
            }
        }

        public static string GetDiagnosticCode(HostCommandFailureKind kind)
        {
            switch (kind)
            {
                case HostCommandFailureKind.None:
                    return "host_command_failure.none";
                case HostCommandFailureKind.Refused:
                    return "host_command_failure.refused";
                case HostCommandFailureKind.Conflict:
                    return "host_command_failure.conflict";
                case HostCommandFailureKind.Indeterminate:
                    return "host_command_failure.indeterminate";
                case HostCommandFailureKind.StaleStampNotBehind:
                    return "host_command_failure.stale_stamp_not_behind";
                case HostCommandFailureKind.RetryExhausted:
                    return "host_command_failure.retry_exhausted";
                default:
                    return "host_command_failure.unknown";
            }
        }

        /// <summary>
        /// Decide what a refusal does to the operation it answers. The ID is
        /// given up only when the refusal proves the frame can never run:
        /// the host states both heads and at least one stamped head is below
        /// its stated head. Heads never go down inside an epoch and a frame
        /// runs only when both stamps are equal to the heads, so such a frame
        /// stays refused for the rest of the epoch. A stale refusal that
        /// does not prove this leaves a frame that may run later; it is
        /// failed without a fresh ID.
        /// </summary>
        private static HostCommandOutcomeKind ClassifyRefusal(
            Entry entry,
            HostCommandResult result,
            out HostCommandFailureKind failureKind)
        {
            failureKind = HostCommandFailureKind.None;
            switch (GetRecovery(result.Refusal))
            {
                case HostCommandRefusalRecovery.FreshOperationId:
                {
                    ActorOperationMetadata stamped = entry.Request.Metadata;
                    bool statedBoth = result.CampaignRevision != 0UL &&
                                      result.CharacterRevision != 0UL;
                    bool behind =
                        stamped.ExpectedCampaignRevision <
                            result.CampaignRevision ||
                        stamped.ExpectedCharacterRevision <
                            result.CharacterRevision;
                    if (statedBoth && behind)
                        return HostCommandOutcomeKind.NeedsFreshOperationId;

                    failureKind = HostCommandFailureKind.StaleStampNotBehind;
                    return HostCommandOutcomeKind.Failed;
                }
                case HostCommandRefusalRecovery.SameFrame:
                    return HostCommandOutcomeKind.Waiting;
                default:
                    failureKind = HostCommandFailureKind.Refused;
                    return HostCommandOutcomeKind.Failed;
            }
        }

        private static bool IsDue(
            Entry entry,
            long nowTicks,
            long retryIntervalTicks)
        {
            if (entry.State != EntryState.InFlight ||
                nowTicks <= entry.LastSentTicks)
            {
                return false;
            }

            // The difference of two longs can exceed long.MaxValue; a
            // wrapped (negative) difference is that case and is long ago.
            long elapsed = unchecked(nowTicks - entry.LastSentTicks);
            return elapsed < 0L || elapsed >= retryIntervalTicks;
        }

        private bool Ignore(
            HostCommandTrackerFailure reason,
            out HostCommandTrackerFailure failure)
        {
            if (ignoredResultCount < long.MaxValue)
                ignoredResultCount++;
            failure = reason;
            return false;
        }

        private int CountInState(EntryState state)
        {
            int matching = 0;
            for (int index = 0; index < count; index++)
            {
                if (entries[index].State == state)
                    matching++;
            }
            return matching;
        }

        private int FindIndex(ulong operationId, EntryState state)
        {
            if (operationId == 0UL)
                return -1;
            for (int index = 0; index < count; index++)
            {
                if (entries[index].OperationId == operationId)
                    return entries[index].State == state ? index : -1;
            }
            return -1;
        }

        private void RemoveAt(int index)
        {
            Array.Copy(entries, index + 1, entries, index, count - index - 1);
            count--;
            entries[count] = null;
        }
    }
}
