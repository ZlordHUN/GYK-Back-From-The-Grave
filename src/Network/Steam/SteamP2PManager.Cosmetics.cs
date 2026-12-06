using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    internal sealed class CosmeticsPeerAdmission
    {
        internal readonly SteamP2PManager Manager;
        internal readonly SteamLobbyManager Lobby;
        internal readonly ActorOperationSessionBinding Session;
        internal readonly CSteamID Peer;
        internal CosmeticsPeerAdmission(SteamP2PManager manager, SteamLobbyManager lobby,
            ActorOperationSessionBinding session, CSteamID peer)
        { Manager = manager; Lobby = lobby; Session = session; Peer = peer; }
    }

    public partial class SteamP2PManager
    {
        internal bool TryCaptureCosmeticsPeer(CSteamID peer, out CosmeticsPeerAdmission admission)
        {
            admission = null;
            var lobby = SteamLobbyManager.Instance;
            if (!CharacterCosmeticsState.EnsureCoverage() || !SteamManager.Initialized || lobby == null ||
                !TryGetStateReceiverSession(out var session) || peer == CSteamID.Nil ||
                peer.m_SteamID == session.LocalActorSteamId || !IsCurrentLobbyMember(peer) ||
                !lobby.IsPeerCompatibilityValidated(peer)) return false;
            var captured = new CosmeticsPeerAdmission(this, lobby, session, peer);
            if (!IsCosmeticsPeerAdmissionCurrent(captured)) return false;
            admission = captured;
            return true;
        }

        internal bool IsCosmeticsPeerAdmissionCurrent(CosmeticsPeerAdmission admission) =>
            CharacterCosmeticsState.EnsureCoverage() && admission != null && SteamManager.Initialized &&
            ReferenceEquals(admission.Manager, this) && ReferenceEquals(Instance, this) &&
            ReferenceEquals(SteamLobbyManager.Instance, admission.Lobby) && admission.Lobby.IsInLobby &&
            admission.Lobby.CurrentLobbyID.m_SteamID == admission.Session.LobbyId &&
            IsStateReceiverSessionBound(admission.Session) &&
            admission.Peer != CSteamID.Nil && admission.Peer.m_SteamID != admission.Session.LocalActorSteamId &&
            ActorOperationSession.TryGetCurrent(admission.Session.LobbyId, admission.Session.LocalActorSteamId,
                admission.Session.HostSteamId, out var current, out _) && ReferenceEquals(current, admission.Session) &&
            !IsPeerReleased(admission.Peer) && admission.Lobby.HasCachedPeerCompatibility(admission.Peer.m_SteamID) &&
            (admission.Session.Role != ActorOperationSessionRole.Host || admission.Lobby.HasCompletedHostPeerAdmission(admission.Peer));

        public void BroadcastCosmetics(byte[] cosmeticsData, Func<bool> isStillCurrent = null)
        {
            byte[] frame = CharacterCosmeticsWireCodec.Write(cosmeticsData);
            var lobby = SteamLobbyManager.Instance;
            if (frame == null || lobby == null || !TryGetStateReceiverSession(out var session)) return;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > 4) return;
            var admissions = new List<CosmeticsPeerAdmission>();
            for (int i = 0; i < count; i++)
            {
                var peer = SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i);
                if (peer.m_SteamID == session.LocalActorSteamId) continue;
                if (!TryCaptureCosmeticsPeer(peer, out var admission) || !ReferenceEquals(admission.Session, session) ||
                    !ReferenceEquals(admission.Lobby, lobby)) return;
                foreach (var prior in admissions) if (prior.Peer == peer) return;
                admissions.Add(admission);
            }
            QueueCosmetics(frame, admissions, isStillCurrent);
        }

        public void SendCosmetics(CSteamID recipientID, byte[] cosmeticsData, Func<bool> isStillCurrent = null)
        {
            byte[] frame = CharacterCosmeticsWireCodec.Write(cosmeticsData);
            if (frame == null || !TryCaptureCosmeticsPeer(recipientID, out var admission)) return;
            QueueCosmetics(frame, new[] { admission }, isStillCurrent);
        }

        private void QueueCosmetics(byte[] frame, IList<CosmeticsPeerAdmission> admissions, Func<bool> isStillCurrent)
        {
            var reliable = Reliable;
            if (reliable == null || admissions.Count == 0) return;
            var peers = new List<CSteamID>();
            foreach (var admission in admissions) peers.Add(admission.Peer);
            reliable.TryQueueGuardedBatch(peers, frame, 0, () =>
            {
                if (isStillCurrent != null && !isStillCurrent()) return false;
                if (!ReferenceEquals(Reliable, reliable)) return false;
                foreach (var admission in admissions) if (!IsCosmeticsPeerAdmissionCurrent(admission)) return false;
                return CharacterCosmeticsState.EnsureCoverage();
            });
        }

        private void HandleCosmeticsMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!CharacterCosmeticsWireCodec.TryRead(ref reader, out var state) ||
                !TryCaptureCosmeticsPeer(senderID, out var admission)) return;
            var handlers = OnCosmeticsReceived;
            if (handlers == null) return;
            foreach (Action<CSteamID, byte[]> handler in handlers.GetInvocationList())
            {
                if (!IsCosmeticsPeerAdmissionCurrent(admission)) return;
                byte[] bytes = state.ToBytes();
                if (bytes == null) return;
                handler(senderID, bytes);
            }
        }
    }
}
