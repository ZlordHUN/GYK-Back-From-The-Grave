using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        public event Action<CSteamID, StateBaselineMessage> OnStateBaselineReceived;

        public bool TrySendStateBaseline(StateBaselineMessage message, Func<bool> isStillReady = null)
        {
            if (message == null || !message.EnsureEnvelopeCoverage()) return false;
            if (message != null && message.Kind == StateBaselineKind.ZoneNavSharedSnapshot)
                return TryQueueZoneNavReceiverBaseline(message, isStillReady);
            if (!TryGetStateReceiverSession(out var session) ||
                !message.Request.MatchesSession(session)) return false;
            // The host authors snapshots and the convergence notice and sends them to the request's
            // actor; the actor authors every receipt and the report and sends them to the host.
            bool hostAuthored = StateBaselineMessage.IsHostAuthoredKind(message.Kind);
            if (hostAuthored != (session.Role == ActorOperationSessionRole.Host) ||
                (!hostAuthored && message.Request.ActorSteamId != session.LocalActorSteamId)) return false;
            var target = new CSteamID(hostAuthored ? message.Request.ActorSteamId : message.Request.HostSteamId);
            if (!IsCurrentBaselinePeer(target, session)) return false;
            byte[] bytes = StateBaselineCodec.Write(message);
            if (bytes == null) return false;

            // Inventory, parity and Craft retain exact per-peer transport evidence.
            // Publish these frames through RNET's guarded queue so a leave and
            // same-ID rejoin during route authorization cannot inherit old bytes.
            if (message.SnapshotKind == StateBaselineKind.InventorySnapshot ||
                message.SnapshotKind == StateBaselineKind.ParitySnapshot ||
                message.SnapshotKind == StateBaselineKind.CraftSnapshot)
            {
                ReliableTransport reliable = Reliable;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                object peerLifetime = null;
                if (message.SnapshotKind == StateBaselineKind.CraftSnapshot)
                {
                    if (reliable == null || !reliable.TryCaptureRemoteNonceLifetime(
                            target, out _, out peerLifetime)) return false;
                }
                else peerLifetime = reliable?.CaptureZoneNavQueueLifetime(target);
                if (reliable == null || lobby == null || peerLifetime == null ||
                    !ReferenceEquals(Reliable, reliable) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !IsStateReceiverSessionBound(session) ||
                    !IsBaselinePeerLifetimeCurrent(reliable, message.SnapshotKind, target, peerLifetime))
                    return false;

                try
                {
                    return reliable.TryQueueGuardedBatch(new[] { target }, bytes, 0, () =>
                    {
                        // The coordinator proof may query native readiness and
                        // the adapter. Run it first; everything after it is a
                        // passive exact-session/peer-lifetime check.
                        if (isStillReady != null && !isStillReady()) return false;
                        return message.EnsureEnvelopeCoverage() &&
                            ReferenceEquals(Instance, this) &&
                            ReferenceEquals(Reliable, reliable) &&
                            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                            lobby.IsInLobby &&
                            lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                            IsStateReceiverSessionBound(session) &&
                            IsBaselinePeerLifetimeCurrent(reliable, message.SnapshotKind, target, peerLifetime);
                    });
                }
                catch (Exception)
                {
                    return false;
                }
            }

            // Final caller proof follows all native authorization queries. Only
            // passive binding checks separate it from the captured-target send.
            try { if (isStillReady != null && !isStillReady()) return false; }
            catch (Exception) { return false; }
            if (!message.EnsureEnvelopeCoverage() || !IsStateReceiverSessionBound(session)) return false;
            bool accepted = SendBinary(target, bytes, EP2PSend.k_EP2PSendReliable);
            return accepted && IsCurrentWorldEntrySession(session) && IsStateReceiverSessionBound(session);
        }

        private static bool IsBaselinePeerLifetimeCurrent(
            ReliableTransport reliable, StateBaselineKind kind, CSteamID peer, object lifetime) =>
            kind == StateBaselineKind.CraftSnapshot
                ? reliable != null && reliable.IsRemoteNonceLifetimeCurrent(peer, lifetime)
                : reliable != null && reliable.IsZoneNavQueueLifetimeCurrent(peer, lifetime);

        private bool TryQueueZoneNavReceiverBaseline(StateBaselineMessage message, Func<bool> isStillReady)
        {
            if (message == null || !message.EnsureEnvelopeCoverage()) return false;
            if (dispatchingZoneNavBaseline || dispatchingZoneNavEvent) return false;
            dispatchingZoneNavBaseline = true;
            try
            {
                var reliable = Reliable;
                var lobby = SteamLobbyManager.Instance;
                var online = OnlineCoopManager.Instance;
                var receiver = ZoneNavSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                byte[] bytes = StateBaselineCodec.Write(message);
                if (bytes == null || reliable == null || !TryGetStateReceiverSession(out var session) ||
                    session.Role != ActorOperationSessionRole.Host || !message.Request.MatchesSession(session) ||
                    !ObserveZoneNavOutboxApplication(session, reliable)) return false;
                var target = new CSteamID(message.Request.ActorSteamId);
                if (HasZoneNavOutboxBarrier(target.m_SteamID) || !IsCurrentBaselinePeer(target, session) ||
                    !IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription)) return false;
                object cycle = zoneNavOutboxCycle, application = zoneNavOutboxApplication;
                bool queued = reliable.TryQueueGuardedBatch(new[] { target }, bytes, 0, () =>
                    IsCurrentBaselinePeer(target, session) &&
                    IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) &&
                    (isStillReady == null || isStillReady()) &&
                    IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) &&
                    lobby.HasCachedPeerCompatibility(target.m_SteamID) &&
                    IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable) &&
                    !HasZoneNavOutboxBarrier(target.m_SteamID) && message.EnsureEnvelopeCoverage());
                return queued && IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription);
            }
            catch (Exception) { return false; }
            finally { dispatchingZoneNavBaseline = false; }
        }

        private void HandleStateBaselineMessage(CSteamID sender, ref MsgReader reader)
        {
            // Reject unauthorized peers before allocating a potentially large
            // snapshot. The decoded direction/target gets a second strict gate.
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || !TryGetStateReceiverSession(out var session) ||
                !IsCurrentBaselinePeer(sender, session) ||
                (session.Role == ActorOperationSessionRole.Client && sender.m_SteamID != session.HostSteamId) ||
                (session.Role == ActorOperationSessionRole.Host && reader.Length != StateBaselineCodec.HeaderBytes &&
                 !StateBaselineCodec.IsReportFrameLength(reader.Length)) ||
                !StateBaselineCodec.TryRead(ref reader, out var message) ||
                !IsCurrentBaselineSender(sender, message, session)) return;
            var handlers = OnStateBaselineReceived;
            if (handlers == null) return;
            foreach (Action<CSteamID, StateBaselineMessage> handler in handlers.GetInvocationList())
            {
                if (!IsCurrentBaselineSender(sender, message, session)) return;
                handler(sender, message);
            }
        }

        private bool IsCurrentBaselineSender(CSteamID sender, StateBaselineMessage message,
            ActorOperationSessionBinding session)
        {
            if (message == null || !message.EnsureEnvelopeCoverage() || !message.Request.MatchesSession(session)) return false;
            if (StateBaselineMessage.IsHostAuthoredKind(message.Kind))
            {
                if (session.Role != ActorOperationSessionRole.Client ||
                    sender.m_SteamID != session.HostSteamId ||
                    message.Request.ActorSteamId != session.LocalActorSteamId) return false;
            }
            else if (session.Role != ActorOperationSessionRole.Host ||
                sender.m_SteamID != message.Request.ActorSteamId) return false;
            // The peer proof above includes callback-capable native and lobby
            // queries. Refuse delivery if one of them revoked envelope use.
            return IsCurrentBaselinePeer(sender, session) && message.EnsureEnvelopeCoverage();
        }

        private bool IsCurrentBaselinePeer(CSteamID peer, ActorOperationSessionBinding session)
        {
            var lobby = SteamLobbyManager.Instance;
            return peer != CSteamID.Nil && peer.m_SteamID != session.LocalActorSteamId &&
                lobby != null && lobby.IsPeerCompatibilityValidated(peer) &&
                IsCurrentLobbyMember(peer) && IsCurrentWorldEntrySession(session) &&
                ReferenceEquals(lobby, SteamLobbyManager.Instance) && IsStateReceiverSessionBound(session);
        }
    }
}
