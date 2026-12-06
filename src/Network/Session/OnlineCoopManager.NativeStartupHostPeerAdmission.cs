using Steamworks;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private bool IsRemotePeerRecordBoundaryCurrent(
            SecondaryRemotePeer record,
            SteamIdCharacterHandle capturedHandle)
        {
            if (record == null || !record.Key.IsValid ||
                record.ActorContext == null || record.LobbyID == CSteamID.Nil ||
                capturedHandle == null ||
                record.Key.SteamId != record.ActorContext.SteamId ||
                record.Key.SessionGeneration != record.ActorContext.SessionGeneration ||
                record.Key.AdmissionGeneration != record.ActorContext.AdmissionGeneration ||
                record.Key.SteamId != capturedHandle.SteamId)
            {
                return false;
            }

            if (!PeerSessionKeyActorExtensions.TryFromActor(
                    record.ActorContext,
                    out PeerSessionKey contextKey) ||
                contextKey != record.Key ||
                !record.ActorContext.TryResume(
                    out SteamIdCharacterHandle resumedHandle,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(capturedHandle, resumedHandle))
            {
                return false;
            }

            CSteamID peer = record.SteamID;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!SteamIdCharacterResolver.IsSessionActive ||
                SteamIdCharacterResolver.SessionGeneration !=
                    record.Key.SessionGeneration ||
                !SteamIdCharacterResolver.TryResolve(
                    peer,
                    out SteamIdCharacterHandle currentHandle,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(capturedHandle, currentHandle) ||
                lobby?.IsInLobby != true ||
                !ReferenceEquals(lobby, record.LobbyInstance) ||
                lobby.CurrentLobbyID != record.LobbyID ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                transport == null || transport.IsPeerReleased(peer) ||
                !ReferenceEquals(transport, record.TransportInstance) ||
                !transport.IsCurrentLobbyMember(peer) ||
                !IsRemotePeerRecordWorldCurrent(record) ||
                (MainGame.game_started &&
                 !transport.CanPeerParticipateInActiveWorld(peer)))
            {
                return false;
            }

            return true;
        }

        private bool IsRemotePeerRecordWorldCurrent(
            SecondaryRemotePeer record)
        {
            MainGame game = MainGame.me;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return record != null &&
                   ReferenceEquals(game, record.MainGameInstance) &&
                   ReferenceEquals(game?.save, record.SaveIdentity) &&
                   ReferenceEquals(game?.save_slot, record.SaveSlotIdentity) &&
                   ReferenceEquals(game?.world_root, record.WorldRootIdentity) &&
                   ReferenceEquals(game?.player, record.LocalWorldPlayerIdentity) &&
                   ReferenceEquals(localPlayer, record.LocalPlayerComponentIdentity) &&
                   transport != null &&
                   ReferenceEquals(transport, record.TransportInstance) &&
                   transport.ActiveWorldGenerationId ==
                       record.WorldGenerationId;
        }

        private bool TryCreateRemotePeerRecord(
            CSteamID peer,
            string boundary,
            out SecondaryRemotePeer record)
        {
            record = null;
            if (peer == CSteamID.Nil || peer == SteamUser.GetSteamID())
                return false;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID == CSteamID.Nil ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                transport == null || transport.IsPeerReleased(peer) ||
                !transport.IsCurrentLobbyMember(peer) ||
                (MainGame.game_started &&
                 !transport.CanPeerParticipateInActiveWorld(peer)) ||
                !SteamIdCharacterResolver.TryResolve(
                    peer,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out CharacterActorContext actorContext,
                    out failure) ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    actorContext,
                    out PeerSessionKey key))
            {
                CoopMod.Logger.LogWarning(
                    $"[CharacterHandle] Refused remote avatar record for " +
                    $"{peer.m_SteamID} at {boundary}");
                return false;
            }

            record = new SecondaryRemotePeer
            {
                Key = key,
                ActorContext = actorContext,
                LobbyID = lobby.CurrentLobbyID,
                LobbyInstance = lobby,
                TransportInstance = transport,
                MainGameInstance = MainGame.me,
                SaveIdentity = MainGame.me?.save,
                SaveSlotIdentity = MainGame.me?.save_slot,
                WorldRootIdentity = MainGame.me?.world_root,
                LocalWorldPlayerIdentity = MainGame.me?.player,
                LocalPlayerComponentIdentity = localPlayer,
                WorldGenerationId = transport.ActiveWorldGenerationId
            };
            return IsRemotePeerRecordBoundaryCurrent(record, handle);
        }
    }
}
