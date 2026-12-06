using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        // Each supported subsystem owns an independent offer and applied receipt.
        // The other refresh cursor is not an ACK and cannot release simulation.
        private void TickInitialBaseline(StateBaselineKind kind, ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, PendingStateReceiver pending)
        {
            // This check must precede lifetime getters, receiver resets, retry
            // timers, capture callbacks and sequence reservation.
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || pending?.Request == null ||
                !pending.Request.EnsureEnvelopeCoverage()) return;
            // A peer whose load failed is asked to leave. No lane captures,
            // re-arms or sends for it, including lanes ticked after the failing
            // one in the same pass.
            if (pending.LoadFailed) return;
            var baseline = PendingBaseline(pending, kind);
            object receiver = BaselineReceiver(receivers, kind);
            if (baseline == null || receiver == null) return;
            // A failed lane is terminal for this request. Nothing below may
            // recapture, re-arm or send for it; only a new admission does.
            if (baseline.Failed) return;
            object lifetime = BaselineReceiverLifetime(kind, receiver);
            // Inventory, parity and Craft offers also retain an exact per-peer reliable lifetime.
            // A reset peer is re-enrolled without revoking another peer's lane.
            bool sameLifetime = ReferenceEquals(baseline.Receiver, receiver) &&
                ReferenceEquals(baseline.ReceiverLifetime, lifetime);
            bool samePeerLifetime = IsBaselineTransportPeerLifetimeCurrent(
                kind, pending.Request.ActorSteamId, baseline.TransportPeerLifetime);
            if (sameLifetime && samePeerLifetime &&
                (baseline.Applied || Time.realtimeSinceStartup < baseline.NextSendAt)) return;
            if (!CanDispatchStateReceiver(session, state, receivers, pending)) return;
            object peerLifetime = CaptureBaselineTransportPeerLifetime(
                kind, pending.Request.ActorSteamId);
            if (((kind == StateBaselineKind.InventorySnapshot || kind == StateBaselineKind.ParitySnapshot ||
                  kind == StateBaselineKind.CraftSnapshot) &&
                 peerLifetime == null) ||
                !CanDispatchStateReceiver(session, state, receivers, pending) ||
                !IsBaselineTransportPeerLifetimeCurrent(
                    kind, pending.Request.ActorSteamId, peerLifetime)) return;
            if (!ReferenceEquals(baseline.Receiver, receiver) ||
                !ReferenceEquals(baseline.ReceiverLifetime, lifetime) ||
                !ReferenceEquals(baseline.TransportPeerLifetime, peerLifetime))
            {
                baseline.Receiver = receiver;
                baseline.ReceiverLifetime = lifetime;
                baseline.TransportPeerLifetime = peerLifetime;
                baseline.Offer = null;
                baseline.Applied = false;
                // The receiver the offer or receipt described is gone. That is
                // not the peer's stall, so it spends none of the lane's bounds.
                baselineConvergence.RecordReceiverLifetimeLost(
                    pending.Request.ActorSteamId, pending.Request.RequestId, (byte)kind);
            }
            if (baseline.Applied || Time.realtimeSinceStartup < baseline.NextSendAt) return;
            // Judge the outstanding offer before the retry timer is reserved.
            // The tracker call is passive and follows every callback-capable
            // proof above. Its only inputs are offers adopted here and exact
            // receipts: the send result below is never one of them.
            BaselineStallAction verdict = baselineConvergence.Evaluate(
                pending.Request.ActorSteamId, (byte)kind, Time.realtimeSinceStartup,
                out BaselineFailureReason failure);
            if (verdict == BaselineStallAction.Fail)
            {
                // Retire the offer with the lane so a late receipt for it is
                // inert, then report. The observer may reenter; nothing is read
                // or written for this lane after it.
                baseline.Failed = true;
                baseline.FailureReason = failure;
                baseline.Offer = null;
                // Fails the peer's load while its join is incomplete. Passive
                // bookkeeping on the exact entry judged here, before any observer.
                MarkPeerLoadFailed(pending, kind, failure);
                ReportPeerBaselineFailed(pending.Request.ActorSteamId, kind, failure);
                return;
            }
            if (verdict == BaselineStallAction.Reconcile)
            {
                // A reachable peer left this offer unanswered for the whole
                // stall window. Repeating the same bytes cannot help, so drop
                // them; the capture below reserves a newer sequence.
                baseline.Offer = null;
                CoopMod.Logger.LogInfo("[StateReadiness] " + kind + " baseline unanswered by " +
                    pending.Request.ActorSteamId + "; capturing a fresh offer.");
            }
            baseline.NextSendAt = Time.realtimeSinceStartup + StateReceiverRetrySeconds;
            try
            {
                if (baseline.Offer == null)
                {
                    if (!TryCaptureInitialBaseline(kind, receiver,
                            () => CanDispatchStateReceiver(session, state, receivers, pending), out var payload)) return;
                    ulong parityTransportNonce = 0UL;
                    PlayerCampaignBaselineSnapshot parityCapture = null;
                    if (kind == StateBaselineKind.ParitySnapshot)
                    {
                        if (!PlayerCampaignBaselineCodec.TryDecode(payload, out parityCapture) ||
                            parityCapture.OriginSteamId != session.HostSteamId) return;
                        parityTransportNonce = parityCapture.TransportSessionNonce;
                    }
                    // Captures remain valid across ordinary inventory sequence
                    // advances and other peers' captures. Native lifetime loss
                    // or a client-reported stale sequence requires a fresh one.
                    lifetime = BaselineReceiverLifetime(kind, receiver);
                    bool paritySequenceOvertakenInSameTransport =
                        kind == StateBaselineKind.ParitySnapshot && baseline.HasOfferedSequence &&
                        parityTransportNonce == baseline.LastOfferedTransportNonce &&
                        (parityCapture == null || parityCapture.Sequence <= baseline.LastOfferedSequence);
                    bool createBaselineMessage = StateBaselineMessage.TryCreateSnapshot(
                        pending.Request, kind, payload, out var captured);
                    if (lifetime == null || !createBaselineMessage ||
                        paritySequenceOvertakenInSameTransport ||
                        ((kind == StateBaselineKind.InventorySnapshot || kind == StateBaselineKind.CraftSnapshot ||
                          kind == StateBaselineKind.WeatherSharedSnapshot || kind == StateBaselineKind.QuestSharedSnapshot ||
                          kind == StateBaselineKind.ZoneNavSharedSnapshot || kind == StateBaselineKind.DungeonSavedSnapshot) &&
                         baseline.HasOfferedSequence && captured.Sequence <= baseline.LastOfferedSequence) ||
                        !captured.EnsureEnvelopeCoverage() ||
                        !CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !ReferenceEquals(baseline.Receiver, receiver) ||
                        !IsBaselineTransportPeerLifetimeCurrent(
                            kind, pending.Request.ActorSteamId, peerLifetime) ||
                        !IsBaselineReceiverLifetimeCurrent(kind, receiver, lifetime) ||
                        !captured.EnsureEnvelopeCoverage() || !pending.Request.EnsureEnvelopeCoverage()) return;
                    baseline.ReceiverLifetime = lifetime;
                    baseline.Offer = captured;
                    baseline.LastOfferedSequence = captured.Sequence;
                    baseline.HasOfferedSequence = true;
                    if (kind == StateBaselineKind.ParitySnapshot)
                        baseline.LastOfferedTransportNonce = parityTransportNonce;
                    // Recorded with the adoption and before transport, so a
                    // synchronous receipt finds the tracked offer. The offer
                    // generation, not the wire sequence, is the revision: it
                    // is the only per-lane number that always advances here.
                    // The wire sequence is stored beside it, because it is what
                    // the receiver saw and so what both ends write into the
                    // final summary.
                    baseline.OfferGeneration++;
                    baselineConvergence.RecordOffer(pending.Request.ActorSteamId,
                        pending.Request.RequestId, (byte)kind, baseline.OfferGeneration,
                        captured.Sequence, captured.CopyDigest(), Time.realtimeSinceStartup);
                }
                // Publish before transport: a synchronous applied/stale receipt
                // must find this exact offer. Send-return never resurrects it.
                var offer = baseline.Offer;
                var coordinatorTransport = stateReceiverTransport;
                stateReceiverTransport.TrySendStateBaseline(offer, () =>
                {
                    // Run every callback-capable readiness and adapter query
                    // first. A reentrant exact Stale receipt can retire this
                    // offer during offer validation, so the terminal proof
                    // must reread every coordinator identity afterward.
                    if (!CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !IsBaselineReceiverOfferCurrent(kind, receiver, offer)) return false;

                    return offer.EnsureEnvelopeCoverage() &&
                        pending.Request.EnsureEnvelopeCoverage() &&
                        SameReadyRequest(pending.Request, offer.Request) &&
                        ReferenceEquals(stateReceiverSession, session) &&
                        ReferenceEquals(nativeStateReadiness, state) &&
                        ReferenceEquals(stateReceiverTransport, coordinatorTransport) &&
                        ReferenceEquals(coordinatorTransport, SteamP2PManager.Instance) &&
                        pendingStateReceivers.TryGetValue(pending.Request.ActorSteamId, out var currentPending) &&
                        ReferenceEquals(currentPending, pending) &&
                        SameReadyRequest(currentPending.Request, offer.Request) &&
                        ReferenceEquals(baseline.Receiver, receiver) &&
                        ReferenceEquals(receiver, BaselineReceiver(receivers, kind)) &&
                        ReferenceEquals(baseline.ReceiverLifetime, lifetime) &&
                        ReferenceEquals(baseline.TransportPeerLifetime, peerLifetime) &&
                        ReferenceEquals(baseline.Offer, offer) && !baseline.Applied &&
                        IsBaselineReceiverLifetimePassivelyCurrent(kind, receiver, lifetime) &&
                        IsBaselineTransportPeerLifetimeCurrent(
                            kind, pending.Request.ActorSteamId, peerLifetime) &&
                        IsBaselineReceiverOfferPassivelyCurrent(
                            kind, receiver, offer, lifetime);
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] " + kind + " baseline deferred: " + ex.Message);
            }
        }

        // A member's request for an authoritative world-object snapshot (B6). The host charges one
        // answer only after every check passes: the request names this session, its sender is the
        // request's actor and is admitted to the party, and its digest names the host's current
        // world generation. A refusal changes nothing; an accepted request is answered once, to that
        // member only (WGOStateSync.AnswerWorldObjectResync).
        private bool NoteHostWorldObjectResync(ActorOperationSessionBinding session, CSteamID sender,
            PendingStateReceiver pending, StateBaselineMessage message)
        {
            WGOStateSync sync = WGOStateSync.Instance;
            if (session == null || session.Role != ActorOperationSessionRole.Host || sync == null ||
                pending == null || pending.Request == null || pending.LoadFailed || message == null ||
                message.Kind != StateBaselineKind.WorldObjectResync ||
                sender.m_SteamID == 0UL || sender.m_SteamID != message.Request.ActorSteamId ||
                !message.Request.MatchesSession(session) ||
                !SameReadyRequest(pending.Request, message.Request) ||
                !IsCurrentPartyHostPeerAdmission(session, sender.m_SteamID, pending, message.Request) ||
                !sync.TryGetWorldObjectResyncGeneration(out ulong generation) ||
                !WorldObjectResyncGate.Matches(message.CopyDigest(), generation, message.Sequence))
                return false;
            // The bound is charged only once the answer has started, so a refused request changes nothing.
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!worldObjectResyncs.Allows(sender.m_SteamID, now)) return false;
            if (!sync.AnswerWorldObjectResync(sender.m_SteamID, message.Sequence)) return false;
            worldObjectResyncs.Charge(sender.m_SteamID, now);
            return true;
        }

        // A member's request for an authoritative world-object snapshot. It is built on the
        // member's current ready request and sent through the same current-session checks as the
        // party recovery request.
        internal bool TrySendWorldObjectResync(ulong worldGenerationId, uint afterSequence)
        {
            var session = stateReceiverSession;
            var state = nativeStateReadiness;
            SteamP2PManager transport = stateReceiverTransport;
            if (session == null || session.Role != ActorOperationSessionRole.Client || state == null ||
                transport == null || state.Request == null ||
                !IsCurrentPartyClientRequest(session, state, transport, state.Request) ||
                !StateBaselineMessage.TryCreateWorldObjectResync(state.Request, worldGenerationId,
                    afterSequence, out StateBaselineMessage message))
                return false;
            StateReceiverReady request = state.Request;
            return transport.TrySendStateBaseline(message, () =>
                IsCurrentPartyClientRequest(session, state, transport, request));
        }

        private static bool SameReadyRequest(StateReceiverReady a, StateReceiverReady b) =>
            a != null && b != null && a.LobbyId == b.LobbyId && a.HostSteamId == b.HostSteamId &&
            a.SessionEpoch == b.SessionEpoch && a.ActorSteamId == b.ActorSteamId && a.RequestId == b.RequestId;

        private bool CanReceiveInitialBaseline(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, StateBaselineMessage message)
        {
            if (message == null || session == null || state == null || !message.EnsureEnvelopeCoverage() ||
                session.Role != ActorOperationSessionRole.Client ||
                !(state.Announced || state.SendingReady) || !SameReadyRequest(state.Request, message.Request) ||
                !IsNativeReceiverReady(session, state) || !HasCurrentStateReceiverProof(session, state, receivers))
                return false;
            // Native readiness and actor-resume proofs above can reenter. The
            // retained offer and nested request must still pass immediately
            // before the caller applies or records the result.
            return StateBaselineMessage.EnsureRecordTypeCoverage() && message.EnsureEnvelopeCoverage() &&
                SameReadyRequest(state.Request, message.Request) &&
                ReferenceEquals(stateReceiverSession, session) && ReferenceEquals(nativeStateReadiness, state);
        }

        private void OnStateBaselineReceived(CSteamID sender, StateBaselineMessage message)
        {
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || message == null ||
                !message.EnsureEnvelopeCoverage()) return;
            var session = stateReceiverSession;
            var state = nativeStateReadiness;
            if (message == null || session == null || state == null ||
                !message.Request.MatchesSession(session) || !IsStateReceiverSessionCurrent(session)) return;
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || !message.EnsureEnvelopeCoverage()) return;
            var receivers = CaptureReadyStateReceivers();
            if (receivers == null || !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                !message.EnsureEnvelopeCoverage()) return;
            if (session.Role == ActorOperationSessionRole.Host)
            {
                if (message.IsSnapshot || sender.m_SteamID != message.Request.ActorSteamId ||
                    !pendingStateReceivers.TryGetValue(sender.m_SteamID, out var pending)) return;
                // Frames that are no lane's receipt: the receiver's final report and the
                // receipts for the optional refresh lanes. The notice is host-authored and
                // is never acted on here.
                if (message.Kind == StateBaselineKind.PartyLoadConfirmed)
                {
                    if (!SameReadyRequest(pending.Request, message.Request) ||
                        !IsCurrentPartyHostPeerAdmission(session,
                            sender.m_SteamID, pending, message.Request))
                        return;
                    NoteHostPartyLoadConfirmed(session, sender.m_SteamID,
                        message.Sequence, message.CopyDigest());
                    return;
                }
                if (message.Kind == StateBaselineKind.PartyHeadRecovery)
                {
                    if (!SameReadyRequest(pending.Request, message.Request) ||
                        !IsCurrentPartyHostPeerAdmission(session,
                            sender.m_SteamID, pending, message.Request))
                        return;
                    NoteHostPartyHeadRecovery(session, sender.m_SteamID,
                        message.Sequence, message.CopyDigest());
                    return;
                }
                if (message.Kind == StateBaselineKind.WorldObjectResync)
                {
                    NoteHostWorldObjectResync(session, sender, pending, message);
                    return;
                }
                if (message.Kind == StateBaselineKind.ConvergenceReport)
                {
                    HandleConvergenceReport(session, state, receivers, sender, pending, message);
                    return;
                }
                if (StateBaselineMessage.IsRefreshReceiptKind(message.Kind))
                {
                    HandleRefreshReceipt(session, state, receivers, sender, pending, message);
                    return;
                }
                if (message.Kind == StateBaselineKind.ConvergenceNotice) return;
                var baseline = PendingBaseline(pending, message.SnapshotKind);
                if (baseline != null && !IsBaselineReceiverLifetimeCurrent(message.SnapshotKind, baseline.Receiver, baseline.ReceiverLifetime))
                {
                    if (!message.EnsureEnvelopeCoverage()) return;
                    baseline.Offer = null;
                    baseline.Applied = false;
                    baseline.ReceiverLifetime = null;
                    baseline.TransportPeerLifetime = null;
                    baselineConvergence.RecordReceiverLifetimeLost(
                        sender.m_SteamID, pending.Request.RequestId, (byte)message.SnapshotKind);
                    return;
                }
                if (baseline != null && !IsBaselineTransportPeerLifetimeCurrent(
                        message.SnapshotKind, sender.m_SteamID,
                        baseline.TransportPeerLifetime))
                {
                    if (!message.EnsureEnvelopeCoverage()) return;
                    baseline.Offer = null;
                    baseline.Applied = false;
                    baseline.ReceiverLifetime = null;
                    baseline.TransportPeerLifetime = null;
                    baselineConvergence.RecordReceiverLifetimeLost(
                        sender.m_SteamID, pending.Request.RequestId, (byte)message.SnapshotKind);
                    return;
                }
                var offer = baseline?.Offer;
                if (offer == null || !offer.MatchesOffer(message) ||
                    !CanDispatchStateReceiver(session, state, receivers, pending) ||
                    !ReferenceEquals(baseline.Receiver, BaselineReceiver(receivers, message.SnapshotKind)) ||
                    !IsBaselineTransportPeerLifetimeCurrent(
                        message.SnapshotKind, sender.m_SteamID,
                        baseline.TransportPeerLifetime) ||
                    !IsBaselineReceiverLifetimeCurrent(message.SnapshotKind, baseline.Receiver, baseline.ReceiverLifetime) ||
                    !ReferenceEquals(baseline.Offer, offer)) return;
                if (message.IsApplied && !baseline.Applied)
                {
                    if (!message.EnsureEnvelopeCoverage() ||
                        !CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !IsBaselineReceiverOfferCurrent(
                            message.SnapshotKind, baseline.Receiver, offer) ||
                        !message.EnsureEnvelopeCoverage() ||
                        !ReferenceEquals(stateReceiverSession, session) ||
                        !ReferenceEquals(nativeStateReadiness, state) ||
                        !pendingStateReceivers.TryGetValue(sender.m_SteamID, out var currentAppliedPending) ||
                        !ReferenceEquals(currentAppliedPending, pending) ||
                        !SameReadyRequest(pending.Request, message.Request) ||
                        !ReferenceEquals(baseline.Receiver, BaselineReceiver(receivers, message.SnapshotKind)) ||
                        !ReferenceEquals(baseline.Offer, offer) ||
                        !IsBaselineReceiverLifetimePassivelyCurrent(
                            message.SnapshotKind, baseline.Receiver, baseline.ReceiverLifetime) ||
                        !IsBaselineTransportPeerLifetimeCurrent(
                            message.SnapshotKind, sender.m_SteamID,
                            baseline.TransportPeerLifetime) ||
                        !IsBaselineReceiverOfferPassivelyCurrent(
                            message.SnapshotKind, baseline.Receiver, offer,
                            baseline.ReceiverLifetime)) return;
                    baseline.Applied = true;
                    // Only this exact receipt, validated above, is evidence.
                    baselineConvergence.RecordApplied(sender.m_SteamID, pending.Request.RequestId,
                        (byte)message.SnapshotKind, baseline.OfferGeneration, offer.CopyDigest());
                    CoopMod.Logger.LogInfo("[StateReadiness] " + message.SnapshotKind + " baseline applied for " +
                        sender.m_SteamID + " (sequence " + offer.Sequence + ").");
                }
                else if (message.IsStale && !baseline.Applied)
                {
                    if (!message.EnsureEnvelopeCoverage() ||
                        !CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !IsBaselineReceiverOfferCurrent(
                            message.SnapshotKind, baseline.Receiver, offer) ||
                        !ReferenceEquals(stateReceiverSession, session) ||
                        !ReferenceEquals(nativeStateReadiness, state) ||
                        !pendingStateReceivers.TryGetValue(sender.m_SteamID, out var currentStalePending) ||
                        !ReferenceEquals(currentStalePending, pending) ||
                        !SameReadyRequest(pending.Request, message.Request) ||
                        !ReferenceEquals(baseline.Receiver, BaselineReceiver(receivers, message.SnapshotKind)) ||
                        !ReferenceEquals(baseline.Offer, offer) ||
                        !IsBaselineReceiverLifetimePassivelyCurrent(
                            message.SnapshotKind, baseline.Receiver, baseline.ReceiverLifetime) ||
                        !IsBaselineTransportPeerLifetimeCurrent(
                            message.SnapshotKind, sender.m_SteamID,
                            baseline.TransportPeerLifetime) ||
                        !IsBaselineReceiverOfferPassivelyCurrent(
                            message.SnapshotKind, baseline.Receiver, offer,
                            baseline.ReceiverLifetime)) return;
                    baseline.Offer = null; // next throttled attempt reserves a newer subsystem sequence
                    // The receiver answered, so this is not a stall; the answer
                    // is still counted against the lane's stale bound.
                    baselineConvergence.RecordStale(sender.m_SteamID, pending.Request.RequestId,
                        (byte)message.SnapshotKind, baseline.OfferGeneration, offer.CopyDigest());
                }
                return;
            }
            if (message.Kind == StateBaselineKind.PartyHeadNotice)
            {
                if (sender.m_SteamID == session.HostSteamId &&
                    !state.ApplyingInitialBaseline &&
                    CanReceiveInitialBaseline(session, state, receivers, message))
                    NoteClientPartyHeadNotice(session, state, message.Sequence,
                        message.CopyPayload());
                return;
            }
            if (message.Kind == StateBaselineKind.PartyHeadDeltas)
            {
                if (sender.m_SteamID == session.HostSteamId &&
                    !state.ApplyingInitialBaseline &&
                    CanReceiveInitialBaseline(session, state, receivers, message))
                    NoteClientPartyHeadDeltas(session, state, message.Sequence,
                        message.CopyPayload());
                return;
            }
            if (message.Kind == StateBaselineKind.PartyHeadBaseline)
            {
                if (sender.m_SteamID == session.HostSteamId &&
                    !state.ApplyingInitialBaseline &&
                    CanReceiveInitialBaseline(session, state, receivers, message))
                    NoteClientPartyHeadBaseline(session, state, message.CopyPayload());
                return;
            }
            // The host's final convergence notice is no offer: it is answered with this
            // player's own summary and never applied.
            if (message.Kind == StateBaselineKind.ConvergenceNotice)
            {
                if (sender.m_SteamID == session.HostSteamId && !state.ApplyingInitialBaseline)
                    HandleConvergenceNotice(session, state, receivers, message);
                return;
            }
            if (sender.m_SteamID != session.HostSteamId || !message.IsSnapshot ||
                state.ApplyingInitialBaseline || !CanReceiveInitialBaseline(session, state, receivers, message)) return;
            object receiver = BaselineReceiver(receivers, message.SnapshotKind);
            var applied = AppliedBaseline(state, message.SnapshotKind);
            if (receiver == null || applied == null) return;
            object transportPeerLifetime = CaptureBaselineTransportPeerLifetime(
                message.SnapshotKind, session.HostSteamId);
            if (((message.SnapshotKind == StateBaselineKind.InventorySnapshot ||
                  message.SnapshotKind == StateBaselineKind.ParitySnapshot ||
                  message.SnapshotKind == StateBaselineKind.CraftSnapshot) &&
                 transportPeerLifetime == null) ||
                !IsBaselineTransportPeerLifetimeCurrent(
                    message.SnapshotKind, session.HostSteamId,
                    transportPeerLifetime) ||
                !CanReceiveInitialBaseline(session, state, receivers, message)) return;
            state.ApplyingInitialBaseline = true;
            try
            {
                if (!ReferenceEquals(applied.Receiver, receiver) ||
                    !IsBaselineReceiverLifetimeCurrent(message.SnapshotKind, receiver, applied.ReceiverLifetime) ||
                    !IsBaselineTransportPeerLifetimeCurrent(
                        message.SnapshotKind, session.HostSteamId,
                        applied.TransportPeerLifetime))
                {
                    if (!message.EnsureEnvelopeCoverage()) return;
                    applied.Offer = null;
                    applied.Receiver = null;
                    applied.ReceiverLifetime = null;
                    applied.TransportPeerLifetime = null;
                }
                bool alreadyApplied = ReferenceEquals(applied.Receiver, receiver) &&
                    applied.Offer?.MatchesOffer(message) == true &&
                    ReferenceEquals(applied.TransportPeerLifetime, transportPeerLifetime) &&
                    IsBaselineReceiverLifetimeCurrent(message.SnapshotKind, receiver, applied.ReceiverLifetime);
                object installedLifetime = null;
                StateBaselineKind? result = alreadyApplied ? AppliedKind(message.SnapshotKind) :
                    ApplyInitialBaseline(message, sender, receiver,
                        () => CanReceiveInitialBaseline(session, state, receivers, message), out installedLifetime);
                if (!result.HasValue) return;
                object lifetime = alreadyApplied
                    ? applied.ReceiverLifetime
                    : result.Value == AppliedKind(message.SnapshotKind) &&
                      message.SnapshotKind == StateBaselineKind.CraftSnapshot
                        ? installedLifetime
                        : result.Value == AppliedKind(message.SnapshotKind)
                        ? BaselineReceiverLifetime(message.SnapshotKind, receiver)
                        : null;
                // Retain the adapter's exact installed lifetime before any
                // later readiness callback can replace its subscription or
                // native parameter bag. A fresh token after such a callback
                // cannot bless evidence produced under the old scope.
                if ((result.Value == AppliedKind(message.SnapshotKind) && lifetime == null) ||
                    !message.EnsureEnvelopeCoverage() ||
                    !CanReceiveInitialBaseline(session, state, receivers, message)) return;
                var receipt = StateBaselineMessage.CreateReceipt(message, result.Value);
                if (receipt == null) return;
                if (receipt.IsApplied)
                {
                    // Finish callback-capable readiness work before the final
                    // passive receiver/session/transport proof and receipt
                    // publication. No native or adapter query follows it.
                    if (!message.EnsureEnvelopeCoverage() ||
                        !CanReceiveInitialBaseline(session, state, receivers, message) ||
                        !ReferenceEquals(stateReceiverSession, session) ||
                        !ReferenceEquals(nativeStateReadiness, state) ||
                        !SameReadyRequest(state.Request, message.Request) ||
                        !IsBaselineReceiverLifetimePassivelyCurrent(
                            message.SnapshotKind, receiver, lifetime) ||
                        !IsBaselineTransportPeerLifetimeCurrent(
                            message.SnapshotKind, session.HostSteamId,
                            transportPeerLifetime) ||
                        !IsBaselineReceiverAppliedOfferPassivelyCurrent(
                            message.SnapshotKind, receiver, message, lifetime)) return;

                    if (!alreadyApplied)
                    {
                    applied.Offer = message;
                    applied.Receiver = receiver;
                    applied.ReceiverLifetime = lifetime;
                    applied.TransportPeerLifetime = transportPeerLifetime;
                    }
                }
                // A retained exact receipt may be re-ACKed after periodic state
                // advances, without rolling it backwards or granting perks twice.
                stateReceiverTransport.TrySendStateBaseline(receipt, () =>
                {
                    if (!CanReceiveInitialBaseline(session, state, receivers, message))
                        return false;
                    return ReferenceEquals(stateReceiverSession, session) &&
                        ReferenceEquals(nativeStateReadiness, state) &&
                        SameReadyRequest(state.Request, message.Request) &&
                        IsBaselineTransportPeerLifetimeCurrent(
                            message.SnapshotKind, session.HostSteamId,
                            transportPeerLifetime) &&
                        (!receipt.IsApplied ||
                         (ReferenceEquals(applied.Receiver, receiver) &&
                          ReferenceEquals(applied.ReceiverLifetime, lifetime) &&
                          ReferenceEquals(applied.TransportPeerLifetime, transportPeerLifetime) &&
                          IsBaselineReceiverLifetimePassivelyCurrent(
                              message.SnapshotKind, receiver, lifetime) &&
                          IsBaselineReceiverAppliedOfferPassivelyCurrent(
                              message.SnapshotKind, receiver, message, lifetime) &&
                          applied.Offer?.MatchesOffer(message) == true));
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] " + message.SnapshotKind + " baseline receipt deferred: " + ex.Message);
            }
            finally { state.ApplyingInitialBaseline = false; }
        }

        private static PendingInitialBaseline PendingBaseline(PendingStateReceiver pending, StateBaselineKind kind) =>
            kind == StateBaselineKind.InventorySnapshot ? pending.Inventory :
            kind == StateBaselineKind.TechnologySnapshot ? pending.Technology :
            kind == StateBaselineKind.WorkerSnapshot ? pending.Workers :
            kind == StateBaselineKind.WeatherSharedSnapshot ? pending.Weather :
            kind == StateBaselineKind.QuestSharedSnapshot ? pending.QuestRecords :
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? pending.Navigation :
            kind == StateBaselineKind.DungeonSavedSnapshot ? pending.Dungeons :
            kind == StateBaselineKind.ParitySnapshot ? pending.Parity :
            kind == StateBaselineKind.CraftSnapshot ? pending.Craft : null;

        private static AppliedInitialBaseline AppliedBaseline(NativeStateReadiness state, StateBaselineKind kind) =>
            kind == StateBaselineKind.InventorySnapshot ? state.Inventory :
            kind == StateBaselineKind.TechnologySnapshot ? state.Technology :
            kind == StateBaselineKind.WorkerSnapshot ? state.Workers :
            kind == StateBaselineKind.WeatherSharedSnapshot ? state.Weather :
            kind == StateBaselineKind.QuestSharedSnapshot ? state.QuestRecords :
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? state.Navigation :
            kind == StateBaselineKind.DungeonSavedSnapshot ? state.Dungeons :
            kind == StateBaselineKind.ParitySnapshot ? state.Parity :
            kind == StateBaselineKind.CraftSnapshot ? state.Craft : null;

        private static object BaselineReceiver(object[] receivers, StateBaselineKind kind) =>
            kind == StateBaselineKind.InventorySnapshot ? receivers[0] :
            kind == StateBaselineKind.TechnologySnapshot ? receivers[4] :
            kind == StateBaselineKind.WorkerSnapshot ? receivers[7] :
            kind == StateBaselineKind.WeatherSharedSnapshot ? receivers[1] :
            kind == StateBaselineKind.QuestSharedSnapshot ? receivers[5] :
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? receivers[6] :
            kind == StateBaselineKind.DungeonSavedSnapshot ? receivers[8] :
            kind == StateBaselineKind.ParitySnapshot ? receivers[2] :
            kind == StateBaselineKind.CraftSnapshot ? receivers[3] : null;

        private static object BaselineReceiverLifetime(StateBaselineKind kind, object receiver) =>
            kind == StateBaselineKind.InventorySnapshot
                ? ((InventorySync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.WeatherSharedSnapshot
                ? ((WeatherSync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.QuestSharedSnapshot
                ? ((QuestSync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.ZoneNavSharedSnapshot
                ? ((ZoneNavSync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.DungeonSavedSnapshot
                ? ((DungeonSync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.ParitySnapshot
                ? ((PlayerParitySync)receiver)?.ReceiverBaselineLifetimeToken :
            kind == StateBaselineKind.CraftSnapshot
                ? ((CraftSync)receiver)?.ReceiverBaselineLifetimeToken : receiver;

        private object CaptureBaselineTransportPeerLifetime(
            StateBaselineKind kind, ulong peerSteamId)
        {
            if (kind == StateBaselineKind.CraftSnapshot)
            {
                var craftTransport = stateReceiverTransport;
                var craftReliable = craftTransport?.Reliable;
                var craftPeer = new CSteamID(peerSteamId);
                return craftReliable != null && peerSteamId != 0UL &&
                    craftReliable.TryCaptureRemoteNonceLifetime(craftPeer, out _, out object craftLifetime) &&
                    ReferenceEquals(craftTransport, stateReceiverTransport) &&
                    ReferenceEquals(craftTransport, SteamP2PManager.Instance) &&
                    ReferenceEquals(craftReliable, craftTransport.Reliable) &&
                    craftReliable.IsRemoteNonceLifetimeCurrent(craftPeer, craftLifetime)
                    ? craftLifetime : null;
            }
            if (kind != StateBaselineKind.InventorySnapshot && kind != StateBaselineKind.ParitySnapshot) return null;
            var transport = stateReceiverTransport;
            var reliable = transport?.Reliable;
            if (transport == null || reliable == null || peerSteamId == 0UL) return null;
            object lifetime = reliable.CaptureZoneNavQueueLifetime(new CSteamID(peerSteamId));
            return lifetime != null && ReferenceEquals(transport, stateReceiverTransport) &&
                ReferenceEquals(transport, SteamP2PManager.Instance) &&
                ReferenceEquals(reliable, transport.Reliable) &&
                reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(peerSteamId), lifetime)
                ? lifetime
                : null;
        }

        private bool IsBaselineTransportPeerLifetimeCurrent(
            StateBaselineKind kind, ulong peerSteamId, object lifetime)
        {
            if (kind == StateBaselineKind.CraftSnapshot)
            {
                var craftTransport = stateReceiverTransport;
                var craftReliable = craftTransport?.Reliable;
                return lifetime != null && peerSteamId != 0UL && craftReliable != null &&
                    ReferenceEquals(craftTransport, SteamP2PManager.Instance) &&
                    craftReliable.IsRemoteNonceLifetimeCurrent(new CSteamID(peerSteamId), lifetime);
            }
            if (kind != StateBaselineKind.InventorySnapshot && kind != StateBaselineKind.ParitySnapshot)
                return lifetime == null;
            var transport = stateReceiverTransport;
            var reliable = transport?.Reliable;
            return lifetime != null && peerSteamId != 0UL && reliable != null &&
                ReferenceEquals(transport, SteamP2PManager.Instance) &&
                reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(peerSteamId), lifetime);
        }

        private static bool IsBaselineReceiverLifetimeCurrent(StateBaselineKind kind, object receiver, object lifetime) =>
            lifetime != null && ReferenceEquals(BaselineReceiverLifetime(kind, receiver), lifetime);

        private static bool IsBaselineReceiverLifetimePassivelyCurrent(
            StateBaselineKind kind, object receiver, object lifetime)
        {
            if (kind == StateBaselineKind.InventorySnapshot)
                return receiver is InventorySync inventory &&
                    inventory.IsReceiverBaselineLifetimePassivelyCurrent(lifetime);
            if (kind == StateBaselineKind.ParitySnapshot)
                return receiver is PlayerParitySync parity &&
                    parity.IsReceiverBaselineLifetimePassivelyCurrent(lifetime);
            if (kind == StateBaselineKind.CraftSnapshot)
                return receiver is CraftSync craft &&
                    craft.IsReceiverBaselineLifetimePassivelyCurrent(lifetime);
            return IsBaselineReceiverLifetimeCurrent(kind, receiver, lifetime);
        }

        private static bool IsBaselineReceiverOfferCurrent(
            StateBaselineKind kind, object receiver, StateBaselineMessage offer)
        {
            if (kind == StateBaselineKind.InventorySnapshot)
                return receiver is InventorySync inventory &&
                    inventory.IsReceiverBaselineOfferCurrent(offer);
            if (kind == StateBaselineKind.ParitySnapshot)
                return receiver is PlayerParitySync parity &&
                    parity.IsReceiverBaselineOfferCurrent(offer);
            if (kind == StateBaselineKind.CraftSnapshot)
                return receiver is CraftSync craft && offer != null &&
                    craft.IsCraftBaselineOfferCurrent(offer.Request.LobbyId, offer.Request.HostSteamId,
                        offer.Request.SessionEpoch, checked((uint)offer.Sequence));
            return true;
        }

        private static bool IsBaselineReceiverOfferPassivelyCurrent(
            StateBaselineKind kind, object receiver, StateBaselineMessage offer,
            object lifetime)
        {
            if (kind == StateBaselineKind.InventorySnapshot)
                return receiver is InventorySync inventory &&
                    inventory.IsReceiverBaselineOfferPassivelyCurrent(offer, lifetime);
            if (kind == StateBaselineKind.ParitySnapshot)
                return receiver is PlayerParitySync parity &&
                    parity.IsReceiverBaselineOfferPassivelyCurrent(offer, lifetime);
            if (kind == StateBaselineKind.CraftSnapshot)
                return receiver is CraftSync craft && offer != null &&
                    craft.IsCraftBaselineOfferPassivelyCurrent(offer.Request.LobbyId, offer.Request.HostSteamId,
                        offer.Request.SessionEpoch, offer.Request.ActorSteamId,
                        checked((uint)offer.Sequence), offer.CopyPayload(), lifetime);
            return true;
        }

        private static bool IsBaselineReceiverAppliedOfferPassivelyCurrent(
            StateBaselineKind kind, object receiver, StateBaselineMessage offer,
            object lifetime)
        {
            if (kind == StateBaselineKind.InventorySnapshot)
                return receiver is InventorySync inventory &&
                    inventory.IsReceiverBaselineAppliedOfferPassivelyCurrent(offer, lifetime);
            if (kind == StateBaselineKind.ParitySnapshot)
                return receiver is PlayerParitySync parity &&
                    parity.IsReceiverBaselineAppliedOfferPassivelyCurrent(offer, lifetime);
            if (kind == StateBaselineKind.CraftSnapshot)
                return receiver is CraftSync craft && offer != null &&
                    craft.IsCraftBaselineAppliedOfferPassivelyCurrent(offer.Request.LobbyId, offer.Request.HostSteamId,
                        offer.Request.SessionEpoch, offer.Request.ActorSteamId,
                        checked((uint)offer.Sequence), offer.CopyPayload(), lifetime);
            return true;
        }

        private static StateBaselineKind AppliedKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.InventorySnapshot ? StateBaselineKind.InventoryApplied :
            kind == StateBaselineKind.TechnologySnapshot ? StateBaselineKind.TechnologyApplied :
            kind == StateBaselineKind.WorkerSnapshot ? StateBaselineKind.WorkerApplied :
            kind == StateBaselineKind.WeatherSharedSnapshot ? StateBaselineKind.WeatherSharedApplied :
            kind == StateBaselineKind.QuestSharedSnapshot ? StateBaselineKind.QuestSharedApplied :
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? StateBaselineKind.ZoneNavSharedApplied :
            kind == StateBaselineKind.ParitySnapshot ? StateBaselineKind.ParityApplied :
            kind == StateBaselineKind.CraftSnapshot ? StateBaselineKind.CraftApplied : StateBaselineKind.DungeonSavedApplied;

        private static bool TryCaptureInitialBaseline(StateBaselineKind kind, object receiver,
            Func<bool> ready, out byte[] payload)
        {
            if (kind == StateBaselineKind.InventorySnapshot)
                return ((InventorySync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.ParitySnapshot)
                return ((PlayerParitySync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.TechnologySnapshot)
                return ((TechSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.WorkerSnapshot)
                return ((WorkerSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.WeatherSharedSnapshot)
                return ((WeatherSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.QuestSharedSnapshot)
                return ((QuestSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.ZoneNavSharedSnapshot)
                return ((ZoneNavSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.DungeonSavedSnapshot)
                return ((DungeonSync)receiver).TryCaptureReceiverBaseline(ready, out payload);
            if (kind == StateBaselineKind.CraftSnapshot)
                return ((CraftSync)receiver).TryCaptureCraftBaseline(ready, out payload);
            payload = null;
            return false;
        }

        private static StateBaselineKind? ApplyInitialBaseline(StateBaselineMessage message, CSteamID sender,
            object receiver, Func<bool> ready, out object installedLifetime)
        {
            installedLifetime = null;
            if (message.SnapshotKind == StateBaselineKind.InventorySnapshot)
            {
                var result = ((InventorySync)receiver).TryApplyReceiverBaseline(sender, message, ready);
                if (result == InventoryBaselineApplyResult.Applied) return StateBaselineKind.InventoryApplied;
                if (result == InventoryBaselineApplyResult.Stale) return StateBaselineKind.InventoryStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.TechnologySnapshot)
            {
                var result = ((TechSync)receiver).TryApplyReceiverBaseline(sender, message.CopyPayload(), ready);
                if (result == TechBaselineApplyResult.Applied) return StateBaselineKind.TechnologyApplied;
                if (result == TechBaselineApplyResult.Stale) return StateBaselineKind.TechnologyStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.WorkerSnapshot)
            {
                var result = ((WorkerSync)receiver).TryApplyReceiverBaseline(sender, message.CopyPayload(), ready);
                if (result == WorkerBaselineApplyResult.Applied) return StateBaselineKind.WorkerApplied;
                if (result == WorkerBaselineApplyResult.Stale) return StateBaselineKind.WorkerStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.WeatherSharedSnapshot)
            {
                // This receipt covers the checked shared timeline/nature projection,
                // not local/cinematic rendering or global world-entry release.
                var result = ((WeatherSync)receiver).TryApplyReceiverBaseline(sender, message.CopyPayload(), ready);
                if (result == WeatherBaselineApplyResult.Applied) return StateBaselineKind.WeatherSharedApplied;
                if (result == WeatherBaselineApplyResult.Stale) return StateBaselineKind.WeatherSharedStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.QuestSharedSnapshot)
            {
                // Only exact shared quest-record publication is certified here;
                // personal rewards, scripts, and whole story readiness are separate.
                var result = ((QuestSync)receiver).ApplyReceiverBaseline(message.CopyPayload(), sender, ready);
                if (result == QuestBaselineApplyResult.Applied) return StateBaselineKind.QuestSharedApplied;
                if (result == QuestBaselineApplyResult.Stale) return StateBaselineKind.QuestSharedStale;
                // Divergent conservative merges remain pending, never stale/applied.
            }
            else if (message.SnapshotKind == StateBaselineKind.ZoneNavSharedSnapshot)
            {
                // This certifies only the checked shared known-zone/indexed
                // activeSelf projection, not locks, UI, scripts or world release.
                var result = ((ZoneNavSync)receiver).ApplyReceiverBaseline(message.CopyPayload(), sender, ready);
                if (result == ZoneNavBaselineApplyResult.Applied) return StateBaselineKind.ZoneNavSharedApplied;
                if (result == ZoneNavBaselineApplyResult.Stale) return StateBaselineKind.ZoneNavSharedStale;
                // Fresh divergence stays pending. A consumed partial native
                // attempt may later be stale, never retroactively applied.
            }
            else if (message.SnapshotKind == StateBaselineKind.DungeonSavedSnapshot)
            {
                // This receipt certifies saved-registry publication only. It
                // does not prepare a floor, admit a player or release gameplay.
                var result = ((DungeonSync)receiver).TryApplyReceiverBaseline(sender, message.CopyPayload(), ready);
                if (result == DungeonBaselineApplyResult.Applied) return StateBaselineKind.DungeonSavedApplied;
                if (result == DungeonBaselineApplyResult.Stale) return StateBaselineKind.DungeonSavedStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.ParitySnapshot)
            {
                var result = ((PlayerParitySync)receiver).TryApplyReceiverBaseline(
                    sender, message, ready);
                if (result == PlayerCampaignBaselineApplyResult.Applied)
                    return StateBaselineKind.ParityApplied;
                if (result == PlayerCampaignBaselineApplyResult.Stale)
                    return StateBaselineKind.ParityStale;
            }
            else if (message.SnapshotKind == StateBaselineKind.CraftSnapshot)
            {
                var result = ((CraftSync)receiver).TryApplyCraftBaselineOffer(sender, message.CopyPayload(),
                    message.Request.LobbyId, message.Request.HostSteamId, message.Request.SessionEpoch,
                    message.Request.ActorSteamId, checked((uint)message.Sequence), ready, out installedLifetime);
                if (result == CraftBaselineApplyOutcome.Applied) return StateBaselineKind.CraftApplied;
                if (result == CraftBaselineApplyOutcome.Stale) return StateBaselineKind.CraftStale;
            }
            return null;
        }
    }
}
