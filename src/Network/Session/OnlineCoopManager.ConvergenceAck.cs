using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    // The final convergence acknowledgement and the receipts for the optional refresh
    // lanes. Both ride the existing baseline envelope (op 115, protocol 61).
    //
    // Final acknowledgement. Once the host's tracker says a peer applied every required
    // lane, the host sends it a notice: the SHA-256 of the canonical summary it holds. The
    // peer derives the same summary from the exact offers it retained, answers with a report
    // carrying those bytes, and releases its hold only if its own digest equals the notice.
    // The host compares the report with its record lane by lane: an exact match confirms the
    // join, a difference retires only the lanes that differ so they are captured and offered
    // again, and nothing else moves. Nothing in a report is trusted for anything but that
    // comparison, and a divergence is charged to a bound that no receipt forgives.
    //
    // Refresh receipts. The world-object and DLC refreshes stay broadcasts the sync
    // components make. The host notes the identity of what went out (the sequence and the
    // SHA-256 of its exact bytes) as the lane's offer to each admission still waiting; the
    // receiver, when it applies, overtakes or declines that snapshot, reports it with the
    // same identity bound to its own request. The world-object lane is optional: tracked,
    // bounded and reported, never part of the aggregate, the summary or the hold. A DLC
    // lane is required for an admission when the host runs it (revision 66): its applied
    // receipt, or its not-applicable receipt from a receiver whose option is off, settles
    // it, and it is part of the aggregate, the summary and the hold. Applying a broadcast
    // is the receipt; returning from the broadcast is not.
    public partial class OnlineCoopManager
    {
        private static byte[] Sha256Of(byte[] bytes)
        {
            if (bytes == null) return null;
            try
            {
                using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static PendingRefreshLane PendingRefresh(PendingStateReceiver pending, StateBaselineKind lane) =>
            pending == null ? null :
            lane == StateBaselineKind.WorldObjectSnapshot ? pending.WorldObjects :
            lane == StateBaselineKind.DlcRefugeeSnapshot ? pending.DlcRefugees :
            lane == StateBaselineKind.DlcTavernSnapshot ? pending.DlcTavern : null;

        private static PendingRefreshReceipt RefreshReceiptSlot(NativeStateReadiness state, StateBaselineKind lane) =>
            state == null ? null :
            lane == StateBaselineKind.WorldObjectSnapshot ? state.WorldObjectReceipt :
            lane == StateBaselineKind.DlcRefugeeSnapshot ? state.DlcRefugeeReceipt :
            lane == StateBaselineKind.DlcTavernSnapshot ? state.DlcTavernReceipt : null;

        // The component that makes a lane's refresh: the world-object sync (the one the tick
        // captured, which exists only when the live world-object sync is on) or the DLC sync.
        private static object RefreshLaneReceiver(StateBaselineKind lane, object[] receivers) =>
            lane == StateBaselineKind.WorldObjectSnapshot
                ? (receivers != null && receivers.Length > 9 ? receivers[9] : null)
                : DLCSync.Instance;

        // ------------------------------------------------------------------------------
        // Host: the notice and the report.

        // Maintenance pass for the final notices. For each admission whose request is
        // converged it announces the tracker's summary: once a second, at most
        // MaxConvergenceNoticeAttempts times, until the receiver's report is the same
        // summary. A request that stops being converged ends the announcement; the next
        // convergence announces afresh, with its own digest and its own attempts.
        private void TickConvergenceNotices(ActorOperationSessionBinding session, float now)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Host) return;
            foreach (var entry in new List<KeyValuePair<ulong, PendingStateReceiver>>(pendingStateReceivers))
            {
                var pending = entry.Value;
                if (pending == null || pending.Request == null || pending.LoadFailed) continue;
                ulong peer = entry.Key;
                ulong requestId = pending.Request.RequestId;
                if (!baselineConvergence.TryComputeSummary(peer, requestId, out _, out byte[] digest))
                {
                    if (pending.NoticeDigest != null) EndNoticeEpisode(pending);
                    continue;
                }

                if (!BaselineConvergencePolicy.DigestsMatch(pending.NoticeDigest, digest))
                {
                    pending.NoticeDigest = digest;
                    pending.NoticeAttempts = 0;
                    pending.NoticeEpisodeFirstSequence = 0UL;
                    pending.ReportedNoticeSequences.Clear();
                    pending.NextNoticeAt = 0f;
                    pending.JoinReleased = false;
                }

                if (pending.JoinReleased ||
                    pending.NoticeAttempts >= BaselineConvergencePolicy.MaxConvergenceNoticeAttempts ||
                    now < pending.NextNoticeAt || pending.NoticeSequence == ulong.MaxValue) continue;
                if (pending.NoticeAttempts == 0) LogDlcLanesNotRequired(peer, requestId);
                var target = new CSteamID(peer);
                if (!IsStateReceiverPeerCurrent(session, target, pending.Character) ||
                    !ReferenceEquals(stateReceiverSession, session) ||
                    !pendingStateReceivers.TryGetValue(peer, out var current) || !ReferenceEquals(current, pending)) continue;
                var transport = stateReceiverTransport;
                if (transport == null || !ReferenceEquals(transport, SteamP2PManager.Instance)) continue;
                ulong noticeSequence = pending.NoticeSequence + 1UL;
                if (!StateBaselineMessage.TryCreateNotice(pending.Request,
                        noticeSequence, digest, out StateBaselineMessage notice)) continue;
                pending.NoticeSequence = noticeSequence;
                if (pending.NoticeEpisodeFirstSequence == 0UL)
                    pending.NoticeEpisodeFirstSequence = noticeSequence;
                pending.NoticeAttempts++;
                pending.NextNoticeAt = now + BaselineConvergencePolicy.ConvergenceNoticeRetrySeconds;
                // The send result is no evidence: only the receiver's report is. The proof
                // is passive: the same admission, still converged on exactly this summary.
                transport.TrySendStateBaseline(notice, () =>
                    ReferenceEquals(stateReceiverSession, session) &&
                    ReferenceEquals(stateReceiverTransport, transport) &&
                    pendingStateReceivers.TryGetValue(peer, out var live) && ReferenceEquals(live, pending) &&
                    !pending.LoadFailed &&
                    BaselineConvergencePolicy.DigestsMatch(pending.NoticeDigest, digest) &&
                    baselineConvergence.GetConvergence(peer, requestId) == BaselineConvergence.Converged);
            }
        }

        // A DLC lane the host did not offer in this request is not required of it: the summary
        // names it as not required, and the request converged without it. Logged once per announcement.
        private void LogDlcLanesNotRequired(ulong peer, ulong requestId)
        {
            foreach (var lane in new[] { StateBaselineKind.DlcRefugeeSnapshot, StateBaselineKind.DlcTavernSnapshot })
            {
                if (baselineConvergence.TryGetLane(peer, requestId, (byte)lane, out BaselineLaneProgress progress) &&
                    progress.Optional)
                {
                    CoopMod.Logger.LogInfo("[StateReadiness] " + lane + " is not required for " + peer +
                        " (the host offered no snapshot in this request).");
                }
            }
        }

        private static void EndNoticeEpisode(PendingStateReceiver pending)
        {
            pending.NoticeDigest = null;
            pending.NoticeAttempts = 0;
            pending.NoticeEpisodeFirstSequence = 0UL;
            pending.ReportedNoticeSequences.Clear();
            pending.NextNoticeAt = 0f;
            pending.JoinReleased = false;
        }

        // A receiver's report of what it applied, answering one notice attempt. Reached
        // from the receive path with the sender already authenticated as the request's
        // actor. Judged once per attempt, only while that attempt is part of the current
        // announcement.
        private void HandleConvergenceReport(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, CSteamID sender, PendingStateReceiver pending, StateBaselineMessage report)
        {
            if (pending == null || pending.Request == null || pending.LoadFailed || !report.EnsureEnvelopeCoverage() ||
                !SameReadyRequest(pending.Request, report.Request)) return;
            ulong noticeSequence = report.Sequence;
            if (pending.NoticeDigest == null || pending.NoticeEpisodeFirstSequence == 0UL ||
                noticeSequence < pending.NoticeEpisodeFirstSequence ||
                noticeSequence > pending.NoticeSequence ||
                pending.ReportedNoticeSequences.Contains(noticeSequence)) return;
            // Callback-capable readiness proofs first, then a passive reread of the identity
            // and of the bookkeeping this report is judged against.
            if (!CanDispatchStateReceiver(session, state, receivers, pending) ||
                !ReferenceEquals(stateReceiverSession, session) || !ReferenceEquals(nativeStateReadiness, state) ||
                !pendingStateReceivers.TryGetValue(sender.m_SteamID, out var current) ||
                !ReferenceEquals(current, pending) || pending.NoticeDigest == null ||
                pending.NoticeEpisodeFirstSequence == 0UL ||
                noticeSequence < pending.NoticeEpisodeFirstSequence ||
                noticeSequence > pending.NoticeSequence ||
                pending.ReportedNoticeSequences.Contains(noticeSequence)) return;
            pending.ReportedNoticeSequences.Add(noticeSequence);
            ulong requestId = pending.Request.RequestId;
            var diverged = new byte[BaselineConvergencePolicy.MaxLanes];
            BaselineReportVerdict verdict = baselineConvergence.VerifyReport(
                sender.m_SteamID, requestId, report.CopyPayload(), diverged, out int count);
            if (verdict == BaselineReportVerdict.Agreed)
            {
                pending.JoinReleased = true;
                pending.JoinEverReleased = true;
                CoopMod.Logger.LogInfo("[StateReadiness] " + sender.m_SteamID +
                    " confirmed the host's summary of its applied baselines (notice " + noticeSequence + ").");
            }
            else if (verdict == BaselineReportVerdict.Diverged)
            {
                for (int index = 0; index < count && index < diverged.Length; index++)
                {
                    var kind = (StateBaselineKind)diverged[index];
                    if (IsDlcRefreshKind(kind))
                    {
                        RetireDlcLaneForCapture(sender.m_SteamID, requestId, pending, kind, diverged[index]);
                        continue;
                    }
                    var baseline = PendingBaseline(pending, kind);
                    if (baseline == null || !baselineConvergence.RecordDiverged(sender.m_SteamID, requestId, diverged[index]))
                        continue;
                    // Only this lane goes back to be captured and offered; no other moves.
                    baseline.Offer = null;
                    baseline.Applied = false;
                    baseline.NextSendAt = 0f;
                    CoopMod.Logger.LogWarning("[StateReadiness] " + sender.m_SteamID + " reported the " + kind +
                        " baseline differently from the host's record; capturing that lane again.");
                }

                nextStateReceiverMaintenanceAt = 0f;
            }
            else if (verdict == BaselineReportVerdict.Malformed && !pending.MalformedReportLogged)
            {
                pending.MalformedReportLogged = true;
                CoopMod.Logger.LogWarning("[StateReadiness] " + sender.m_SteamID +
                    " sent a convergence report that is not a summary of its request; ignored.");
            }
        }

        // Host: a DLC lane the receiver reported differently from the host's record. Only that
        // lane returns to be captured and offered again; no other lane moves.
        private void RetireDlcLaneForCapture(ulong peer, ulong requestId, PendingStateReceiver pending,
            StateBaselineKind kind, byte lane)
        {
            var record = PendingRefresh(pending, kind);
            if (record == null || !baselineConvergence.RecordDiverged(peer, requestId, lane)) return;
            record.Settled = false;
            record.OfferDigest = null;
            record.NeedsRefresh = true;
            nextStateReceiverMaintenanceAt = 0f;
            CoopMod.Logger.LogWarning("[StateReadiness] " + peer + " reported the " + kind +
                " refresh differently from the host's record; sending it again.");
        }

        // ------------------------------------------------------------------------------
        // Host: the optional refresh lanes.

        /// <summary>
        /// Whether some admission is still waiting on this refresh lane, so that a sync
        /// component is worth the cost of naming the snapshot it just sent. False on a client.
        /// </summary>
        internal bool WantsRefreshOffers(StateBaselineKind lane)
        {
            var session = stateReceiverSession;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                !StateBaselineMessage.IsRefreshLaneKind(lane)) return false;
            foreach (var pending in pendingStateReceivers.Values)
            {
                var record = PendingRefresh(pending, lane);
                if (record != null && pending.Request != null && !pending.LoadFailed && !record.Failed && !record.Settled)
                    return true;
            }

            return false;
        }

        /// <summary>Whether some admission is still waiting on the world-object refresh (see <see cref="WantsRefreshOffers"/>).</summary>
        internal bool WantsWorldObjectOffers => WantsRefreshOffers(StateBaselineKind.WorldObjectSnapshot);

        /// <summary>
        /// The world-object sync broadcast a full snapshot: its sequence and the SHA-256 of its
        /// exact bytes become the lane's offer to every admission still waiting on it.
        /// </summary>
        internal void NoteWorldObjectFullSnapshotSent(uint sequence, byte[] digest) =>
            NoteRefreshOffer(StateBaselineKind.WorldObjectSnapshot, sequence, digest);

        /// <summary>
        /// The DLC sync broadcast one subtype's payload (0 refugee camp, 1 tavern engine).
        /// </summary>
        internal void NoteDlcSnapshotSent(byte subtype, uint sequence, byte[] digest) =>
            NoteRefreshOffer(subtype == 0 ? StateBaselineKind.DlcRefugeeSnapshot :
                subtype == 1 ? StateBaselineKind.DlcTavernSnapshot : (StateBaselineKind)0, sequence, digest);

        private void NoteRefreshOffer(StateBaselineKind lane, uint sequence, byte[] digest)
        {
            // A DLC lane the host offers in a pending request is required of that request.
            var session = stateReceiverSession;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                !StateBaselineMessage.IsRefreshLaneKind(lane) || !BaselineConvergencePolicy.IsValidDigest(digest) ||
                !StateBaselineMessage.IsValidSequence(lane, sequence)) return;
            var transport = stateReceiverTransport;
            if (transport == null || !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !transport.IsStateReceiverSessionBound(session)) return;
            object component = lane == StateBaselineKind.WorldObjectSnapshot ? (object)WGOStateSync.Instance : DLCSync.Instance;
            if (component == null) return;
            float now = Time.realtimeSinceStartup;
            foreach (var entry in new List<KeyValuePair<ulong, PendingStateReceiver>>(pendingStateReceivers))
            {
                var pending = entry.Value;
                var record = PendingRefresh(pending, lane);
                if (record == null || pending.Request == null || pending.LoadFailed || record.Failed || record.Settled) continue;
                ulong requestId = pending.Request.RequestId;
                if (IsDlcRefreshKind(lane) && baselineConvergence.TryRequireOfferedLane(entry.Key, requestId, (byte)lane))
                    CoopMod.Logger.LogInfo("[StateReadiness] " + lane + " is required for " + entry.Key +
                        " (the host offered it in this request).");
                if (record.Receiver != null && !ReferenceEquals(record.Receiver, component))
                {
                    // The offer in flight was made through a component that has been replaced.
                    baselineConvergence.RecordReceiverLifetimeLost(entry.Key, requestId, (byte)lane);
                    record.OfferDigest = null;
                }

                ulong generation = record.OfferGeneration + 1UL;
                if (!baselineConvergence.RecordOffer(entry.Key, requestId, (byte)lane, generation, sequence, digest, now))
                    continue;
                record.Receiver = component;
                record.OfferGeneration = generation;
                record.OfferSequence = sequence;
                record.OfferDigest = (byte[])digest.Clone();
                record.NeedsRefresh = false;
            }
        }

        // One optional lane of one admission, once per judging pass. Judges the outstanding
        // offer on the lane's own window, asks for a fresh refresh when it stalled or was
        // answered stale, and reports a lane that spent its bounds. Unlike a required lane a
        // failure here fails nobody's load and no other lane moves.
        private void TickRefreshLane(StateBaselineKind lane, ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, PendingStateReceiver pending)
        {
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || pending?.Request == null ||
                !pending.Request.EnsureEnvelopeCoverage() || pending.LoadFailed) return;
            var record = PendingRefresh(pending, lane);
            if (record == null || record.Failed || record.Settled) return;
            ulong peer = pending.Request.ActorSteamId;
            ulong requestId = pending.Request.RequestId;
            // A required refresh lane that no offer has reached within its bound fails like any other
            // lane: the host has no offer to judge, so the bound judges the admission's age instead.
            if (baselineConvergence.EvaluateUnoffered(peer, (byte)lane, Time.realtimeSinceStartup,
                    out BaselineFailureReason unoffered) == BaselineStallAction.Fail)
            {
                record.Failed = true;
                record.FailureReason = unoffered;
                record.OfferDigest = null;
                ReportPeerBaselineFailed(peer, lane, unoffered);
                return;
            }

            object receiver = RefreshLaneReceiver(lane, receivers);
            if (record.Receiver != null && !ReferenceEquals(record.Receiver, receiver))
            {
                // The component the offer went out through is gone: it describes nothing now.
                record.Receiver = null;
                record.OfferDigest = null;
                baselineConvergence.RecordReceiverLifetimeLost(peer, requestId, (byte)lane);
            }

            float now = Time.realtimeSinceStartup;
            if (now < record.NextJudgeAt) return;
            record.NextJudgeAt = now + StateReceiverRetrySeconds;
            BaselineStallAction verdict = baselineConvergence.Evaluate(peer, (byte)lane, now, out BaselineFailureReason failure);
            if (verdict == BaselineStallAction.Fail)
            {
                record.Failed = true;
                record.FailureReason = failure;
                record.OfferDigest = null;
                ReportPeerBaselineFailed(peer, lane, failure);
                return;
            }

            if (verdict == BaselineStallAction.Reconcile)
            {
                record.OfferDigest = null;
                record.NeedsRefresh = true;
                CoopMod.Logger.LogInfo("[StateReadiness] " + lane + " refresh unanswered by " + peer +
                    "; requesting a fresh one.");
            }

            if (!record.NeedsRefresh || receiver == null ||
                !CanDispatchStateReceiver(session, state, receivers, pending)) return;
            record.NeedsRefresh = false;
            try
            {
                if (lane == StateBaselineKind.WorldObjectSnapshot)
                {
                    var worldObjects = receiver as WGOStateSync;
                    if (worldObjects != null) worldObjects.SendLocalSnapshot(force: true);
                }
                else
                {
                    var dlc = receiver as DLCSync;
                    if (dlc != null && dlc.IsStateReceiverReady) dlc.SendLocalSnapshot(force: true);
                }
            }
            catch (Exception ex)
            {
                record.NeedsRefresh = true;
                CoopMod.Logger.LogWarning("[StateReadiness] " + lane + " refresh failed: " + ex.Message);
            }
        }

        // A refresh receipt from the request's actor. The receipt must name the snapshot the
        // host recorded as the lane's offer, by sequence and digest, and arrive while that
        // offer is outstanding; anything else is inert. Only an exact one is evidence.
        private void HandleRefreshReceipt(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, CSteamID sender, PendingStateReceiver pending, StateBaselineMessage receipt)
        {
            var lane = receipt.SnapshotKind;
            var record = PendingRefresh(pending, lane);
            if (record == null || pending.Request == null || pending.LoadFailed || record.Failed || record.Settled ||
                record.OfferDigest == null || !receipt.EnsureEnvelopeCoverage() ||
                !SameReadyRequest(pending.Request, receipt.Request) ||
                receipt.Sequence != record.OfferSequence ||
                !BaselineConvergencePolicy.DigestsMatch(record.OfferDigest, receipt.CopyDigest())) return;
            // Callback-capable proofs first; the bookkeeping is reread passively after them.
            if (!CanDispatchStateReceiver(session, state, receivers, pending) ||
                !ReferenceEquals(stateReceiverSession, session) || !ReferenceEquals(nativeStateReadiness, state) ||
                !pendingStateReceivers.TryGetValue(sender.m_SteamID, out var current) ||
                !ReferenceEquals(current, pending) || record.Failed || record.Settled ||
                record.OfferDigest == null || receipt.Sequence != record.OfferSequence ||
                !BaselineConvergencePolicy.DigestsMatch(record.OfferDigest, receipt.CopyDigest())) return;
            ulong peer = sender.m_SteamID;
            ulong requestId = pending.Request.RequestId;
            byte[] offered = record.OfferDigest;
            if (receipt.IsApplied)
            {
                if (!baselineConvergence.RecordApplied(peer, requestId, (byte)lane, record.OfferGeneration, offered)) return;
                record.Settled = true;
                record.OfferDigest = null;
                CoopMod.Logger.LogInfo("[StateReadiness] " + lane + " refresh applied for " + peer +
                    " (sequence " + receipt.Sequence + ").");
            }
            else if (StateBaselineMessage.IsNotApplicableKind(receipt.Kind))
            {
                if (!baselineConvergence.RecordNotApplicable(peer, requestId, (byte)lane, record.OfferGeneration, offered)) return;
                record.Settled = true;
                record.OfferDigest = null;
                CoopMod.Logger.LogInfo("[StateReadiness] " + lane + " refresh does not apply to " + peer + ".");
            }
            else if (receipt.IsStale)
            {
                if (!baselineConvergence.RecordStale(peer, requestId, (byte)lane, record.OfferGeneration, offered)) return;
                record.OfferDigest = null;
                record.NeedsRefresh = true;
            }
        }

        // ------------------------------------------------------------------------------
        // Client: the notice, the report, the hold's confirmation and the refresh receipts.

        // The receiver's own canonical summary: one entry for each required lane whose
        // retained evidence is still current (the exact applied offer, tied to the live
        // receiver, its lifetime and, for the transport-bound lanes, the host's transport
        // lifetime), in ascending lane order. Lanes that lost their evidence are left out.
        private bool TryBuildClientSummary(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, out byte[] bytes, out byte[] sha256, out int laneCount)
        {
            bytes = null;
            sha256 = null;
            laneCount = 0;
            if (session == null || state == null || state.Request == null || receivers == null) return false;
            byte[] listed = BaselineConvergenceSummary.Lanes;
            var statuses = new byte[listed.Length];
            var sequences = new ulong[listed.Length];
            var digests = new byte[listed.Length][];
            for (int index = 0; index < listed.Length; index++)
            {
                var kind = (StateBaselineKind)listed[index];
                if (IsDlcRefreshKind(kind))
                {
                    // A DLC lane is listed with the status this receiver settled it to; an
                    // unsettled one is absent, which the host's record will not match.
                    RefreshSettlement settled = SettlementSlot(state, kind);
                    if (settled == null || settled.Status == BaselineConvergencePolicy.SummaryNotRequired) continue;
                    statuses[index] = settled.Status;
                    if (settled.Status == BaselineConvergencePolicy.SummaryApplied)
                    {
                        sequences[index] = settled.Sequence;
                        digests[index] = (byte[])settled.Digest.Clone();
                    }
                    continue;
                }

                if (!IsClientBaselineLaneApplied(session, state, receivers, kind)) continue;
                var offer = AppliedBaseline(state, kind).Offer;
                statuses[index] = BaselineConvergencePolicy.SummaryApplied;
                sequences[index] = offer.Sequence;
                digests[index] = offer.CopyDigest();
                laneCount++;
            }

            return BaselineConvergenceSummary.TryWrite(state.Request.LobbyId, state.Request.HostSteamId,
                    state.Request.SessionEpoch, state.Request.ActorSteamId, state.Request.RequestId,
                    statuses, sequences, digests, out bytes) &&
                BaselineConvergenceSummary.TryHash(bytes, out sha256);
        }

        private static bool IsDlcRefreshKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.DlcRefugeeSnapshot || kind == StateBaselineKind.DlcTavernSnapshot;

        private static RefreshSettlement SettlementSlot(NativeStateReadiness state, StateBaselineKind lane) =>
            state == null ? null :
            lane == StateBaselineKind.DlcRefugeeSnapshot ? state.DlcRefugeeSettlement :
            lane == StateBaselineKind.DlcTavernSnapshot ? state.DlcTavernSettlement : null;

        // The host announced a summary. Answer with this player's own, once per sequence, and
        // remember the digest when the two are the same set of exact offers. The report is
        // honest about what the player holds: a missing lane is left out, and the host
        // captures that lane again.
        private void HandleConvergenceNotice(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, StateBaselineMessage notice)
        {
            if (!notice.EnsureEnvelopeCoverage() || !CanReceiveInitialBaseline(session, state, receivers, notice)) return;
            ulong noticeSequence = notice.Sequence;
            if (noticeSequence == 0UL || noticeSequence <= state.NoticeSequence) return;
            if (!TryBuildClientSummary(session, state, receivers, out byte[] summary, out byte[] digest, out int lanes) ||
                !StateBaselineMessage.TryCreateReport(state.Request, notice.Sequence, summary, out StateBaselineMessage report))
                return;
            if (!ReferenceEquals(stateReceiverSession, session) || !ReferenceEquals(nativeStateReadiness, state) ||
                !SameReadyRequest(state.Request, notice.Request) || noticeSequence <= state.NoticeSequence) return;
            state.NoticeSequence = noticeSequence;
            bool agrees = lanes == RequiredBaselineLanes.Length &&
                BaselineConvergencePolicy.DigestsMatch(digest, notice.CopyDigest());
            if (agrees)
            {
                state.AgreedDigest = digest;
                CoopMod.Logger.LogInfo("[StateReadiness] The host's summary of the applied baselines matches this" +
                    " player's own (notice " + noticeSequence + ").");
            }
            else
            {
                CoopMod.Logger.LogWarning("[StateReadiness] The host's summary does not match this player's own (" +
                    lanes + "/" + RequiredBaselineLanes.Length + " lanes held, notice " + noticeSequence + "); reporting what is held.");
            }

            var transport = stateReceiverTransport;
            if (transport != null)
            {
                transport.TrySendStateBaseline(report, () =>
                    CanReceiveInitialBaseline(session, state, receivers, report) &&
                    ReferenceEquals(stateReceiverSession, session) && ReferenceEquals(nativeStateReadiness, state) &&
                    ReferenceEquals(stateReceiverTransport, transport));
            }

            nextStateReceiverMaintenanceAt = 0f;
        }

        // Whether the host's announcement still describes this player's record: the digest it
        // agreed to is exactly what the retained offers say now. A lane lost since, or
        // re-applied under another offer, withdraws the confirmation until a new notice.
        private bool HostConfirmsClientSummary(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers)
        {
            return state.AgreedDigest != null &&
                TryBuildClientSummary(session, state, receivers, out _, out byte[] digest, out int lanes) &&
                lanes == RequiredBaselineLanes.Length &&
                BaselineConvergencePolicy.DigestsMatch(digest, state.AgreedDigest);
        }

        /// <summary>
        /// Whether this player is an announced client, so that a sync component is worth the
        /// cost of naming what it applied. False on the host and before the announcement.
        /// </summary>
        internal bool WantsRefreshReceipts
        {
            get
            {
                var session = stateReceiverSession;
                var state = nativeStateReadiness;
                return session != null && session.Role == ActorOperationSessionRole.Client && state != null &&
                    state.Request != null && state.Announced;
            }
        }

        /// <summary>The world-object sync applied, or could not apply, a full snapshot the host sent.</summary>
        internal void NoteWorldObjectSnapshotResult(uint sequence, byte[] digest, bool applied) =>
            NoteRefreshResult(StateBaselineKind.WorldObjectSnapshot, sequence, digest,
                applied ? StateBaselineKind.WorldObjectApplied : StateBaselineKind.WorldObjectStale);

        /// <summary>The DLC sync answered one subtype's payload (0 refugee camp, 1 tavern engine).</summary>
        internal void NoteDlcSnapshotResult(byte subtype, uint sequence, byte[] digest, DlcReceiptOutcome outcome)
        {
            bool refugee = subtype == 0;
            if (!refugee && subtype != 1) return;
            StateBaselineKind lane = refugee ? StateBaselineKind.DlcRefugeeSnapshot : StateBaselineKind.DlcTavernSnapshot;
            StateBaselineKind kind;
            if (outcome == DlcReceiptOutcome.Applied)
                kind = refugee ? StateBaselineKind.DlcRefugeeApplied : StateBaselineKind.DlcTavernApplied;
            else if (outcome == DlcReceiptOutcome.Stale)
                kind = refugee ? StateBaselineKind.DlcRefugeeStale : StateBaselineKind.DlcTavernStale;
            else if (outcome == DlcReceiptOutcome.NotApplicable)
                kind = refugee ? StateBaselineKind.DlcRefugeeNotApplicable : StateBaselineKind.DlcTavernNotApplicable;
            else return;
            NoteRefreshResult(lane, sequence, digest, kind);
        }

        // Keeps the newest result for the lane and lets the next client pass report it. A
        // newer result replaces an older one still unsent: only the latest snapshot matters.
        private void NoteRefreshResult(StateBaselineKind lane, uint sequence, byte[] digest, StateBaselineKind receiptKind)
        {
            var session = stateReceiverSession;
            var state = nativeStateReadiness;
            if (session == null || session.Role != ActorOperationSessionRole.Client || state == null ||
                state.Request == null || !state.Announced) return;
            var slot = RefreshReceiptSlot(state, lane);
            if (slot == null || !StateBaselineMessage.TryCreateRefreshReceipt(state.Request, receiptKind, sequence,
                    digest, out StateBaselineMessage message)) return;
            slot.Message = message;
            slot.Attempts = 0;
            slot.NextAt = 0f;
            RecordDlcSettlement(state, lane, receiptKind, sequence, digest);
            nextStateReceiverMaintenanceAt = 0f;
        }

        // A DLC lane settles for this request when the receiver applied its exact payload or
        // declined it as not applicable. A stale answer settles nothing and keeps the last one.
        private static void RecordDlcSettlement(NativeStateReadiness state, StateBaselineKind lane,
            StateBaselineKind receiptKind, uint sequence, byte[] digest)
        {
            RefreshSettlement settled = SettlementSlot(state, lane);
            if (settled == null) return;
            if (receiptKind == StateBaselineKind.DlcRefugeeApplied || receiptKind == StateBaselineKind.DlcTavernApplied)
            {
                settled.Status = BaselineConvergencePolicy.SummaryApplied;
                settled.Sequence = sequence;
                settled.Digest = (byte[])digest.Clone();
            }
            else if (receiptKind == StateBaselineKind.DlcRefugeeNotApplicable ||
                receiptKind == StateBaselineKind.DlcTavernNotApplicable)
            {
                settled.Status = BaselineConvergencePolicy.SummaryNotApplicable;
                settled.Sequence = 0UL;
                settled.Digest = null;
            }
        }

        // Client maintenance pass: report each pending refresh result, once a second, at most
        // MaxRefreshReceiptAttempts times. The host does not repeat a refresh, so a receipt the
        // transport refused is tried again here; an accepted one is final.
        private void TickRefreshReceipts(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, float now)
        {
            var transport = stateReceiverTransport;
            if (transport == null || session == null || state == null ||
                session.Role != ActorOperationSessionRole.Client) return;
            ReportRefreshResult(session, state, receivers, transport, state.WorldObjectReceipt, now);
            ReportRefreshResult(session, state, receivers, transport, state.DlcRefugeeReceipt, now);
            ReportRefreshResult(session, state, receivers, transport, state.DlcTavernReceipt, now);
        }

        private void ReportRefreshResult(ActorOperationSessionBinding session, NativeStateReadiness state,
            object[] receivers, SteamP2PManager transport, PendingRefreshReceipt slot, float now)
        {
            var message = slot.Message;
            if (message == null || now < slot.NextAt) return;
            if (!SameReadyRequest(state.Request, message.Request))
            {
                slot.Message = null;
                return;
            }

            slot.Attempts++;
            slot.NextAt = now + BaselineConvergencePolicy.RefreshReceiptRetrySeconds;
            bool accepted = transport.TrySendStateBaseline(message, () =>
                ReferenceEquals(stateReceiverSession, session) && ReferenceEquals(nativeStateReadiness, state) &&
                ReferenceEquals(stateReceiverTransport, transport) &&
                SameReadyRequest(state.Request, message.Request) &&
                HasCurrentStateReceiverProof(session, state, receivers));
            if ((accepted || slot.Attempts >= BaselineConvergencePolicy.MaxRefreshReceiptAttempts) &&
                ReferenceEquals(slot.Message, message))
                slot.Message = null;
        }
    }
}
