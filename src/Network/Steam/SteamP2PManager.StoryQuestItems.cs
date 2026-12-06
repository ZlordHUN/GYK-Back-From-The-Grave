using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>Re-resolves a remote actor at the moment a queued story observation is processed.</summary>
        internal bool IsCurrentStoryQuestItemActor(ActorOperationSessionBinding expectedSession, ulong actorSteamId)
        {
            if (expectedSession == null || actorSteamId == 0UL || actorSteamId == expectedSession.HostSteamId ||
                !TryGetStateReceiverSession(out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, expectedSession) || current.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(WorldEntryAdmissionSession, current) || !IsStateReceiverSessionBound(current))
                return false;
            var lobby = SteamLobbyManager.Instance;
            var actor = new CSteamID(actorSteamId);
            return lobby != null && lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == current.LobbyId &&
                IsCurrentLobbyMember(actor) && lobby.IsPeerCompatibilityValidated(actor) &&
                ReferenceEquals(lobby, SteamLobbyManager.Instance) && ReferenceEquals(Instance, this) &&
                IsWorldPresentationPeerCurrent(actor);
        }

        /// <summary>
        /// Sends one story-item frame: a member's report to the exact lobby owner, or the host's record to one
        /// member. The frame is checked against the lane's row for its kind, against the session it is bound
        /// to and against the recipient before any byte leaves; a frame for another session is never sent.
        /// </summary>
        internal bool TrySendStoryQuestItemMessage(CSteamID target, StoryQuestItemMessage message,
            ActorOperationSessionBinding expectedSession)
        {
            if (message == null || expectedSession == null || target == CSteamID.Nil ||
                !TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                !ReferenceEquals(session, expectedSession) ||
                !message.MatchesSession(session.LobbyId, session.HostSteamId, session.Epoch))
                return false;

            bool toHost = message.Kind == StoryQuestItemMessageKind.Report;
            if (toHost
                ? session.Role != ActorOperationSessionRole.Client || target.m_SteamID != session.HostSteamId ||
                  message.ActorSteamId != session.LocalActorSteamId
                : session.Role != ActorOperationSessionRole.Host || target.m_SteamID == session.HostSteamId)
                return false;

            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentLobbyMember(target) || !lobby.IsPeerCompatibilityValidated(target))
                return false;

            byte[] body = message.Encode();
            if (body == null || body.Length > StoryQuestItemMessage.MaximumBodyBytes ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) || !ReferenceEquals(Instance, this) ||
                !IsStateReceiverSessionBound(session))
                return false;

            using (var writer = new MsgWriter(Op.StoryItemRecord, body.Length + 1))
            {
                writer.WriteRaw(body);
                return SendBinary(target, writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        // The receive order is: the opcode's own rows (direction, ownership, session, rate and scope)
        // already ran in the funnel; the kind byte is read and its lane row is applied before the payload
        // is decoded; then the transport resolves what the lobby says about the sender, and the lane's pure
        // rule (StoryQuestItemLanePolicy.Admit) alone decides whether that sender may send this frame here:
        // the role, the session the frame names and the sender's standing. Nothing below acts on a frame
        // the rule did not accept.
        private void HandleStoryQuestItem(CSteamID sender, ref MsgReader reader)
        {
            if (reader.Op != Op.StoryItemRecord || reader.Remaining < 2 ||
                reader.Remaining > StoryQuestItemMessage.MaximumBodyBytes)
                return;
            byte[] body = reader.ReadRawBytes(reader.Remaining);
            if (body == null || body.Length < 2) return;

            if (!TryGetStateReceiverSession(out ActorOperationSessionBinding session)) return;
            bool localIsHost = session.Role == ActorOperationSessionRole.Host;
            bool senderIsHost = sender.m_SteamID == session.HostSteamId;
            var kind = (StoryQuestItemMessageKind)body[1];
            if (!StoryQuestItemLanePolicy.IsAllowed(kind, localIsHost, senderIsHost) ||
                !StoryQuestItemMessage.TryDecode(body, out StoryQuestItemMessage message) || message.Kind != kind)
                return;

            var lobby = SteamLobbyManager.Instance;
            bool senderIsCurrentMember = lobby != null && lobby.IsInLobby &&
                lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                IsCurrentLobbyMember(sender) && lobby.IsPeerCompatibilityValidated(sender) &&
                ReferenceEquals(lobby, SteamLobbyManager.Instance) && ReferenceEquals(Instance, this) &&
                IsStateReceiverSessionBound(session);
            bool senderIsInTheWorld = senderIsCurrentMember && kind == StoryQuestItemMessageKind.Report &&
                IsWorldPresentationPeerCurrent(sender);
            switch (StoryQuestItemLanePolicy.Admit(message, localIsHost, sender.m_SteamID, session.LobbyId,
                session.HostSteamId, session.Epoch, senderIsCurrentMember, senderIsInTheWorld))
            {
                case StoryQuestItemReceive.Accepted:
                    if (kind == StoryQuestItemMessageKind.Report)
                        StoryQuestItemRuntime.OnReportReceived(sender.m_SteamID, true, message);
                    else
                        StoryQuestItemRuntime.OnSetReceived(this, session, message);
                    break;
                case StoryQuestItemReceive.NotItsOwnReport:
                case StoryQuestItemReceive.SenderNotInWorld:
                    // A current member's report that cannot stand behind its sender: the host's judge still
                    // sees it, logs the refusal and records nothing, and the sender's cursor does not move.
                    StoryQuestItemRuntime.OnReportReceived(sender.m_SteamID, false, message);
                    break;
            }
        }
    }
}
