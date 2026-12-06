using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The product's side of the typed host save: the save entry itself only knows the
    /// route interface, so a build or a test without this file has no route and keeps the
    /// interim redirect as the only path. It also supplies an admitted member's own save
    /// action, which asks the host for a multiplayer save.
    /// </summary>
    public static partial class CampaignSaveManifestPatches
    {
        static partial void ResolveProductTypedHostSaveRoute(ref IManagedSlotTypedSave route)
        {
            route = HostTypedSaveRoute.Shared;
        }

        private sealed class MemberSaveRequestOwner
        {
            internal MainGame Game;
            internal GameSave Save;
            internal SaveSlotData PickedSlot;
            internal string PickedSlotName;
            internal SaveSlotData SessionSlot;
            internal string SessionSlotName;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal GUIElements Gui;
            internal ulong ActorSteamId;
            internal ulong WorldGenerationId;
        }

        static partial void CaptureMemberSaveRequestOwner(SaveSlotData slot, GameSave save,
            ref object owner)
        {
            if (TryCaptureMemberSaveRequestOwner(slot, save,
                    out MemberSaveRequestOwner captured))
                owner = captured;
        }

        // The member's save action: only the running game's own save and only as a member of an accepted
        // session (the member runtime says so); this peer's own setting is not read, the host's decides. The saving indicator
        // is shown from the request and cleared when the host answers; the caller is answered once.
        static partial void TryAskHostToSaveForMember(SaveSlotData slot, GameSave save,
            PlatformSpecific.OnSaveCompleteDelegate onComplete, object owner,
            ref bool taken)
        {
            if (onComplete == null || !(owner is MemberSaveRequestOwner captured))
                return;

            // The passive owner snapshot was captured before the host save
            // probe. Claim it now, before any Steam, UI, or runtime callback can
            // replace that owner and fall through to the native continuation.
            taken = true;
            ManualSaveIndicatorSync.LocalSaveLease indicator = null;
            int callbackCompleted = 0;

            Action<SaveSlotData> complete = result =>
            {
                if (System.Threading.Interlocked.Exchange(ref callbackCompleted, 1) != 0)
                    return;
                bool current = IsMemberSaveRequestOwnerCurrent(captured);
                try
                {
                    if (indicator != null)
                        ManualSaveIndicatorSync.EndTrackedLocal(indicator, current);
                }
                catch (Exception exception)
                {
                    current = false;
                    CoopMod.Logger.LogWarning("[SaveFork] The member saving indicator could not be ended: " +
                        exception.GetType().Name + ": " + exception.Message);
                }
                current = current && IsMemberSaveRequestOwnerCurrent(captured);
                // The native continuation owns the caller's live save UI and can
                // read MainGame.me again. Retire this request and its indicator
                // even after replacement, but never run that continuation on a
                // successor owner.
                if (current) onComplete(result);
            };

            try
            {
                if (!IsMemberSaveRequestOwnerCurrent(captured))
                {
                    complete(null);
                    return;
                }

                indicator = ManualSaveIndicatorSync.BeginTrackedLocal();
                // Beginning the indicator can call into the UI and transport.
                // Close that boundary before asking the runtime to send.
                if (!IsMemberSaveRequestOwnerCurrent(captured))
                {
                    complete(null);
                    return;
                }

                bool sent = MultiplayerSaveClientProduction.TryRequestSave(outcome =>
                    complete(outcome == MultiplayerSaveClientOutcome.Saved ? slot : null));
                if (!sent) complete(null);
            }
            catch (Exception exception)
            {
                complete(null);
                CoopMod.Logger.LogWarning("[SaveFork] The member's save request failed: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        private static bool TryCaptureMemberSaveRequestOwner(SaveSlotData pickedSlot,
            GameSave expectedSave, out MemberSaveRequestOwner owner)
        {
            owner = null;
            try
            {
                MainGame game = MainGame.me;
                SaveSlotData sessionSlot = game?.save_slot;
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
                ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                GUIElements gui = GUIElements.me;
                ulong actorSteamId = session?.LocalActorSteamId ?? 0UL;
                ulong worldGenerationId = transport?.ActiveWorldGenerationId ?? 0UL;
                if (game == null || !MainGame.game_started || expectedSave == null ||
                    !ReferenceEquals(game.save, expectedSave) || sessionSlot == null ||
                    !IsSessionSlot(sessionSlot, pickedSlot) || transport == null ||
                    lobby == null || session == null ||
                    session.Role != ActorOperationSessionRole.Client || actorSteamId == 0UL ||
                    actorSteamId == session.HostSteamId || session.LobbyId == 0UL ||
                    session.HostSteamId == 0UL || session.Epoch == 0UL ||
                    worldGenerationId == 0UL || !lobby.IsInLobby || lobby.IsHost ||
                    lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                    return false;

                owner = new MemberSaveRequestOwner
                {
                    Game = game,
                    Save = expectedSave,
                    PickedSlot = pickedSlot,
                    PickedSlotName = pickedSlot.filename_no_extension,
                    SessionSlot = sessionSlot,
                    SessionSlotName = sessionSlot.filename_no_extension,
                    Session = session,
                    Transport = transport,
                    Lobby = lobby,
                    Gui = gui,
                    ActorSteamId = actorSteamId,
                    WorldGenerationId = worldGenerationId
                };
                return IsMemberSaveRequestOwnerPassiveCurrent(owner);
            }
            catch (Exception) { owner = null; return false; }
        }

        private static bool IsMemberSaveRequestOwnerCurrent(MemberSaveRequestOwner owner)
        {
            if (!IsMemberSaveRequestOwnerPassiveCurrent(owner)) return false;
            try
            {
                if (!SteamManager.Initialized ||
                    SteamUser.GetSteamID().m_SteamID != owner.ActorSteamId ||
                    SteamMatchmaking.GetLobbyOwner(owner.Lobby.CurrentLobbyID).m_SteamID !=
                        owner.Session.HostSteamId ||
                    !owner.Transport.TryReadMemberMultiplayerSaveSession(
                        out MultiplayerSaveSession laneSession, out ulong currentActor) ||
                    currentActor != owner.ActorSteamId ||
                    !laneSession.Matches(owner.Session.LobbyId, owner.Session.HostSteamId,
                        owner.Session.Epoch, owner.WorldGenerationId) ||
                    !ActorOperationSession.TryGetCurrent(owner.Session.LobbyId,
                        owner.ActorSteamId, owner.Session.HostSteamId,
                        out ActorOperationSessionBinding live, out _) ||
                    !ReferenceEquals(live, owner.Session))
                    return false;
                return IsMemberSaveRequestOwnerPassiveCurrent(owner);
            }
            catch (Exception) { return false; }
        }

        private static bool IsMemberSaveRequestOwnerPassiveCurrent(
            MemberSaveRequestOwner owner)
        {
            if (owner == null || !MainGame.game_started ||
                !ReferenceEquals(MainGame.me, owner.Game) || owner.Game == null ||
                !ReferenceEquals(owner.Game.save, owner.Save) ||
                !ReferenceEquals(owner.Game.save_slot, owner.SessionSlot) ||
                !ReferenceEquals(SteamP2PManager.ExistingInstance, owner.Transport) ||
                !ReferenceEquals(SteamLobbyManager.ExistingInstance, owner.Lobby) ||
                !ReferenceEquals(owner.Transport.WorldEntryAdmissionSession, owner.Session) ||
                owner.Transport.ActiveWorldGenerationId != owner.WorldGenerationId ||
                !ReferenceEquals(GUIElements.me, owner.Gui) || owner.PickedSlot == null ||
                owner.SessionSlot == null || owner.PickedSlot.filename_no_extension !=
                    owner.PickedSlotName || owner.SessionSlot.filename_no_extension !=
                    owner.SessionSlotName ||
                !IsSessionSlot(owner.SessionSlot, owner.PickedSlot))
                return false;
            return owner.Session.Role == ActorOperationSessionRole.Client &&
                owner.Session.LocalActorSteamId == owner.ActorSteamId &&
                owner.ActorSteamId != 0UL && owner.ActorSteamId != owner.Session.HostSteamId &&
                owner.Session.LobbyId != 0UL && owner.Session.HostSteamId != 0UL &&
                owner.Session.Epoch != 0UL && owner.Lobby.IsInLobby && !owner.Lobby.IsHost &&
                owner.Lobby.CurrentLobbyID.m_SteamID == owner.Session.LobbyId;
        }
    }
}
