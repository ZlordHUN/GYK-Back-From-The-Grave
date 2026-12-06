using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Why the client sender refused a call or a received message. Nothing
    /// changed when a value other than <see cref="None"/> is returned.
    /// </summary>
    public enum HostCommandClientFailure : byte
    {
        None = 0,

        /// <summary>The sender is closed: lobby exit, epoch change, host departure or teardown.</summary>
        Closed,

        /// <summary>The heads store holds no heads for this actor. Nothing is sent.</summary>
        NoHeads,

        /// <summary>The heads store moved to another epoch. The sender closes.</summary>
        StoreEpochMismatch,

        /// <summary>The allocator, tracker or heads do not match this actor and epoch.</summary>
        InvalidBinding,

        /// <summary>The payload, trigger or intent does not make a valid request.</summary>
        RequestRejected,

        /// <summary>The operation-ID range is spent.</summary>
        AllocatorExhausted,

        /// <summary>The tracker refused the call.</summary>
        TrackerRefused,

        /// <summary>The message is not one canonical result on opcode 131.</summary>
        MalformedResult,

        /// <summary>The transport sender is not the bound host.</summary>
        SenderIsNotHost,

        /// <summary>The result names another actor or another epoch.</summary>
        NotForThisActor,

        /// <summary>The result repeats, byte for byte, one already applied to a request still in flight.</summary>
        DuplicateResult,

        /// <summary>No request in flight has this operation ID.</summary>
        NotInFlight,

        /// <summary>The result does not match the payload of the request it names.</summary>
        ResultMismatch,

        /// <summary>
        /// The host refused a stale stamp, so the request was given a fresh
        /// ID, and the fresh request could not be made. The operation is failed.
        /// </summary>
        FreshIdUnavailable,

        /// <summary>A frame could not be wrapped as a request message.</summary>
        Encoding,

        /// <summary>The captured native-call admission ended before this request could be sent again.</summary>
        AdmissionExpired
    }

    /// <summary>
    /// The host command singletons of one process, as one slot: the client
    /// sender, the client's heads store and the host composition. Production
    /// has one slot, the process's own, and it is the active one; tests with
    /// several simulated peers in one process give each peer a slot of its own
    /// and switch the active slot as they switch the peer.
    /// </summary>
    internal sealed class HostCommandSlot
    {
        internal HostCommandComposition Composition;
        internal HostCommandClientSender ClientSender;
        internal HostCommandHeadsStore HeadsStore;
    }

    /// <summary>The one provider of the host command singletons. See <see cref="HostCommandSlot"/>.</summary>
    internal static class HostCommandSingletons
    {
        private static readonly HostCommandSlot production = new HostCommandSlot();
        private static HostCommandSlot active = production;

        /// <summary>The slot every host command singleton reads and writes. Null resets to the process's own slot.</summary>
        internal static HostCommandSlot Active
        {
            get { return active; }
            set { active = value ?? production; }
        }

        /// <summary>The process's own slot: the singletons production uses.</summary>
        internal static HostCommandSlot Production
        {
            get { return production; }
        }
    }

    /// <summary>
    /// The sending side of opcode 130 on a client, for the one actor the
    /// client plays in one session epoch. It owns one
    /// <see cref="ActorOperationIdAllocator"/> and one
    /// <see cref="HostCommandPendingTracker"/>, and it reads its heads from the
    /// client's <see cref="HostCommandHeadsStore"/>.
    ///
    /// Rules, in the order the code applies them:
    /// <list type="bullet">
    /// <item>A request is stamped only with heads the store holds. With no
    /// heads it sends nothing and takes no operation ID.</item>
    /// <item>A result is applied only when the transport sender is the bound
    /// host, the result names this actor and epoch, and the tracker holds an
    /// in-flight request with that ID and payload. Anything else changes no
    /// state. An exact copy of a result already applied to a request still in
    /// flight is refused too.</item>
    /// <item>A stated head that does not go down inside the epoch is adopted
    /// into the heads store. Heads from a result are adopted only when both
    /// are nonzero.</item>
    /// <item>A request gets a fresh operation ID only after a stale refusal
    /// that the tracker classifies as one that can never run. Every other
    /// refusal keeps its ID, and every failed request is reported, not sent
    /// again.</item>
    /// <item>Retries hand back the stored bytes of the same request, and a
    /// request that runs out of attempts is failed with RetryExhausted.</item>
    /// <item>The sender closes at an epoch change, at lobby exit, when the
    /// host leaves, or at teardown, and every request in flight is failed
    /// explicitly.</item>
    /// </list>
    ///
    /// The sender is peer-keyed only by its host. It is registered with the
    /// shared release hub, so the hub's release closes it. Time is the caller's
    /// and is passed in as ticks. Not synchronized: it belongs to the one thread
    /// that handles received messages.
    /// </summary>
    public sealed class HostCommandClientSender : IPeerSessionRecords
    {
        private sealed class AdmissionGuardState
        {
            internal readonly Func<bool> IsCurrent;
            internal bool Expired;

            internal AdmissionGuardState(Func<bool> isCurrent)
            {
                IsCurrent = isCurrent;
            }
        }

        private sealed class OperationAdmissionGuard
        {
            internal AdmissionGuardState Admission;
            internal bool Retired;

            internal OperationAdmissionGuard(AdmissionGuardState admission)
            {
                Admission = admission;
            }
        }

        /// <summary>Two seconds, in 100-nanosecond ticks, between sends of one request.</summary>
        public const long DefaultRetryIntervalTicks = 2L * 10000000L;

        /// <summary>The number of times one request's frame is handed out for sending.</summary>
        public const int DefaultMaximumAttempts = 5;

        // A retry batch is bounded by the tracker capacity. Keep a small
        // bounded tombstone window so a later entry in that batch can still
        // obtain a false guard after an earlier send callback completes it.
        private const int RetiredAdmissionGuardCapacity =
            HostCommandPendingTracker.DefaultCapacity * 2;

        private static HostCommandClientSender current
        {
            get { return HostCommandSingletons.Active.ClientSender; }
            set { HostCommandSingletons.Active.ClientSender = value; }
        }

        private readonly HostCommandHeadsStore heads;
        private readonly ulong sessionEpoch;
        private readonly ulong actorSteamId;
        private readonly ulong hostSteamId;
        private readonly ActorOperationIdAllocator ids;
        private readonly HostCommandPendingTracker tracker;

        // The exact bytes of the last result applied to each waiting request.
        // An identical copy of that result is refused. Only in-flight requests
        // with a waiting answer have an entry, so this stays within the tracker's capacity.
        private readonly Dictionary<ulong, byte[]> waitingFrames = new Dictionary<ulong, byte[]>();

        /// <summary>The completion callbacks of the requests in flight, keyed by the first operation ID of each.</summary>
        private readonly Dictionary<ulong, Action<HostCommandOutcome>> completions =
            new Dictionary<ulong, Action<HostCommandOutcome>>();

        // Only requests which need a world-entry/native-call admission carry
        // a guard. The operation map follows the same intent through a fresh
        // ID without changing any unrelated host-command request.
        private readonly Dictionary<ulong, AdmissionGuardState> admissionGuards =
            new Dictionary<ulong, AdmissionGuardState>();
        private readonly Dictionary<ulong, ulong> admissionGuardOwners =
            new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, OperationAdmissionGuard> operationAdmissionGuards =
            new Dictionary<ulong, OperationAdmissionGuard>();
        private readonly Dictionary<ulong, OperationAdmissionGuard> retiredAdmissionGuards =
            new Dictionary<ulong, OperationAdmissionGuard>();
        private readonly Queue<ulong> retiredAdmissionGuardOrder =
            new Queue<ulong>();

        // The heads query (decision Z): the time of the last query this sender
        // sent while its heads store held none. Nothing here is keyed by a peer.
        private long lastHeadsQueryTicks;
        private bool headsQuerySent;
        private Action<string> log;
        private bool closed;

        private HostCommandClientSender(
            HostCommandHeadsStore heads,
            ActorOperationIdAllocator ids,
            HostCommandPendingTracker tracker)
        {
            this.heads = heads;
            sessionEpoch = heads.SessionEpoch;
            actorSteamId = heads.LocalActorSteamId;
            hostSteamId = heads.HostSteamId;
            this.ids = ids;
            this.tracker = tracker;
        }

        /// <summary>The sender of the current client session, or null.</summary>
        public static HostCommandClientSender Current => current;

        public ulong SessionEpoch => sessionEpoch;
        public ulong ActorSteamId => actorSteamId;
        public ulong HostSteamId => hostSteamId;

        /// <summary>True once the sender has been closed. A closed sender refuses everything.</summary>
        public bool IsClosed => closed;

        /// <summary>Requests that still occupy a slot in the tracker, in either state.</summary>
        public int TrackedCount => tracker.TrackedCount;

        /// <summary>Requests whose frame is out and not yet answered.</summary>
        public int InFlightCount => tracker.InFlightCount;

        /// <summary>
        /// Build a sender for the heads store's session. The store must be
        /// open and must hold the session's host, actor and epoch.
        /// </summary>
        public static bool TryCreate(
            HostCommandHeadsStore heads,
            out HostCommandClientSender sender,
            out HostCommandClientFailure failure)
        {
            sender = null;
            if (heads == null || heads.IsReleased)
            {
                failure = HostCommandClientFailure.Closed;
                return false;
            }
            if (!ActorOperationIdAllocator.TryCreate(
                    heads.SessionEpoch,
                    heads.LocalActorSteamId,
                    out ActorOperationIdAllocator ids,
                    out ActorOperationIdAllocatorFailure _))
            {
                failure = HostCommandClientFailure.InvalidBinding;
                return false;
            }
            if (!HostCommandPendingTracker.TryCreate(
                    heads.SessionEpoch,
                    heads.LocalActorSteamId,
                    heads.HostSteamId,
                    out HostCommandPendingTracker tracker,
                    out HostCommandTrackerFailure _))
            {
                failure = HostCommandClientFailure.InvalidBinding;
                return false;
            }

            sender = new HostCommandClientSender(heads, ids, tracker);
            failure = HostCommandClientFailure.None;
            return true;
        }

        /// <summary>
        /// Replace any current sender with one for the current heads store,
        /// register it with the shared release hub and make it current. A
        /// failure leaves no sender current, so every call is refused and the
        /// lobby flow goes on. The log sink receives one line for each refusal
        /// and each close that fails requests.
        /// </summary>
        public static bool Begin(Action<string> log)
        {
            End(HostCommandTrackerCloseReason.Teardown);
            try
            {
                if (!TryCreate(HostCommandHeadsStore.Current, out HostCommandClientSender sender,
                        out HostCommandClientFailure failure))
                {
                    log?.Invoke("[HostCommandClient] sender refused: " + failure);
                    return false;
                }

                sender.log = log;
                if (!PeerSessionReleaseHub.Shared.Register(sender))
                {
                    log?.Invoke("[HostCommandClient] sender refused: release hub full");
                    return false;
                }

                current = sender;
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("[HostCommandClient] sender failed: " + ex.GetType().Name);
                return false;
            }
        }

        /// <summary>
        /// Drop the current sender, take it out of the release hub and close
        /// it with the given reason.
        /// </summary>
        public static void End(HostCommandTrackerCloseReason reason)
        {
            HostCommandClientSender ended = current;
            current = null;
            if (ended != null)
            {
                PeerSessionReleaseHub.Shared.Unregister(ended);
                ended.Close(reason);
            }
        }

        /// <summary>
        /// Build and track one request for the given payload and trigger, and
        /// return the opcode 130 message to send to the host. Nothing is sent,
        /// and no operation ID is taken, when the heads are missing. A call
        /// that fails after the ID is taken leaves that ID unused, which the
        /// tracker allows: nothing was submitted under it.
        /// </summary>
        public bool TrySend(
            ActorOperationTriggerIdentity trigger,
            byte[] canonicalPayload,
            byte[] semanticIntentId,
            long nowTicks,
            out byte[] message,
            out HostCommandClientFailure failure)
        {
            return TrySend(trigger, canonicalPayload, semanticIntentId, nowTicks, null, out message, out failure);
        }

        /// <summary>
        /// <see cref="TrySend(ActorOperationTriggerIdentity, byte[], byte[], long, out byte[], out HostCommandClientFailure)"/>
        /// with a completion callback for this request. The callback runs once,
        /// on the outcome that ends the request: a receipt the host committed or
        /// rejected, or a failure, including one the sender gives up on after
        /// its last retry. It follows the request through a fresh operation ID,
        /// and it is not run when the sender closes (the caller ends its own
        /// request with the session). A send that returns false never calls it.
        /// </summary>
        public bool TrySend(
            ActorOperationTriggerIdentity trigger,
            byte[] canonicalPayload,
            byte[] semanticIntentId,
            long nowTicks,
            Action<HostCommandOutcome> onCompleted,
            out byte[] message,
            out HostCommandClientFailure failure)
        {
            return TrySend(trigger, canonicalPayload, semanticIntentId,
                nowTicks, onCompleted, null, out message, out failure);
        }

        /// <summary>
        /// Send one request whose later retries and stale-refusal resubmission
        /// remain bound to the native call's captured admission. The guard is
        /// passive and is consulted before admission-backed traffic is sent;
        /// requests without a guard retain the ordinary sender behavior.
        /// </summary>
        internal bool TrySend(
            ActorOperationTriggerIdentity trigger,
            byte[] canonicalPayload,
            byte[] semanticIntentId,
            long nowTicks,
            Action<HostCommandOutcome> onCompleted,
            Func<bool> isAdmissionCurrent,
            out byte[] message,
            out HostCommandClientFailure failure)
        {
            message = null;
            if (!CheckBinding(out failure))
                return false;
            if (!IsCurrent(isAdmissionCurrent))
            {
                failure = HostCommandClientFailure.AdmissionExpired;
                return false;
            }
            // A passive predicate can reenter this sender and close or replace
            // it while returning true. Recheck the captured sender binding
            // before reading heads or consuming an operation ID.
            if (!CheckBinding(out failure))
                return false;
            if (!heads.TryGetHeads(out ulong epoch, out ulong campaign, out ulong character))
            {
                failure = HostCommandClientFailure.NoHeads;
                return false;
            }
            if (!ids.TryNext(out ulong operationId))
            {
                failure = HostCommandClientFailure.AllocatorExhausted;
                return false;
            }
            if (!ActorOperationMetadata.TryCreate(
                    actorSteamId,
                    epoch,
                    operationId,
                    null,
                    campaign,
                    character,
                    trigger,
                    out ActorOperationMetadata metadata,
                    out ActorOperationFailure _) ||
                !HostCommandRequest.TryCreate(
                    metadata,
                    canonicalPayload,
                    tracker.AcknowledgedFloor,
                    semanticIntentId,
                    out HostCommandRequest request,
                    out HostCommandCodecFailure _))
            {
                failure = HostCommandClientFailure.RequestRejected;
                return false;
            }
            if (!HostCommandMessageCodec.TryEncodeRequest(request, out byte[] encoded, out HostCommandCodecFailure _))
            {
                failure = HostCommandClientFailure.Encoding;
                return false;
            }
            if (!tracker.TrySubmit(request, nowTicks, out byte[] _, out HostCommandTrackerFailure _))
            {
                failure = HostCommandClientFailure.TrackerRefused;
                return false;
            }

            if (onCompleted != null)
                completions[operationId] = onCompleted;
            if (isAdmissionCurrent != null)
            {
                var guard = new AdmissionGuardState(isAdmissionCurrent);
                admissionGuards[operationId] = guard;
                admissionGuardOwners[operationId] = operationId;
                operationAdmissionGuards[operationId] =
                    new OperationAdmissionGuard(guard);
            }
            message = encoded;
            failure = HostCommandClientFailure.None;
            return true;
        }

        /// <summary>
        /// The heads query that is due at nowTicks, if any. It is due while the
        /// heads store holds no heads and the sender is open: at once for the
        /// first, and then no sooner than <see cref="HostCommandHeadsQuery.QueryIntervalTicks"/>
        /// after the last one. Heads arriving, an epoch change, lobby exit and the
        /// host's departure each end the query, because each closes the store or
        /// the sender. Returns true with the opcode 130 message to send to the host.
        /// A clock reading before the last query counts as no time passed, so a
        /// clock fault makes queries rarer, never more frequent.
        /// </summary>
        public bool TryTickHeadsQuery(long nowTicks, out byte[] message)
        {
            message = null;
            if (!CheckBinding(out _))
                return false;
            if (heads.TryGetHeads(out _, out _, out _))
                return false;
            if (headsQuerySent &&
                (nowTicks < lastHeadsQueryTicks ||
                 nowTicks - lastHeadsQueryTicks < HostCommandHeadsQuery.QueryIntervalTicks))
            {
                return false;
            }
            if (!HostCommandHeadsQuery.TryEncodeMessage(actorSteamId, sessionEpoch, out byte[] query))
                return false;

            headsQuerySent = true;
            lastHeadsQueryTicks = nowTicks;
            message = query;
            return true;
        }

        /// <summary>
        /// The retries that are due at nowTicks, as opcode 130 messages in
        /// operation-ID order, and the requests that ran out of attempts. Each
        /// retry carries the same bytes as its first send. An exhausted request
        /// is reported in exhausted and is not sent again.
        /// </summary>
        public bool Tick(
            long nowTicks,
            out byte[][] messages,
            out HostCommandOutcome[] exhausted,
            out HostCommandClientFailure failure)
        {
            Func<bool>[] ignoredGuards;
            return TickWithAdmissionGuards(nowTicks, out messages,
                out ignoredGuards, out exhausted, out failure);
        }

        /// <summary>
        /// Collect retries and capture each request's transport predicate
        /// before the caller begins callback-capable sends. A previous send
        /// callback may complete a later frame in the returned batch; its
        /// already-captured predicate then turns false without a lookup race.
        /// </summary>
        internal bool TickWithAdmissionGuards(
            long nowTicks,
            out byte[][] messages,
            out Func<bool>[] requestGuards,
            out HostCommandOutcome[] exhausted,
            out HostCommandClientFailure failure)
        {
            messages = new byte[0][];
            requestGuards = null;
            exhausted = new HostCommandOutcome[0];
            if (!CheckBinding(out failure))
                return false;

            RetireExpiredAdmissionRequests();

            if (!tracker.TryCollectRetryFramesForSender(
                    nowTicks,
                    DefaultRetryIntervalTicks,
                    DefaultMaximumAttempts,
                    out byte[][] frames,
                    out exhausted,
                    out HostCommandTrackerFailure _))
            {
                failure = HostCommandClientFailure.TrackerRefused;
                return false;
            }

            // Ordinary host-command traffic is the common case. Avoid
            // decoding each retry just to discover that it has no world-call
            // admission; only a sender with active guarded operations needs
            // filtering. Capture predicates before exhausted-request callbacks
            // can complete an operation later in this same retry batch.
            bool encodingFailed = false;
            if (admissionGuardOwners.Count == 0)
            {
                var ordinaryFrames = new byte[frames.Length][];
                for (int index = 0; index < frames.Length; index++)
                {
                    if (!HostCommandMessageCodec.TryWrapValidatedRequestFrame(frames[index],
                            out ordinaryFrames[index],
                            out HostCommandCodecFailure _))
                    {
                        encodingFailed = true;
                        break;
                    }
                }

                if (!encodingFailed)
                    messages = ordinaryFrames;
            }
            else
            {
                // An admission that expires during collection is omitted here;
                // the next Tick retires it as indeterminate before collecting
                // another retry. Its transport guard also suppresses any copy
                // already retained by the reliable queue.
                var wrappedFrames = new List<byte[]>(frames.Length);
                var wrappedGuards = new List<Func<bool>>(frames.Length);
                for (int index = 0; index < frames.Length; index++)
                {
                    if (!HostCommandMessageCodec.TryWrapValidatedRequestFrame(
                            frames[index], out byte[] wrapped,
                            out HostCommandCodecFailure _))
                    {
                        encodingFailed = true;
                        break;
                    }
                    if (IsRequestAdmissionCurrent(wrapped))
                    {
                        wrappedFrames.Add(wrapped);
                        wrappedGuards.Add(GetRequestAdmissionGuard(wrapped));
                    }
                }

                if (!encodingFailed)
                {
                    messages = wrappedFrames.ToArray();
                    requestGuards = wrappedGuards.ToArray();
                }
            }

            foreach (HostCommandOutcome outcome in exhausted)
            {
                waitingFrames.Remove(outcome.OperationId);
                Complete(outcome);
            }

            // Completion callbacks can end or replace this sender after the
            // initial check. Drop every collected message if that happened.
            if (!CheckBinding(out _))
            {
                messages = new byte[0][];
                requestGuards = null;
                failure = HostCommandClientFailure.None;
                return true;
            }
            if (encodingFailed)
            {
                messages = new byte[0][];
                requestGuards = null;
                failure = HostCommandClientFailure.Encoding;
                return false;
            }

            failure = HostCommandClientFailure.None;
            return true;
        }

        /// <summary>
        /// Apply one received opcode 131 message from the transport sender
        /// <paramref name="senderSteamId"/>. Nothing changes unless every check
        /// passes; see the class summary for the order. On success the outcome
        /// is returned, and resubmitMessage is the message to send when the
        /// outcome is a fresh request, or null.
        /// </summary>
        public bool TryAcceptResult(
            ulong senderSteamId,
            byte[] data,
            int length,
            long nowTicks,
            out HostCommandOutcome outcome,
            out byte[] resubmitMessage,
            out HostCommandClientFailure failure)
        {
            outcome = null;
            resubmitMessage = null;
            if (!CheckBinding(out failure))
                return false;
            if (senderSteamId == 0UL || senderSteamId != hostSteamId)
            {
                failure = HostCommandClientFailure.SenderIsNotHost;
                return false;
            }
            if (!HostCommandMessageCodec.TryGetResultFrame(data, length, out byte[] frame, out HostCommandCodecFailure _) ||
                !HostCommandEnvelopeCodec.TryDecodeResult(frame, out HostCommandResult result, out HostCommandCodecFailure _))
            {
                failure = HostCommandClientFailure.MalformedResult;
                return false;
            }
            if (result.SessionEpoch != sessionEpoch || result.ActorSteamId != actorSteamId)
            {
                failure = HostCommandClientFailure.NotForThisActor;
                return false;
            }
            if (waitingFrames.TryGetValue(result.OperationId, out byte[] earlier) && SameBytes(earlier, frame))
            {
                failure = HostCommandClientFailure.DuplicateResult;
                return false;
            }
            if (!tracker.TryApplyResult(senderSteamId, frame, out HostCommandOutcome applied,
                    out HostCommandTrackerFailure trackerFailure))
            {
                failure = MapTrackerFailure(trackerFailure);
                return false;
            }

            // The tracker has applied the result. Nothing below refuses it.
            if (applied.Kind == HostCommandOutcomeKind.Waiting)
                waitingFrames[applied.OperationId] = frame;
            else
                waitingFrames.Remove(applied.OperationId);
            heads.TryAdoptStatedHeads(result.SessionEpoch, result.CampaignRevision, result.CharacterRevision);

            outcome = applied;
            failure = HostCommandClientFailure.None;
            if (applied.Kind != HostCommandOutcomeKind.NeedsFreshOperationId)
            {
                Complete(applied);
                return true;
            }

            if (!IsOperationAdmissionCurrent(applied.OperationId))
            {
                tracker.TryDiscardAbandoned(applied.OperationId,
                    out HostCommandTrackerFailure _);
                outcome = new HostCommandOutcome(
                    applied.OperationId,
                    applied.FirstOperationId,
                    HostCommandOutcomeKind.Failed,
                    HostCommandFailureKind.Refused,
                    applied.Result,
                    applied.Attempts,
                    applied.Resubmissions);
                failure = HostCommandClientFailure.AdmissionExpired;
                Complete(outcome);
                return true;
            }

            // Only a stale refusal that proves the frame can never run reaches
            // here. The payload goes out once, under a fresh ID, stamped with
            // the heads the refusal stated. The request is still in flight.
            if (tracker.TryResubmitFresh(applied.OperationId, ids, nowTicks,
                    out HostCommandRequest freshRequest, out byte[] freshFrame, out HostCommandTrackerFailure _) &&
                HostCommandMessageCodec.TryWrapRequestFrame(freshFrame, out resubmitMessage,
                    out HostCommandCodecFailure _))
            {
                if (admissionGuardOwners.TryGetValue(applied.OperationId,
                        out ulong firstOperationId))
                {
                    admissionGuardOwners.Remove(applied.OperationId);
                    if (operationAdmissionGuards.TryGetValue(
                            applied.OperationId,
                            out OperationAdmissionGuard retiredGuard))
                    {
                        operationAdmissionGuards.Remove(applied.OperationId);
                        retiredGuard.Retired = true;
                        retiredGuard.Admission = null;
                        RememberRetiredAdmissionGuard(applied.OperationId,
                            retiredGuard);
                    }
                    admissionGuardOwners[freshRequest.OperationId] = firstOperationId;
                    if (admissionGuards.TryGetValue(firstOperationId,
                            out AdmissionGuardState admissionGuard))
                    {
                        operationAdmissionGuards[freshRequest.OperationId] =
                            new OperationAdmissionGuard(admissionGuard);
                    }
                }
                return true;
            }

            // The fresh request could not be made: the given-up intent is
            // failed, not sent again.
            resubmitMessage = null;
            tracker.TryDiscardAbandoned(applied.OperationId, out HostCommandTrackerFailure _);
            outcome = new HostCommandOutcome(
                applied.OperationId,
                applied.FirstOperationId,
                HostCommandOutcomeKind.Failed,
                HostCommandFailureKind.Refused,
                applied.Result,
                applied.Attempts,
                applied.Resubmissions);
            failure = HostCommandClientFailure.FreshIdUnavailable;
            Complete(outcome);
            return true;
        }

        /// <summary>
        /// Run the completion callback of the request an outcome ends, once.
        /// A waiting outcome ends nothing and keeps the callback.
        /// </summary>
        private void Complete(HostCommandOutcome outcome)
        {
            if (outcome == null ||
                (outcome.Kind != HostCommandOutcomeKind.Completed && outcome.Kind != HostCommandOutcomeKind.Failed))
            {
                return;
            }
            if (!completions.TryGetValue(outcome.FirstOperationId, out Action<HostCommandOutcome> onCompleted))
            {
                RemoveAdmissionGuard(outcome.FirstOperationId);
                return;
            }
            completions.Remove(outcome.FirstOperationId);
            RemoveAdmissionGuard(outcome.FirstOperationId);
            onCompleted(outcome);
        }

        /// <summary>
        /// Whether one outgoing opcode 130 request still belongs to its
        /// captured route admission. Non-request host-command frames have no
        /// admission guard and keep their existing transport behavior.
        /// </summary>
        internal bool IsRequestAdmissionCurrent(byte[] message)
        {
            if (!CheckBinding(out _))
                return false;
            if (!HostCommandMessageCodec.TryDecodeRequest(message,
                    message?.Length ?? 0, out HostCommandRequest request,
                    out HostCommandCodecFailure _))
                return true;
            return IsOperationAdmissionCurrent(request.OperationId);
        }

        /// <summary>
        /// Capture the request's guard before it enters callback-capable
        /// transport or a reliable queue. The closure keeps a retired guard
        /// false until every queued copy releases its reference.
        /// </summary>
        internal Func<bool> GetRequestAdmissionGuard(byte[] message)
        {
            if (!HostCommandMessageCodec.TryDecodeRequest(message,
                    message?.Length ?? 0, out HostCommandRequest request,
                    out HostCommandCodecFailure _))
                return null;

            if (operationAdmissionGuards.TryGetValue(request.OperationId,
                    out OperationAdmissionGuard currentGuard))
            {
                if (!CheckBinding(out _) && currentGuard.Admission != null)
                    currentGuard.Admission.Expired = true;
                return () => IsOperationGuardCurrent(currentGuard);
            }
            if (retiredAdmissionGuards.TryGetValue(request.OperationId,
                    out OperationAdmissionGuard retiredGuard))
                return () => IsOperationGuardCurrent(retiredGuard);

            // A partially inconsistent guard map is closed by default. An
            // ordinary request has no owner entry and still has no callback.
            if (admissionGuardOwners.ContainsKey(request.OperationId))
                return () => false;
            return null;
        }

        private bool IsOperationAdmissionCurrent(ulong operationId)
        {
            if (!admissionGuardOwners.TryGetValue(operationId,
                    out ulong firstOperationId))
                return !retiredAdmissionGuards.ContainsKey(operationId);
            if (!admissionGuards.TryGetValue(firstOperationId,
                    out AdmissionGuardState admission) ||
                !operationAdmissionGuards.TryGetValue(operationId,
                    out OperationAdmissionGuard operation) ||
                !ReferenceEquals(operation.Admission, admission))
                return false;
            return IsOperationGuardCurrent(operation);
        }

        private void RetireExpiredAdmissionRequests()
        {
            if (admissionGuardOwners.Count == 0)
                return;

            var operations = new List<ulong>(admissionGuardOwners.Keys);
            foreach (ulong operationId in operations)
            {
                if (!admissionGuardOwners.TryGetValue(operationId,
                        out ulong firstOperationId) ||
                    !admissionGuards.ContainsKey(firstOperationId) ||
                    IsOperationAdmissionCurrent(operationId))
                    continue;

                if (tracker.TryFailInFlightForAdmissionExpiry(operationId,
                        out HostCommandOutcome expired,
                        out HostCommandTrackerFailure _))
                {
                    waitingFrames.Remove(operationId);
                    Complete(expired);
                }
            }
        }

        private static bool IsGuardCurrent(AdmissionGuardState state)
        {
            if (state == null || state.Expired)
                return false;
            if (!IsCurrent(state.IsCurrent))
            {
                state.Expired = true;
                return false;
            }

            // The predicate may synchronously close the sender, which expires
            // this exact state before the callback returns true.
            return !state.Expired;
        }

        private static bool IsOperationGuardCurrent(
            OperationAdmissionGuard operation)
        {
            if (operation == null || operation.Retired)
                return false;

            AdmissionGuardState admission = operation.Admission;
            if (admission == null || !IsGuardCurrent(admission))
                return false;

            // A reentrant result can retire this lease and bind a sibling lease
            // for its fresh operation ID to the same admission state.
            return !operation.Retired &&
                ReferenceEquals(operation.Admission, admission) &&
                !admission.Expired;
        }

        private void RemoveAdmissionGuard(ulong firstOperationId)
        {
            if (!admissionGuards.TryGetValue(firstOperationId,
                    out AdmissionGuardState admission))
                return;

            // Transport predicates retain this exact object. Expire it before
            // removing map entries so completion cannot leave queued copies
            // with a live closure.
            admission.Expired = true;
            admissionGuards.Remove(firstOperationId);
            if (admissionGuardOwners.Count == 0)
                return;

            var staleOperationIds = new List<ulong>();
            foreach (KeyValuePair<ulong, ulong> owner in admissionGuardOwners)
            {
                if (owner.Value == firstOperationId)
                    staleOperationIds.Add(owner.Key);
            }
            foreach (ulong operationId in staleOperationIds)
            {
                admissionGuardOwners.Remove(operationId);
                if (operationAdmissionGuards.TryGetValue(operationId,
                        out OperationAdmissionGuard operation))
                {
                    operationAdmissionGuards.Remove(operationId);
                    operation.Retired = true;
                    operation.Admission = null;
                    RememberRetiredAdmissionGuard(operationId, operation);
                }
            }
        }

        private void RememberRetiredAdmissionGuard(ulong operationId,
            OperationAdmissionGuard operation)
        {
            if (operation == null ||
                retiredAdmissionGuards.ContainsKey(operationId))
                return;

            while (retiredAdmissionGuards.Count >=
                       RetiredAdmissionGuardCapacity &&
                   retiredAdmissionGuardOrder.Count > 0)
            {
                ulong oldest = retiredAdmissionGuardOrder.Dequeue();
                retiredAdmissionGuards.Remove(oldest);
            }

            retiredAdmissionGuards[operationId] = operation;
            retiredAdmissionGuardOrder.Enqueue(operationId);
        }

        private static bool IsCurrent(Func<bool> check)
        {
            if (check == null)
                return true;
            try { return check(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Close the sender for good and fail every request it still holds.
        /// Returns the failed operation IDs in ascending order. A second call
        /// returns nothing.
        /// </summary>
        public ulong[] Close(HostCommandTrackerCloseReason reason)
        {
            if (ReferenceEquals(current, this))
                current = null;
            closed = true;
            waitingFrames.Clear();
            completions.Clear();
            foreach (AdmissionGuardState guard in admissionGuards.Values)
                guard.Expired = true;
            foreach (KeyValuePair<ulong, OperationAdmissionGuard> pair in
                operationAdmissionGuards)
            {
                pair.Value.Retired = true;
                pair.Value.Admission = null;
                RememberRetiredAdmissionGuard(pair.Key, pair.Value);
            }
            admissionGuards.Clear();
            admissionGuardOwners.Clear();
            operationAdmissionGuards.Clear();
            ulong[] failed = tracker.FailAll(reason);
            if (failed.Length > 0 && log != null)
            {
                log("[HostCommandClient] " + failed.Length + " request(s) failed on close: " + reason);
            }
            return failed;
        }

        /// <summary>
        /// The host's departure closes the sender. Only the host is keyed here.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            if (steamId == 0UL || steamId != hostSteamId || closed)
                return 0;

            Close(HostCommandTrackerCloseReason.Teardown);
            return 1;
        }

        /// <summary>
        /// Lobby exit and an epoch change both close the sender through the hub.
        /// The hub names the epoch change in one place only, the transport, so
        /// this release records the teardown reason for every cause. Each close
        /// fails the same requests either way; an epoch change seen by the
        /// heads store is recorded as an epoch change in <see cref="CheckBinding"/>.
        /// </summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            if (ReferenceEquals(current, this))
                current = null;
            if (closed)
                return 0;

            Close(HostCommandTrackerCloseReason.Teardown);
            return 1;
        }

        /// <summary>
        /// The sender keeps no admission generation, so it cannot judge a key a
        /// caller brings. It is closed by the host's departure and by
        /// ReleaseAll, and this sweep releases nothing.
        /// </summary>
        public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
        {
            return 0;
        }

        /// <summary>
        /// Refuse the sender when the heads store is released or has moved to
        /// another epoch. Either way the sender closes, and every request it
        /// held is failed.
        /// </summary>
        private bool CheckBinding(out HostCommandClientFailure failure)
        {
            if (closed)
            {
                failure = HostCommandClientFailure.Closed;
                return false;
            }
            if (heads.IsReleased)
            {
                Close(HostCommandTrackerCloseReason.Teardown);
                failure = HostCommandClientFailure.Closed;
                return false;
            }
            if (heads.SessionEpoch != sessionEpoch)
            {
                Close(HostCommandTrackerCloseReason.EpochChanged);
                failure = HostCommandClientFailure.StoreEpochMismatch;
                return false;
            }

            failure = HostCommandClientFailure.None;
            return true;
        }

        private static HostCommandClientFailure MapTrackerFailure(HostCommandTrackerFailure failure)
        {
            switch (failure)
            {
                case HostCommandTrackerFailure.Closed:
                    return HostCommandClientFailure.Closed;
                case HostCommandTrackerFailure.SenderIsNotHost:
                    return HostCommandClientFailure.SenderIsNotHost;
                case HostCommandTrackerFailure.SessionEpochMismatch:
                case HostCommandTrackerFailure.ActorMismatch:
                    return HostCommandClientFailure.NotForThisActor;
                case HostCommandTrackerFailure.UndecodableResult:
                    return HostCommandClientFailure.MalformedResult;
                case HostCommandTrackerFailure.UnknownOperation:
                    return HostCommandClientFailure.NotInFlight;
                case HostCommandTrackerFailure.ResultMismatch:
                    return HostCommandClientFailure.ResultMismatch;
                default:
                    return HostCommandClientFailure.TrackerRefused;
            }
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                    return false;
            }
            return true;
        }
    }
}
