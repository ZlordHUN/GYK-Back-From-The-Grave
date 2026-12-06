using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // One liveness episode per current lobby member. Entries are released when a
        // peer leaves and cleared with the session, so the table stays lobby-sized.
        private readonly Multiplayer.PeerLivenessTracker peerLiveness =
            new Multiplayer.PeerLivenessTracker();

        private float lastPeerLivenessTickAt = float.NaN;

        private void ForgetPeerLiveness(CSteamID peer)
        {
            peerLiveness.Forget(peer.m_SteamID);
            nativeRouteHealth.Forget(peer.m_SteamID);
        }

        /// <summary>
        /// Judges silence per lobby member. A committed reliable channel is judged
        /// by its two-second keepalive and a route locked native by its two-second
        /// health probes, so silence on either is a measurement rather than an
        /// assumption about gameplay traffic; a route still negotiating is not
        /// judged. Steam lobby membership cannot see a hung process, because Steam
        /// keeps the membership until its own, much longer, timeout.
        /// </summary>
        private void TickPeerLiveness()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport transport = Reliable;
            if (lobby == null || !lobby.IsInLobby || transport == null)
                return;

            // Native loading can block a healthy peer's Unity update loop. The
            // bounded world-entry barrier owns that wait (longer than this 30s
            // gameplay deadline); do not preempt it as a silent disconnect.
            if (Multiplayer.GameLoadSync.Instance?.IsWaitingForSync == true)
            {
                peerLiveness.Clear();
                lastPeerLivenessTickAt = Time.realtimeSinceStartup;
                // Native-route probing pauses with it: no probe goes out (one
                // would end the loading hold this player announces before a
                // blocking load) and the window restarts, but sequences survive.
                nativeRouteHealth.RestartObservation(lastPeerLivenessTickAt);
                return;
            }

            CSteamID localID = SteamUser.GetSteamID();
            float now = Time.realtimeSinceStartup;
            // A synchronous world load, suspend or local main-thread stall prevented
            // us from observing anyone. Give the receive loop a fresh observation
            // window instead of blaming remote peers on the first resumed frame.
            if (!float.IsNaN(lastPeerLivenessTickAt) &&
                now - lastPeerLivenessTickAt >= Multiplayer.PeerLivenessPolicy.DegradedAfterSeconds)
            {
                peerLiveness.Clear();
                nativeRouteHealth.RestartObservation(now);
            }
            lastPeerLivenessTickAt = now;
            int memberCount = lobby.GetLobbyMemberCount();
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i);
                if (member == CSteamID.Nil || member == localID)
                    continue;
                if (peerReleases.IsReleased(member.m_SteamID))
                    continue;
                if (!transport.HasCommittedChannel(member.m_SteamID))
                {
                    // A native-route member has no keepalive; its probes and
                    // answers are the evidence instead. A route still negotiating
                    // is not judged: Steam's session-failure callback covers it.
                    if (transport.HasCommittedNativeRoute(member.m_SteamID))
                        TickNativeRouteHealth(member, now);
                    continue;
                }

                peerLiveness.EnsureMonitoring(member.m_SteamID, now);
                if (transport.TryGetAuthenticatedReceiveAt(member.m_SteamID, out float receivedAt))
                    peerLiveness.Observe(member.m_SteamID, receivedAt);
                bool stalled = transport.HasStalledDelivery(member.m_SteamID, now);
                if (!peerLiveness.TryEvaluate(
                        member.m_SteamID,
                        now,
                        stalled,
                        out Multiplayer.PeerLiveness state,
                        out float silenceSeconds))
                {
                    continue;
                }

                ReportPeerLiveness(member, state, silenceSeconds, stalled, null);
            }
        }

        /// <summary>
        /// Reports one liveness transition: a warning and a diagnostic for a new
        /// state, and for loss also the release of that peer's session followed by
        /// the existing disconnect path (a client whose host is gone returns to the
        /// title; a host cleans up only that peer). Each episode reports once, so a
        /// hung peer cannot flood the log or escalate twice.
        /// </summary>
        private void ReportPeerLiveness(
            CSteamID peer,
            Multiplayer.PeerLiveness state,
            float silenceSeconds,
            bool stalledDelivery,
            string detail)
        {
            string name = SteamFriends.GetFriendPersonaName(peer);
            string reason = detail ?? Multiplayer.PeerLivenessPolicy.DescribeState(
                state,
                silenceSeconds,
                stalledDelivery);

            if (state == Multiplayer.PeerLiveness.Live)
            {
                CoopMod.Logger.LogInfo(
                    $"[P2P] Peer {name} is responsive again: {reason}");
                return;
            }

            if (state == Multiplayer.PeerLiveness.Degraded)
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Peer {name} is degraded: {reason}; the session is kept");
                NetworkDiagnostics.RecordError("Liveness", $"{name} degraded: {reason}");
                return;
            }

            CoopMod.Logger.LogWarning(
                $"[P2P] Peer {name} is lost: {reason}; releasing its session");
            NetworkDiagnostics.RecordError("Liveness", $"{name} lost: {reason}");
            // Release everything this peer owned through the same entry point the
            // visible leave uses: its transport state, queues, deferred packets,
            // movement/time floors, outbox stream and feature records, and its P2P
            // session. The release ledger keeps a later visible leave from doing it
            // twice; without this the state would linger until Steam's own, much
            // longer, membership timeout.
            OnPeerLeftLobby(peer);

            OnlineCoopManager.Instance?.OnPeerDisconnected(peer, reason);
            ForgetLostPeerLobbyState(peer);
        }

        /// <summary>
        /// The lobby-scoped records the visible leave drops beside the shared
        /// release, in the visible leave's order: the member's admission and
        /// compatibility records, its place in the host's sleep quorum and wake
        /// barrier, and its ready flag. Steam may keep listing a lost member for a
        /// long time, so a silent loss has to drop them itself. The shared release
        /// cannot: lobby admission also calls it to roll back a member whose
        /// admission it only deferred, and that member's deferred admission must
        /// survive the rollback.
        /// </summary>
        private static void ForgetLostPeerLobbyState(CSteamID peer)
        {
            SteamLobbyManager.Instance?.ForgetDepartedMember(peer);
            Multiplayer.GameTimeSync.Instance?.NotifySleepPeerLeft(peer);
            Multiplayer.LobbyReadySystem.RemovePlayer(peer);
        }

        /// <summary>
        /// Steam reports that a peer's P2P session ended. A terminal error names a
        /// condition the peer cannot recover from without restarting or rejoining, so
        /// it reports loss immediately; a timeout only degrades and arms the silence
        /// clock, because the peer may come back. Codes we do not understand are
        /// ignored: ending a session on a value we cannot interpret would be a guess.
        /// </summary>
        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t callback)
        {
            byte errorCode = callback.m_eP2PSessionError;
            if (!Multiplayer.PeerLivenessPolicy.TryClassifySessionFailure(
                    errorCode,
                    out bool terminal,
                    out string reason))
            {
                return;
            }

            CSteamID peer = callback.m_steamIDRemote;
            if (peer == CSteamID.Nil || peer == SteamUser.GetSteamID())
                return;
            // A failed session with someone who is not in this lobby is not this
            // session's business, and acting on it could end an unrelated attempt.
            if (!IsCurrentLobbyMember(peer) || peerReleases.IsReleased(peer.m_SteamID))
                return;

            float now = Time.realtimeSinceStartup;
            if (!peerLiveness.ReportSessionFailure(peer.m_SteamID, now, terminal, out Multiplayer.PeerLiveness state))
                return;

            ReportPeerLiveness(
                peer,
                state,
                0f,
                false,
                Multiplayer.PeerLivenessPolicy.DescribeSessionFailure(errorCode, reason));
        }
    }
}
