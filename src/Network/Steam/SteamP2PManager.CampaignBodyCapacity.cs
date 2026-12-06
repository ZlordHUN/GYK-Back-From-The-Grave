using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        internal bool TryCaptureCampaignBodyIntentParticipant(
            CSteamID peer,
            out WorldPresentationMembership.PeerParticipationToken token)
        {
            token = null;
            ActorOperationSessionBinding session = worldEntrySession;
            WorldPresentationMembership.PeerParticipationToken candidate;
            if (peer == CSteamID.Nil || session?.Role != ActorOperationSessionRole.Host ||
                !worldPresentationMembership.TryCapturePeerParticipation(
                    session, peer, MainGame.game_started, out candidate) ||
                !IsWorldPresentationPeerCurrent(peer) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !candidate.IsCurrentPassive())
                return false;
            token = candidate;
            return true;
        }

        internal bool IsCampaignBodyIntentParticipantCurrent(
            WorldPresentationMembership.PeerParticipationToken token)
        {
            if (token == null || token.Session?.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(worldEntrySession, token.Session) ||
                !token.IsCurrentPassive())
                return false;
            CSteamID peer = new CSteamID(token.PeerSteamId);
            if (!IsWorldPresentationPeerCurrent(peer)) return false;
            return ReferenceEquals(worldEntrySession, token.Session) &&
                token.IsCurrentPassive();
        }

        internal bool TrySendCampaignBodyCapacityIntent(
            CampaignBodyCapacityIntentMessage message,
            ActorOperationSessionBinding expectedSession,
            Func<bool> isStillCurrent)
        {
            if (message == null || message.Kind != CampaignBodyCapacityIntentKind.Request ||
                expectedSession == null || isStillCurrent == null ||
                !message.MatchesSession(expectedSession) ||
                !TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                !ReferenceEquals(session, expectedSession) ||
                session.Role != ActorOperationSessionRole.Client)
                return false;

            var lobby = SteamLobbyManager.Instance;
            CSteamID host = new CSteamID(session.HostSteamId);
            if (lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentLobbyMember(host) ||
                !lobby.IsPeerCompatibilityValidated(host) ||
                !isStillCurrent())
                return false;

            byte[] body = message.Encode();
            if (body == null || body.Length != CampaignBodyCapacityIntentMessage.BodyBytes ||
                !message.MatchesSession(session) ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) ||
                !ReferenceEquals(Instance, this) ||
                !IsStateReceiverSessionBound(session) || !isStillCurrent())
                return false;

            using (var writer = new MsgWriter(Op.CampaignBodyCapacityIntent,
                       body.Length + 1))
            {
                writer.WriteRaw(body);
                return SendBinary(host, writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        internal bool TrySendCampaignBodyCapacityResult(
            CampaignBodyCapacityIntentMessage message,
            ActorOperationSessionBinding expectedSession,
            CSteamID target,
            Func<bool> isStillCurrent)
        {
            if (message == null || message.Kind != CampaignBodyCapacityIntentKind.Result ||
                expectedSession == null || target == CSteamID.Nil ||
                target.m_SteamID != message.ActorSteamId || isStillCurrent == null ||
                !TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                !ReferenceEquals(session, expectedSession) ||
                session.Role != ActorOperationSessionRole.Host ||
                message.LobbyId != session.LobbyId ||
                message.HostSteamId != session.HostSteamId ||
                message.SessionEpoch != session.Epoch)
                return false;

            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentLobbyMember(target) ||
                !lobby.IsPeerCompatibilityValidated(target) ||
                !isStillCurrent())
                return false;

            byte[] body = message.Encode();
            if (body == null || body.Length != CampaignBodyCapacityIntentMessage.BodyBytes ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) ||
                !ReferenceEquals(Instance, this) ||
                !IsStateReceiverSessionBound(session) || !isStillCurrent())
                return false;

            using (var writer = new MsgWriter(Op.CampaignBodyCapacityIntent,
                       body.Length + 1))
            {
                writer.WriteRaw(body);
                return SendBinary(target, writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleCampaignBodyCapacityIntent(
            CSteamID sender,
            ref MsgReader reader)
        {
            if (reader.Op != Op.CampaignBodyCapacityIntent ||
                reader.Remaining != CampaignBodyCapacityIntentMessage.BodyBytes)
                return;

            CampaignBodyCapacityIntentMessage message;
            try
            {
                message = CampaignBodyCapacityIntentMessage.TryDecode(
                    reader.ReadRawBytes(CampaignBodyCapacityIntentMessage.BodyBytes),
                    out CampaignBodyCapacityIntentMessage decoded) ? decoded : null;
            }
            catch (Exception)
            {
                return;
            }
            if (message == null) return;

            GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches
                .AuthenticatedSenderAdmission senderAdmission = null;
            if (message.Kind == CampaignBodyCapacityIntentKind.Request &&
                !GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches
                    .AuthenticatedSenderAdmission.TryCapture(
                        this, sender, message, out senderAdmission))
                return;
            if (!TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session)) return;

            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentLobbyMember(sender) ||
                !lobby.IsPeerCompatibilityValidated(sender))
                return;

            bool directionValid = session.Role == ActorOperationSessionRole.Host
                ? message.Kind == CampaignBodyCapacityIntentKind.Request &&
                    sender.m_SteamID == message.ActorSteamId &&
                    message.ActorSteamId != session.HostSteamId &&
                    message.LobbyId == session.LobbyId &&
                    message.HostSteamId == session.HostSteamId &&
                    message.SessionEpoch == session.Epoch
                : message.Kind == CampaignBodyCapacityIntentKind.Result &&
                    sender.m_SteamID == session.HostSteamId &&
                    message.ActorSteamId == session.LocalActorSteamId &&
                    message.LobbyId == session.LobbyId &&
                    message.HostSteamId == session.HostSteamId &&
                    message.SessionEpoch == session.Epoch;
            if (!directionValid || !message.IsValid ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) ||
                !ReferenceEquals(Instance, this) ||
                !IsStateReceiverSessionBound(session))
                return;

            if (session.Role == ActorOperationSessionRole.Host)
            {
                if (senderAdmission == null ||
                    !senderAdmission.Matches(this, sender, session, message) ||
                    !senderAdmission.IsStillCurrentPassive())
                    return;
                GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches
                    .HandleHostIntent(this, sender, session, senderAdmission, message);
            }
            else
                GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches
                    .HandleHostResult(session, message);
        }
    }
}
