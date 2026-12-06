using System;
using System.IO;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Pins the local campaign and actor that authorized one new manual save.
    /// Menu callbacks keep this binding across the rename dialog; the native
    /// writer revalidates it before preparation, serialization, and publication.
    /// </summary>
    internal sealed class ManualSaveOperationBinding
    {
        private readonly MainGame game;
        private readonly GameSave save;
        private readonly WorldGameObject player;
        private readonly Item playerData;
        private readonly World world;
        private readonly Transform worldRoot;
        private readonly SaveSlotData currentSaveSlot;
        private readonly string currentSaveSlotName;
        private readonly SerializableGameMap map;
        private readonly bool gameStarted;
        private readonly SaveSlotsMenuGUI menu;
        private readonly object menuGeneration;
        private readonly bool menuRoute;
        private readonly bool saveGameMode;
        private readonly bool multiplayerSaveMode;
        private readonly string nativeSaveFolder;
        private readonly string canonicalSaveFolder;
        private readonly SteamLobbyManager lobby;
        private readonly ulong lobbyId;
        private readonly bool inLobby;
        private readonly bool multiplayerContext;
        private readonly OnlineCoopManager onlineCoop;
        private readonly bool onlineCoopEnabled;
        private readonly LocalCoopManager localCoop;
        private readonly bool localCoopEnabled;
        private readonly ulong characterSessionGeneration;
        private readonly bool characterSessionActive;
        private readonly ActorOperationSessionBinding actorSession;
        private readonly SteamIdCharacterHandle localActor;
        private readonly ulong localActorSteamId;
        private readonly ulong lobbyOwnerSteamId;

        private ManualSaveOperationBinding(SaveSlotsMenuGUI menu, bool menuRoute,
            object menuGeneration, string nativeSaveFolder, string canonicalSaveFolder,
            ActorOperationSessionBinding actorSession,
            SteamIdCharacterHandle localActor, ulong localActorSteamId,
            ulong lobbyOwnerSteamId, ulong characterSessionGeneration,
            bool characterSessionActive)
        {
            this.menu = menu;
            this.menuRoute = menuRoute;
            this.menuGeneration = menuGeneration;
            this.nativeSaveFolder = nativeSaveFolder;
            this.canonicalSaveFolder = canonicalSaveFolder;
            this.actorSession = actorSession;
            this.localActor = localActor;
            this.localActorSteamId = localActorSteamId;
            this.lobbyOwnerSteamId = lobbyOwnerSteamId;

            game = MainGame.me;
            save = game?.save;
            player = game?.player;
            playerData = player?.data;
            world = game?.world;
            worldRoot = game?.world_root;
            currentSaveSlot = game?.save_slot;
            currentSaveSlotName = currentSaveSlot?.filename_no_extension;
            map = save?.map;
            gameStarted = MainGame.game_started;
            saveGameMode = MainMenuPatches.IsSaveGameMode;
            multiplayerSaveMode = MainMenuPatches.IsMultiplayerSaveMode;
            multiplayerContext = MainMenuPatches.IsMultiplayerSaveContextActive();
            lobby = SteamLobbyManager.Instance;
            lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
            inLobby = lobby?.IsInLobby == true;
            onlineCoop = OnlineCoopManager.Instance;
            onlineCoopEnabled = onlineCoop?.IsOnlineCoopEnabled == true;
            localCoop = LocalCoopManager.Instance;
            localCoopEnabled = localCoop?.IsLocalCoopEnabled == true;
            this.characterSessionGeneration = characterSessionGeneration;
            this.characterSessionActive = characterSessionActive;
        }

        internal GameSave Save => save;
        internal string SaveFolder => nativeSaveFolder;
        internal bool UsesMultiplayerNamespace => multiplayerContext;
        internal SaveSlotsMenuGUI Menu => menu;
        internal bool IsMenuRoute => menuRoute;

        internal static bool TryCapture(SaveSlotsMenuGUI menu, bool menuRoute,
            out ManualSaveOperationBinding binding, out string error)
        {
            binding = null;
            error = null;

            MainGame currentGame = MainGame.me;
            if (currentGame == null || currentGame.save == null ||
                currentGame.player == null || currentGame.player.data == null ||
                currentGame.save.map == null || !MainGame.game_started)
            {
                error = "The active started game, player, player data, or campaign map is unavailable.";
                return false;
            }

            if (menuRoute && (menu == null || !MainMenuPatches.IsSaveGameMode))
            {
                error = "The save menu is no longer in Save Game mode.";
                return false;
            }

            object menuGeneration = null;
            if (menuRoute && !ManualSaveNewSaveFlow.TryCaptureMenuGeneration(
                    menu, out menuGeneration))
            {
                error = "The save menu is not the current open menu generation.";
                return false;
            }

            if (!CampaignSaveManifestPatches.CanUseSave(currentGame.save))
            {
                error = "The active campaign is not admitted for saving.";
                return false;
            }

            string folder;
            string canonicalFolder;
            try
            {
                folder = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder))
                {
                    error = "The native save folder is unavailable.";
                    return false;
                }
                canonicalFolder = Path.GetFullPath(folder);
            }
            catch (Exception ex)
            {
                error = "Could not resolve the native save folder: " + ex.Message;
                return false;
            }

            // Pin the resolver session before any callback-capable Steam identity
            // or lobby-owner queries. The handle itself is a durable character
            // identity and intentionally carries no session-generation field.
            ulong characterGeneration = SteamIdCharacterResolver.SessionGeneration;
            bool characterSessionActive = SteamIdCharacterResolver.IsSessionActive;
            if (!TryCaptureCurrentActor(out ActorOperationSessionBinding actorSession,
                    out SteamIdCharacterHandle localActor, out ulong localActorSteamId,
                    out ulong ownerSteamId, out error))
            {
                return false;
            }

            binding = new ManualSaveOperationBinding(menu, menuRoute, menuGeneration,
                folder, canonicalFolder, actorSession, localActor,
                localActorSteamId, ownerSteamId, characterGeneration,
                characterSessionActive);
            if (!binding.IsCurrent(out error))
            {
                binding = null;
                return false;
            }
            return true;
        }

        internal bool IsCurrent(out string error)
        {
            error = null;
            if (!MainGame.game_started || MainGame.game_started != gameStarted ||
                !ReferenceEquals(MainGame.me, game) || game == null ||
                !ReferenceEquals(game.save, save) || !ReferenceEquals(game.player, player) ||
                !ReferenceEquals(player?.data, playerData) ||
                !ReferenceEquals(game.world, world) ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(game.save_slot, currentSaveSlot) ||
                !string.Equals(game.save_slot?.filename_no_extension,
                    currentSaveSlotName, StringComparison.Ordinal) ||
                !ReferenceEquals(save?.map, map))
            {
                error = "The active game, player, save slot, or campaign map changed.";
                return false;
            }

            if (!CampaignSaveManifestPatches.CanUseSave(save))
            {
                error = "The active campaign is no longer admitted for saving.";
                return false;
            }

            try
            {
                string folder = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrWhiteSpace(folder) ||
                    !string.Equals(Path.GetFullPath(folder), canonicalSaveFolder,
                        StringComparison.Ordinal))
                {
                    error = "The native save folder changed while the save was pending.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = "Could not revalidate the native save folder: " + ex.Message;
                return false;
            }

            if (!ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                (lobby?.CurrentLobbyID.m_SteamID ?? 0UL) != lobbyId ||
                (lobby?.IsInLobby == true) != inLobby ||
                (MainMenuPatches.IsMultiplayerSaveContextActive() != multiplayerContext) ||
                !ReferenceEquals(OnlineCoopManager.Instance, onlineCoop) ||
                (onlineCoop?.IsOnlineCoopEnabled == true) != onlineCoopEnabled ||
                !ReferenceEquals(LocalCoopManager.Instance, localCoop) ||
                (localCoop?.IsLocalCoopEnabled == true) != localCoopEnabled ||
                SteamIdCharacterResolver.SessionGeneration != characterSessionGeneration ||
                SteamIdCharacterResolver.IsSessionActive != characterSessionActive)
            {
                error = "The authenticated session changed while the save was pending.";
                return false;
            }

            if (menuRoute && !IsCurrentMenuGeneration())
            {
                error = "The save menu context changed while the save was pending.";
                return false;
            }

            try
            {
                if (actorSession == null)
                {
                    // Offline and local co-op saves have no admitted Steam actor.
                    // Session-generation and reference snapshots above prevent this
                    // operation from following a later lobby admission.
                    if (inLobby || onlineCoopEnabled)
                    {
                        error = "A multiplayer lobby is active without an authenticated local actor.";
                        return false;
                    }
                    return true;
                }

                if (!inLobby || lobby == null || !SteamManager.Initialized ||
                    !ActorOperationSession.TryGetLobbyBinding(lobbyId, out ActorOperationSessionBinding beforeQueries) ||
                    !ReferenceEquals(beforeQueries, actorSession))
                {
                    error = "The captured actor session is no longer current.";
                    return false;
                }

                CSteamID currentActor = SteamUser.GetSteamID();
                CSteamID currentOwner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (currentActor == CSteamID.Nil || currentOwner == CSteamID.Nil ||
                    currentActor.m_SteamID != localActorSteamId ||
                    currentOwner.m_SteamID != lobbyOwnerSteamId ||
                    !ActorOperationSession.TryGetCurrent(lobbyId, currentActor.m_SteamID,
                        currentOwner.m_SteamID, out ActorOperationSessionBinding currentBinding,
                        out ActorOperationSessionFailure _ ) ||
                    !ReferenceEquals(currentBinding, actorSession))
                {
                    error = "The captured lobby actor or owner changed.";
                    return false;
                }

                if (!SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle resolvedActor,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(resolvedActor, localActor) ||
                    resolvedActor.SteamId != localActorSteamId ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(resolvedActor,
                        out WorldGameObject resolvedPlayer, out CharacterHandleFailure _) ||
                    !ReferenceEquals(resolvedPlayer, player))
                {
                    error = "The local admitted character no longer owns the live player object.";
                    return false;
                }

                // Recheck the application binding after character resolution, which
                // consults the current Steam identity again.
                if (!ActorOperationSession.TryGetLobbyBinding(lobbyId, out beforeQueries) ||
                    !ReferenceEquals(beforeQueries, actorSession))
                {
                    error = "The captured actor session changed during identity resolution.";
                    return false;
                }
                currentActor = SteamUser.GetSteamID();
                currentOwner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (currentActor == CSteamID.Nil || currentOwner == CSteamID.Nil ||
                    currentActor.m_SteamID != localActorSteamId ||
                    currentOwner.m_SteamID != lobbyOwnerSteamId ||
                    !ActorOperationSession.TryGetCurrent(lobbyId, currentActor.m_SteamID,
                        currentOwner.m_SteamID, out currentBinding,
                        out ActorOperationSessionFailure _) ||
                    !ReferenceEquals(currentBinding, actorSession))
                {
                    error = "The captured actor session changed during identity resolution.";
                    return false;
                }

                // The durable handle may be the same object after an admission
                // restart for the same account. Only the resolver's session
                // generation distinguishes that stale operation; recheck it
                // after all callback-capable Steam/owner identity queries above.
                if (SteamIdCharacterResolver.SessionGeneration != characterSessionGeneration ||
                    SteamIdCharacterResolver.IsSessionActive != characterSessionActive)
                {
                    error = "The character session changed during identity resolution.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "Could not revalidate the authenticated actor session: " + ex.Message;
                return false;
            }
        }

        internal bool IsCurrentMenuGeneration()
        {
            return !menuRoute || (menu != null &&
                ManualSaveNewSaveFlow.IsCurrentMenuGeneration(menu, menuGeneration) &&
                MainMenuPatches.IsSaveGameMode == saveGameMode &&
                MainMenuPatches.IsMultiplayerSaveMode == multiplayerSaveMode);
        }

        /// <summary>
        /// Cheap per-frame lifetime guard for the pending-ticket timeout pump.
        /// It intentionally avoids filesystem and Steam account/owner queries;
        /// full authenticated revalidation remains at every native boundary.
        /// </summary>
        internal bool IsPinnedLifetimeCurrent(out string error)
        {
            error = null;
            if (!IsGameplayLifetimeCurrent() || (menuRoute && !IsCurrentMenuGeneration()))
            {
                error = "The pinned game, UI, or session lifetime changed while the save was pending.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Checks gameplay/session ownership without requiring the save menu to
        /// remain open. A menu-only close should release its indicator normally;
        /// a replaced world must not let the old ticket touch successor UI.
        /// </summary>
        internal bool IsGameplayLifetimeCurrent()
        {
            try
            {
                if (!MainGame.game_started || !gameStarted ||
                !ReferenceEquals(MainGame.me, game) || game == null ||
                !ReferenceEquals(game.save, save) || !ReferenceEquals(game.player, player) ||
                !ReferenceEquals(player?.data, playerData) ||
                !ReferenceEquals(game.world, world) ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(game.save_slot, currentSaveSlot) ||
                !ReferenceEquals(save?.map, map) ||
                SteamIdCharacterResolver.SessionGeneration != characterSessionGeneration ||
                SteamIdCharacterResolver.IsSessionActive != characterSessionActive ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                (lobby?.CurrentLobbyID.m_SteamID ?? 0UL) != lobbyId ||
                (lobby?.IsInLobby == true) != inLobby ||
                !ReferenceEquals(OnlineCoopManager.Instance, onlineCoop) ||
                (onlineCoop?.IsOnlineCoopEnabled == true) != onlineCoopEnabled ||
                !ReferenceEquals(LocalCoopManager.Instance, localCoop) ||
                (localCoop?.IsLocalCoopEnabled == true) != localCoopEnabled ||
                MainMenuPatches.IsMultiplayerSaveContextActive() != multiplayerContext)
                    return false;

                if (actorSession != null &&
                    (!ActorOperationSession.TryGetLobbyBinding(lobbyId,
                        out ActorOperationSessionBinding current) ||
                     !ReferenceEquals(current, actorSession)))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryCaptureCurrentActor(
            out ActorOperationSessionBinding actorSession,
            out SteamIdCharacterHandle localActor,
            out ulong localActorSteamId,
            out ulong ownerSteamId,
            out string error)
        {
            actorSession = null;
            localActor = null;
            localActorSteamId = 0UL;
            ownerSteamId = 0UL;
            error = null;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            try
            {
                bool onlineBoundary = lobby?.IsInLobby == true ||
                    OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
                if (!onlineBoundary)
                    return true;

                if (lobby?.IsInLobby != true || lobby.CurrentLobbyID == CSteamID.Nil ||
                    !SteamManager.Initialized)
                {
                    error = "The online save has no active Steam lobby identity.";
                    return false;
                }

                ulong currentLobbyId = lobby.CurrentLobbyID.m_SteamID;
                // Capture this immutable lifetime before callback-capable account
                // and lobby-owner queries; later values must validate this same object.
                if (!ActorOperationSession.TryGetLobbyBinding(currentLobbyId,
                        out actorSession))
                {
                    error = "The online save has no admitted application session.";
                    return false;
                }

                CSteamID local = SteamUser.GetSteamID();
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (local == CSteamID.Nil || owner == CSteamID.Nil ||
                    !ActorOperationSession.TryGetCurrent(currentLobbyId,
                        local.m_SteamID, owner.m_SteamID,
                        out ActorOperationSessionBinding currentBinding,
                        out ActorOperationSessionFailure _ ) ||
                    !ReferenceEquals(currentBinding, actorSession))
                {
                    actorSession = null;
                    error = "The local account and current lobby owner do not match the admitted session.";
                    return false;
                }

                if (!SteamIdCharacterResolver.TryResolveLocal(out localActor,
                        out CharacterHandleFailure _) ||
                    localActor.SteamId != local.m_SteamID ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(localActor,
                        out WorldGameObject player, out CharacterHandleFailure _) ||
                    !ReferenceEquals(player, MainGame.me?.player))
                {
                    actorSession = null;
                    localActor = null;
                    error = "The local admitted actor does not own the live player object.";
                    return false;
                }

                localActorSteamId = local.m_SteamID;
                ownerSteamId = owner.m_SteamID;
                return true;
            }
            catch (Exception ex)
            {
                actorSession = null;
                localActor = null;
                localActorSteamId = ownerSteamId = 0UL;
                error = "Could not capture the authenticated actor session: " + ex.Message;
                return false;
            }
        }
    }
}
