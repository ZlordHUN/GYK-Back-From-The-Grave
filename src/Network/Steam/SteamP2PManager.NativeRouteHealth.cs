using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Probe state for members reached over the native fallback route, which
        // have no keepalive. Forgotten with a released peer and cleared with the
        // session, beside the liveness episodes it reports through.
        private readonly Multiplayer.NativeRouteHealthMonitor nativeRouteHealth =
            new Multiplayer.NativeRouteHealthMonitor();

        // The thread that built the manager, the main thread: the monitor, Unity
        // time and the Steam calls below are main-thread state.
        private readonly int nativeRouteHealthThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;

        /// <summary>
        /// Probes and judges one member whose route has locked native: it is
        /// tracked, sent its probe when one is due, and judged through the shared
        /// episode table, so a loss runs the same release and disconnect path as
        /// a silent committed channel. Our probes going unanswered while the
        /// member's own probes still arrive is degradation, never loss.
        ///
        /// Probes are application traffic: the send guard lets them through only
        /// to a member whose compatibility is validated, and ingress drops every
        /// frame of any other member. A member is validated before its route can
        /// exist, so a native member that is not validated any more had its
        /// validation revoked (a rejection, a kick). It is sent no probe, which
        /// the guard would refuse, but it is still judged: nothing it sends gets
        /// through, so its silence runs out and it is released, as a committed
        /// channel in the same state is.
        /// </summary>
        private void TickNativeRouteHealth(CSteamID member, float now)
        {
            ulong peer = member.m_SteamID;
            if (!nativeRouteHealth.Begin(peer, now))
                return;

            if (IsNativeProbeMember(member) &&
                nativeRouteHealth.IsProbeDue(peer, now) &&
                TryGetNativeRouteBinding(out Multiplayer.NativeRouteBinding binding) &&
                nativeRouteHealth.TryPrepareProbe(peer, binding, now, CreateNonzeroRandomId(), out byte[] probe))
            {
                SendBinary(member, probe, EP2PSend.k_EP2PSendUnreliable);
            }

            if (nativeRouteHealth.TryEvaluate(peerLiveness, peer, now,
                    out Multiplayer.PeerLiveness state, out float silenceSeconds, out bool unanswered))
            {
                ReportPeerLiveness(member, state, silenceSeconds, unanswered,
                    Multiplayer.NativeFallbackHealthPolicy.DescribeState(state, silenceSeconds, unanswered));
            }
        }

        /// <summary>
        /// One native-route probe or answer from a lobby member, after the receive
        /// funnel admitted it (direction, session and rate). An accepted probe is
        /// answered at once over the native route; everything else is dropped
        /// without a log line, so a flood cannot grow the log. A member whose
        /// compatibility is not validated could not be answered (the send guard
        /// refuses it): its frames are dropped here as at ingress, so a revoked
        /// native member's silence runs out.
        /// </summary>
        private void HandlePeerHealthProbe(CSteamID senderID, byte[] data, int length)
        {
            ReliableTransport transport = Reliable;
            if (transport == null || !IsNativeProbeMember(senderID) ||
                !TryGetNativeRouteBinding(out Multiplayer.NativeRouteBinding binding))
            {
                return;
            }

            bool nonceKnown = transport.GetRemoteSessionKnowledge(senderID.m_SteamID, out ulong senderNonce) ==
                RemoteSessionKnowledge.Bound;
            if (nativeRouteHealth.Accept(senderID.m_SteamID, data, length, binding, nonceKnown, senderNonce,
                    Time.realtimeSinceStartup, out byte[] answer) == Multiplayer.NativeRouteInbound.Probe &&
                answer != null)
            {
                SendBinary(senderID, answer, EP2PSend.k_EP2PSendUnreliable);
            }
        }

        // Copies of each hold frame: one lost datagram must not cost the hold.
        // Any admitted member's first valid probe is recorded in the bounded,
        // unjudged tracker before its route commits, so the first hold copy is
        // accepted and repeats are refused by sequence. If the table is full,
        // the hold is still answered but cannot be retained.
        private const int LoadingHoldCopies = 3;

        /// <summary>
        /// Announces this player's loading hold immediately before a native save
        /// decode, which, with the native load after it, can keep the main thread
        /// from servicing packets, so members that judge this player natively do
        /// not judge it silent through the load. A member honours one hold of at
        /// most <see cref="Multiplayer.NativeRouteHealthMonitor.LoadingHoldSeconds"/>
        /// seconds, the running-join budget. It goes to every validated member
        /// not released, not only to those this player sees as native: the two
        /// ends lock their routes separately. The decode's own preflight, and any
        /// work its caller did before asking for the decode, run before the
        /// announcement and are not covered by it.
        ///
        /// Main thread only, which is where every native decode runs: called from
        /// any other thread it announces nothing. Does nothing without a manager
        /// or a live session, never creates the manager, and never throws into
        /// the decode.
        /// </summary>
        internal static void DeclareLoadingHoldIfCreated()
        {
            try
            {
                SteamP2PManager manager = _instance;
                if (manager == null)
                    return;
                if (System.Threading.Thread.CurrentThread.ManagedThreadId != manager.nativeRouteHealthThreadId)
                {
                    CoopMod.Logger.LogWarning(
                        "[P2P] Did not announce a loading hold: the native decode ran off the main thread");
                    return;
                }

                manager.DeclareLoadingHold();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning("[P2P] Could not announce a loading hold: " + ex.Message);
            }
        }

        private void DeclareLoadingHold()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport transport = Reliable;
            if (lobby == null || !lobby.IsInLobby || transport == null ||
                !TryGetNativeRouteBinding(out Multiplayer.NativeRouteBinding binding))
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            CSteamID localID = SteamUser.GetSteamID();
            int announced = 0;
            int memberCount = lobby.GetLobbyMemberCount();
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i);
                if (member == CSteamID.Nil || member == localID ||
                    peerReleases.IsReleased(member.m_SteamID) || !IsNativeProbeMember(member))
                {
                    continue;
                }

                if (nativeRouteHealth.TryPrepareLoadingHold(
                        member.m_SteamID, binding, now, CreateNonzeroRandomId(), out byte[] hold))
                {
                    for (int copy = 0; copy < LoadingHoldCopies; copy++)
                        SendBinary(member, hold, EP2PSend.k_EP2PSendUnreliable);
                    announced++;
                }
            }

            if (announced > 0)
            {
                CoopMod.Logger.LogInfo(
                    $"[P2P] Announced a loading hold to {announced} member(s)");
            }
        }

        /// <summary>
        /// Whether probes can travel to and from this member: its compatibility is
        /// validated, which is what the send guard requires of application traffic.
        /// </summary>
        private static bool IsNativeProbeMember(CSteamID member)
        {
            return SteamLobbyManager.Instance?.IsPeerCompatibilityValidated(member) == true;
        }

        /// <summary>
        /// This player's side of a probe's session binding: the lobby and epoch of
        /// the live session and this player's transport nonce. False while no
        /// session is live, or while the transport and the session disagree on
        /// the lobby.
        /// </summary>
        private bool TryGetNativeRouteBinding(out Multiplayer.NativeRouteBinding binding)
        {
            binding = default(Multiplayer.NativeRouteBinding);
            ActorOperationSessionBinding session = worldEntrySession;
            ReliableTransport transport = Reliable;
            if (session == null || transport == null ||
                !transport.TryGetLocalSession(out CSteamID lobby, out ulong nonce) ||
                lobby.m_SteamID != session.LobbyId)
            {
                return false;
            }

            binding = new Multiplayer.NativeRouteBinding(session.LobbyId, session.Epoch, nonce);
            return binding.IsBound;
        }
    }
}
