using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    // What the required baseline lanes mean for the joining player's load.
    //
    // Host: a lane that spent its bounds while the peer's join was incomplete
    // fails that one peer's load. Nothing more is offered to it on any lane and
    // the host asks it to leave through the existing LobbyKick frame with a
    // message; the leave then runs the ordinary departure and the player rejoins
    // like anyone else. A peer whose join completed is never touched, and no
    // other peer's lanes, offers or state move.
    //
    // Client: the joining player waits behind GameLoadSync's post-release hold
    // until its own record of applied lanes is complete and the host has
    // confirmed it: the host's final convergence notice names the digest of the
    // summary it holds, and the player releases when that is exactly the digest
    // of the summary its own retained offers give (see ConvergenceAck). That hold
    // is not the pre-intro barrier: baseline offers begin only after the barrier
    // released and the native continuation reached OnGameStartedPlaying, so a
    // barrier that waited for the lanes would wait for traffic that cannot start.
    public partial class OnlineCoopManager
    {
        private const string BaselineLoadFailurePrefix = "Could not start the shared game. ";

        private const string JoinerHoldTimeoutMessage = BaselineLoadFailurePrefix +
            "The host did not finish sending the world data in time. Please rejoin.";

        // The strict-join-checks setting, on by default and read where each decision
        // is taken. It governs only this machine's own side: whether the host fails a
        // joining peer's load for a lane that spent its bounds, and whether a joining
        // player fails its own load when its hold runs out. Off keeps every failure a
        // log line and lets the player play; the joiner's hold itself is unchanged.
        private static bool StrictJoinChecks => ModConfig.StrictJoinChecks?.Value != false;

        private static string DescribeBaselineLane(StateBaselineKind kind)
        {
            switch (kind)
            {
                case StateBaselineKind.InventorySnapshot: return "inventory";
                case StateBaselineKind.ParitySnapshot: return "player progress";
                case StateBaselineKind.CraftSnapshot: return "crafting";
                case StateBaselineKind.TechnologySnapshot: return "technology";
                case StateBaselineKind.WorkerSnapshot: return "worker";
                case StateBaselineKind.WeatherSharedSnapshot: return "weather and time";
                case StateBaselineKind.QuestSharedSnapshot: return "quest";
                case StateBaselineKind.ZoneNavSharedSnapshot: return "map and zone";
                case StateBaselineKind.DungeonSavedSnapshot: return "dungeon";
                default: return "world";
            }
        }

        /// <summary>
        /// The one message a peer whose load failed is shown. It has the prefix
        /// every other failed world entry uses, names the lane in plain words
        /// and tells the player the way out. Always far below the LobbyKick
        /// reason bound.
        /// </summary>
        private static string DescribeBaselineLoadFailure(
            StateBaselineKind kind, BaselineFailureReason reason)
        {
            string detail = reason == BaselineFailureReason.StaleLivelock
                ? " data kept changing while it was being sent."
                : " data was not applied in time.";
            return BaselineLoadFailurePrefix + "The " + DescribeBaselineLane(kind) + detail +
                " Please rejoin.";
        }

        // Called at the failure site, on the exact entry whose lane was judged,
        // before any observer. Passive bookkeeping only: no send, no native or
        // Steam query and no tracker call. While the peer's join is incomplete
        // the failure fails its load; once the join completed the peer is
        // playing, and a lane that fails in a later episode (a replaced
        // receiver, say) stays a report. Failure of an entry that is no longer
        // the admitted one marks nothing.
        private void MarkPeerLoadFailed(
            PendingStateReceiver pending, StateBaselineKind kind, BaselineFailureReason reason)
        {
            if (pending == null || pending.Request == null || pending.LoadFailed) return;
            ulong peer = pending.Request.ActorSteamId;
            if (!pendingStateReceivers.TryGetValue(peer, out var current) ||
                !ReferenceEquals(current, pending)) return;
            if (pending.JoinEverReleased)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] " + kind + " baseline failed for " + peer +
                    " after its join completed; the peer keeps playing.");
                return;
            }
            if (!StrictJoinChecks)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] " + kind + " baseline failed for " + peer +
                    " (" + reason + "); strict join checks are off, so the join is not failed and the" +
                    " other lanes carry on.");
                return;
            }
            pending.LoadFailed = true;
            pending.LoadFailedLane = kind;
            pending.LoadFailedReason = reason;
            pending.NextLoadFailureNoticeAt = 0f;
            CoopMod.Logger.LogWarning("[StateReadiness] The load of " + peer + " failed on the " + kind +
                " baseline (" + reason + "); offers stop and the peer is asked to leave.");
            nextStateReceiverMaintenanceAt = 0f;
        }

        /// <summary>
        /// Host: whether this remote keeper is still joining and so may be neither
        /// targeted nor hurt. The host mirrors the joiner's hold from its own state:
        /// protected from the peer's enrolled ready request until the host receives
        /// its matching final-summary report, failed that peer's load, or the joiner's
        /// own bound would have ended its hold (the last matters when strict join
        /// checks are off and a lane never applies). Lane receipts alone do not release
        /// protection. A peer with no enrolled request is not held
        /// here; its own game protects it from its hold meanwhile. Always false on a
        /// client.
        /// </summary>
        internal bool IsPeerJoinHeld(ulong peer)
        {
            if (!IsHost || peer == 0UL ||
                !pendingStateReceivers.TryGetValue(peer, out var pending) ||
                pending == null || pending.Request == null) return false;
            return BaselineConvergencePolicy.JoinProtectionApplies(
                pending.JoinEverReleased, pending.LoadFailed,
                Time.realtimeSinceStartup - pending.EnrolledAt);
        }

        /// <summary>
        /// Host: whether a joining keeper's starting world is settled: the host
        /// received its matching final summary, its load failed, or its own hold
        /// bound passed. False while the peer has not enrolled a request yet.
        /// The loading screen waits on this (user decision 12-03).
        /// </summary>
        internal bool IsPeerJoinSettled(ulong peer)
        {
            if (!IsHost || peer == 0UL ||
                !pendingStateReceivers.TryGetValue(peer, out var pending) ||
                pending == null || pending.Request == null) return false;
            return !BaselineConvergencePolicy.JoinProtectionApplies(
                pending.JoinEverReleased, pending.LoadFailed,
                Time.realtimeSinceStartup - pending.EnrolledAt);
        }

        /// <summary>
        /// Client: whether this keeper's own starting-world hold for the current
        /// world has finished (released, or failed and handled by its own path).
        /// </summary>
        internal bool IsLocalJoinSettled()
        {
            if (IsHost) return true;
            var state = nativeStateReadiness;
            return state != null && HasSameNativeState(state) &&
                (state.HoldReleased || state.HoldFailed);
        }

        // Host maintenance pass. First notes which admissions completed their
        // join (every required lane applied under the enrolled request). Then,
        // for each admission whose load failed, asks that peer to leave through
        // the LobbyKick frame: only while it is still this admission and a
        // current lobby member, once per second, at most
        // MaxLoadFailureNoticeAttempts times. A peer that left is never sent
        // anything; the ordinary leave path prunes its entry.
        private void TickFailedPeerLoads(ActorOperationSessionBinding session, float now)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Host) return;
            foreach (var entry in new List<KeyValuePair<ulong, PendingStateReceiver>>(pendingStateReceivers))
            {
                var pending = entry.Value;
                if (pending == null || pending.Request == null) continue;
                if (!pending.JoinConverged && !pending.LoadFailed &&
                    baselineConvergence.GetConvergence(entry.Key, pending.Request.RequestId) ==
                        BaselineConvergence.Converged)
                    pending.JoinConverged = true;
                if (!pending.LoadFailed || pending.LoadFailureNoticeSent ||
                    pending.LoadFailureNoticeAttempts >= BaselineConvergencePolicy.MaxLoadFailureNoticeAttempts ||
                    now < pending.NextLoadFailureNoticeAt) continue;
                var target = new CSteamID(entry.Key);
                if (!IsStateReceiverPeerCurrent(session, target, pending.Character) ||
                    !ReferenceEquals(stateReceiverSession, session) ||
                    !pendingStateReceivers.TryGetValue(entry.Key, out var current) ||
                    !ReferenceEquals(current, pending)) continue;
                var transport = stateReceiverTransport;
                if (transport == null || !ReferenceEquals(transport, SteamP2PManager.Instance)) continue;
                pending.LoadFailureNoticeAttempts++;
                pending.NextLoadFailureNoticeAt = now + StateReceiverRetrySeconds;
                bool sent = transport.SendLobbyKick(target,
                    DescribeBaselineLoadFailure(pending.LoadFailedLane, pending.LoadFailedReason));
                if (sent)
                {
                    pending.LoadFailureNoticeSent = true;
                    CoopMod.Logger.LogInfo("[StateReadiness] Asked " + entry.Key +
                        " to leave after its " + pending.LoadFailedLane + " baseline failed.");
                    try { RemoveKickedJoiner(target); }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning("[StateReadiness] Could not clean up failed joiner " +
                            entry.Key + ": " + ex.Message);
                    }
                }
                else if (pending.LoadFailureNoticeAttempts >= BaselineConvergencePolicy.MaxLoadFailureNoticeAttempts)
                {
                    CoopMod.Logger.LogWarning("[StateReadiness] Could not ask " + entry.Key +
                        " to leave; it receives nothing more and fails its own load by its bound.");
                }
            }
        }

        private static string DescribeJoinerHoldStatus(int applied, int required) =>
            "Receiving World Data (" + applied + "/" + required + ")";

        // Implemented by the production party-convergence partial. A reduced
        // coordinator harness without that partial keeps the default fields false
        // and therefore the previous hold behaviour.
        partial void RefreshPartyCheckpointHoldState(NativeStateReadiness state);

        // The client's own record that a lane is applied: the retained exact
        // evidence is still tied to the live receiver, its lifetime and, for the
        // transport-bound lanes, the host's current transport lifetime. A
        // replaced receiver or transport takes the lane back out of the count.
        private bool IsClientBaselineLaneApplied(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, StateBaselineKind kind)
        {
            var applied = AppliedBaseline(state, kind);
            object receiver = BaselineReceiver(receivers, kind);
            return applied != null && applied.Offer != null && receiver != null &&
                ReferenceEquals(applied.Receiver, receiver) &&
                IsBaselineReceiverLifetimeCurrent(kind, receiver, applied.ReceiverLifetime) &&
                IsBaselineTransportPeerLifetimeCurrent(kind, session.HostSteamId, applied.TransportPeerLifetime);
        }

        private string DescribeMissingBaselineLanes(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers)
        {
            if (receivers == null) return "all (no receivers)";
            var missing = new List<string>();
            for (int i = 0; i < RequiredBaselineLanes.Length; i++)
            {
                var kind = (StateBaselineKind)RequiredBaselineLanes[i];
                if (!IsClientBaselineLaneApplied(session, state, receivers, kind))
                    missing.Add(kind.ToString());
            }
            return missing.Count == 0 ? "none (waiting for the host's confirmation)" : string.Join(", ", missing.ToArray());
        }

        private int CountAppliedBaselineLanes(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers)
        {
            if (receivers == null) return 0;
            int applied = 0;
            for (int i = 0; i < RequiredBaselineLanes.Length; i++)
                if (IsClientBaselineLaneApplied(session, state, receivers,
                        (StateBaselineKind)RequiredBaselineLanes[i])) applied++;
            return applied;
        }

        // Client maintenance pass for the joining player's hold. The hold is
        // GameLoadSync's post-release one: it holds the local keeper's control
        // (which also stops local game time) behind a loading overlay, and
        // never sets IsWaitingForSync, so receiver readiness, the offers, the
        // receipts and the host's notice that end the hold keep working under
        // it. It begins once the native state is captured, is released when every
        // required lane is applied and the host has confirmed the set, and is
        // bounded: a spent bound fails this player's own load cleanly (or, with
        // strict join checks off, releases it). Released or failed, it never
        // re-arms. Returns false when the load failed and the session is being
        // torn down.
        private bool TickJoinerBaselineHold(
            ActorOperationSessionBinding session, NativeStateReadiness state, float now)
        {
            if (session == null || state == null || session.Role != ActorOperationSessionRole.Client ||
                state.HoldReleased || state.HoldFailed) return true;
            int required = RequiredBaselineLanes.Length;
            var receivers = CaptureReadyStateReceivers();
            int applied = CountAppliedBaselineLanes(session, state, receivers);
            if (!ReferenceEquals(nativeStateReadiness, state) || !ReferenceEquals(stateReceiverSession, session))
                return true;
            // The accepted invocation-roster checkpoint is separate from the nine
            // baseline lanes. Its authenticated offer requires an exact local receipt
            // before releasing the joining hold.
            RefreshPartyCheckpointHoldState(state);
            bool partyReady = !state.PartyLoadRequired || state.PartyLoadComplete;
            // Complete data releases the player only with the host's confirmation: the host
            // announced a summary and it is exactly the one this player's own record gives.
            bool confirmed = applied >= required && partyReady &&
                HostConfirmsClientSummary(session, state, receivers);
            if (!ReferenceEquals(nativeStateReadiness, state) || !ReferenceEquals(stateReceiverSession, session))
                return true;
            var loadSync = GameLoadSync.Instance;
            if (!state.HoldBegun)
            {
                if (BaselineConvergencePolicy.JudgeJoinerHold(0f, applied, required, confirmed) ==
                    JoinerHoldVerdict.Release)
                {
                    // Everything arrived before the hold could begin: nothing to hold.
                    state.HoldReleased = true;
                    return true;
                }
                if (loadSync == null || !loadSync.BeginStateBaselineHold(
                        DescribeJoinerHoldStatus(applied, required))) return true;
                state.HoldBegun = true;
                state.HoldHeldSeconds = 0f;
                state.HoldLastObservedAt = now;
                state.HoldAppliedShown = applied;
                CoopMod.Logger.LogInfo("[StateReadiness] Holding play for the starting world data (" +
                    applied + "/" + required + " applied).");
                return true;
            }
            if (loadSync == null || !loadSync.IsHoldingForStateBaselines)
            {
                // The presenter ended the hold itself (a reset, or a new load
                // attempt taking time and control back). Nothing is held any
                // more, so there is nothing left to release or to fail.
                state.HoldReleased = true;
                CoopMod.Logger.LogInfo("[StateReadiness] The baseline hold was ended by its owner; not holding.");
                return true;
            }
            state.HoldHeldSeconds = BaselineConvergencePolicy.AccumulateHeldSeconds(
                state.HoldHeldSeconds, now - state.HoldLastObservedAt);
            state.HoldLastObservedAt = now;
            JoinerHoldVerdict verdict = BaselineConvergencePolicy.JudgeJoinerHold(
                state.HoldHeldSeconds, applied, required, confirmed);
            if (verdict == JoinerHoldVerdict.Release)
            {
                state.HoldReleased = true;
                loadSync?.EndStateBaselineHold();
                CoopMod.Logger.LogInfo("[StateReadiness] The starting world data is applied; releasing play.");
                return true;
            }
            if (verdict == JoinerHoldVerdict.TimedOut && !StrictJoinChecks)
            {
                // Strict join checks are off: the bound still ends a stuck hold, but the
                // player plays on whatever the host got to apply instead of leaving.
                state.HoldReleased = true;
                loadSync?.EndStateBaselineHold();
                CoopMod.Logger.LogWarning("[StateReadiness] The starting world data stayed incomplete (" +
                    applied + "/" + required + " applied) for " + state.HoldHeldSeconds +
                    "s; strict join checks are off, so play is released without failing the join.");
                return true;
            }
            if (verdict == JoinerHoldVerdict.TimedOut)
            {
                state.HoldFailed = true;
                // The overlay goes first: the message dialog must not open behind it.
                loadSync?.EndStateBaselineHold();
                CoopMod.Logger.LogWarning("[StateReadiness] The starting world data stayed incomplete (" +
                    applied + "/" + required + " applied) for " + state.HoldHeldSeconds + "s; failing the load." +
                    " Missing: " + DescribeMissingBaselineLanes(session, state, receivers));
                FailJoinerLoad(JoinerHoldTimeoutMessage);
                return false;
            }
            if (applied != state.HoldAppliedShown)
            {
                state.HoldAppliedShown = applied;
                loadSync?.SetStateBaselineHoldStatus(DescribeJoinerHoldStatus(applied, required));
            }
            return true;
        }

        // Teardown of a hold that is still showing. Safe to repeat, and safe
        // when no hold ever began.
        private void EndJoinerBaselineHold(NativeStateReadiness held)
        {
            if (held == null || !held.HoldBegun) return;
            try { GameLoadSync.Instance?.EndStateBaselineHold(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] Could not end the baseline hold: " + ex.Message);
            }
        }
    }
}
