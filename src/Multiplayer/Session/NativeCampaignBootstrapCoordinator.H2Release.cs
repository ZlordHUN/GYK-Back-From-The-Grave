using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Session-scoped storage evidence of one released native new-game host
    /// world: the exact campaign, its H1 and H2 references and local
    /// selection, and the materialized native slot. It fences the published
    /// enrollment after the bootstrap Attempt retires and lets later steps
    /// find the exact released campaign. It holds no open storage handle and
    /// is never install, entry, or gameplay authority.
    /// </summary>
    internal sealed class NativeBootstrapReleasedHostWorld :
        IReleasedNativeWorldEntryFailureOwner
    {
        private sealed class ActivatedTargets
        {
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object WorldRoot;

            internal ActivatedTargets(MainGame game, GameSave save,
                SaveSlotData slot)
            {
                Game = game;
                Save = save;
                Slot = slot;
                WorldRoot = game?.world_root;
            }
        }

        private sealed class FailureCleanupTargets
        {
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object World;
            internal readonly object WorldRoot;
            internal readonly object Player;
            internal readonly object PlayerCharacter;

            internal FailureCleanupTargets(MainGame game, GameSave save,
                SaveSlotData slot)
            {
                Game = game;
                Save = save;
                Slot = slot;
                World = game?.world;
                WorldRoot = game?.world_root;
                Player = game?.player;
                PlayerCharacter = game?.player_char;
            }
        }

        /// <summary>
        /// Evidence that the explicitly admitted fresh host character passed
        /// the real trusted-install path for this released save. The exact
        /// player component is added later, after native spawn and before the
        /// held Intro is released.
        /// </summary>
        internal sealed class FreshCharacterInstallAdmission
        {
            internal readonly NativeBootstrapReleasedHostWorld Owner;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly Item PlayerItem;
            internal readonly GameRes PlayerParameters;

            internal FreshCharacterInstallAdmission(
                NativeBootstrapReleasedHostWorld owner, MainGame game,
                GameSave save, SaveSlotData slot, Item playerItem,
                GameRes playerParameters)
            {
                Owner = owner;
                Game = game;
                Save = save;
                Slot = slot;
                PlayerItem = playerItem;
                PlayerParameters = playerParameters;
            }
        }

        private readonly SteamP2PManager transport;
        private readonly SteamLobbyManager lobby;
        private readonly ActorOperationSessionBinding session;
        private readonly MainGame releasedGame;
        private readonly GameSave releasedSave;
        private readonly SaveSlotData releasedSlot;
        private readonly SaveSlotData preReleaseSlot;
        private readonly GameLoadSync loadSync;
        private readonly object cycle;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly World releasedWorld;
        private readonly Transform releasedWorldRoot;
        private readonly object releasedPlayer;
        private readonly object releasedPlayerCharacter;
        private readonly GUIElements gui;
        private readonly SaveSlotsMenuGUI guiSaveMenu;
        private readonly MainMenuGUI mainMenu;
        private readonly DialogGUI dialog;
        private readonly LobbyGUI lobbyGui;
        private readonly JoinerProfileManager profiles;
        private readonly object profileAttempt;
        private readonly object profilePreparation;
        private readonly OnlineCoopManager online;
        private readonly CosmeticsSync cosmetics;
        private readonly EnvironmentEngine environment;
        private readonly SteamIdCharacterHandle profileHandle;
        private readonly CharacterHandleContinuation profileContinuation;
        private readonly ulong profileRegistryGeneration;
        private IWorldGenerationNativeRootProof activatedRoots;
        private ActivatedTargets activatedTargets;
        private FailureCleanupTargets failureCleanupTargets;
        private int releasedPlayerCleared;
        private int characterAdmissionClaimed;
        private int retired;
        private int syncReset;
        private int profileCancelled;
        private int gameStopped;
        private int cleanupRetirementArmed;
        private long cleanupAttemptGeneration;
        private int preActivationFailureCleanup;
        private FreshCharacterInstallAdmission freshCharacterInstallAdmission;

        internal NativeBootstrapReleasedHostWorld(SteamP2PManager ownedTransport,
            SteamLobbyManager ownedLobby, ActorOperationSessionBinding ownedSession,
            ulong lobbyId, NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference, CampaignRevisionReference h2Reference,
            ActiveCampaignSelectionRecord selection,
            CheckpointNativeMaterializationReadReceipt materialized, MainGame game,
            GameSave save, SaveSlotData slot, SaveSlotData ownedPreReleaseSlot,
            GameLoadSync ownedLoadSync,
            object ownedCycle, WorldEntryLoadAttempt ownedAttempt,
            World ownedWorld, Transform ownedWorldRoot, object player,
            object playerCharacter, GUIElements ownedGui,
            SaveSlotsMenuGUI ownedGuiSaveMenu, MainMenuGUI ownedMainMenu,
            DialogGUI ownedDialog, LobbyGUI ownedLobbyGui,
            JoinerProfileManager ownedProfiles, object ownedProfileAttempt,
            object ownedProfilePreparation, OnlineCoopManager ownedOnline,
            CosmeticsSync ownedCosmetics, EnvironmentEngine ownedEnvironment,
            SteamIdCharacterHandle ownedProfileHandle,
            CharacterHandleContinuation ownedProfileContinuation,
            ulong ownedProfileRegistryGeneration)
        {
            transport = ownedTransport;
            lobby = ownedLobby;
            session = ownedSession;
            releasedGame = game;
            releasedSave = save;
            releasedSlot = slot;
            preReleaseSlot = ownedPreReleaseSlot;
            loadSync = ownedLoadSync;
            cycle = ownedCycle;
            attempt = ownedAttempt;
            releasedWorld = ownedWorld;
            releasedWorldRoot = ownedWorldRoot;
            releasedPlayer = player;
            releasedPlayerCharacter = playerCharacter;
            gui = ownedGui;
            guiSaveMenu = ownedGuiSaveMenu;
            mainMenu = ownedMainMenu;
            dialog = ownedDialog;
            lobbyGui = ownedLobbyGui;
            loadingGui = ownedGui?.loading;
            profiles = ownedProfiles;
            profileAttempt = ownedProfileAttempt;
            profilePreparation = ownedProfilePreparation;
            online = ownedOnline;
            cosmetics = ownedCosmetics;
            environment = ownedEnvironment;
            profileHandle = ownedProfileHandle;
            profileContinuation = ownedProfileContinuation;
            profileRegistryGeneration = ownedProfileRegistryGeneration;
            LobbyId = lobbyId;
            CampaignId = h1Namespace.CampaignId;
            BootstrapId = h1Namespace.BootstrapId;
            StoreId = h1Namespace.StoreId;
            CatalogRoot = h1Namespace.CatalogRoot;
            StoreRoot = h1Namespace.StoreRoot;
            H1Reference = h1Reference;
            H2Reference = h2Reference;
            Selection = selection;
            NativeFolderPath = materialized.FolderPath;
            MaterializedBasename = materialized.Basename;
        }

        internal ulong LobbyId { get; }
        internal Guid CampaignId { get; }
        internal Guid BootstrapId { get; }
        internal Guid StoreId { get; }
        internal string CatalogRoot { get; }
        internal string StoreRoot { get; }
        internal CampaignRevisionReference H1Reference { get; }
        internal CampaignRevisionReference H2Reference { get; }
        internal ActiveCampaignSelectionRecord Selection { get; }
        internal string NativeFolderPath { get; }
        internal string MaterializedBasename { get; }
        internal ActorOperationSessionBinding Session => session;
        internal MainGame ReleasedGame => releasedGame;
        internal GameSave ReleasedSave => releasedSave;
        internal SaveSlotData ReleasedSlot => releasedSlot;
        internal IWorldGenerationNativeRootProof ActivatedRoots => activatedRoots;

        /// <summary>
        /// Passive: this unretired record belongs to exactly this transport,
        /// session, and accepted new-game attempt.
        /// </summary>
        internal bool MatchesServeScope(SteamP2PManager expectedTransport,
            ActorOperationSessionBinding expectedSession,
            WorldEntryLoadAttempt expectedAttempt) =>
            Volatile.Read(ref retired) == 0 && expectedTransport != null &&
            expectedSession != null && expectedAttempt != null &&
            ReferenceEquals(transport, expectedTransport) &&
            ReferenceEquals(session, expectedSession) &&
            ReferenceEquals(attempt, expectedAttempt);

        /// <summary>
        /// Passive: this published, unretired record is the activated live
        /// world of exactly this transport, session, world generation and
        /// campaign, and names one selected store. Unlike the serve scope it
        /// does not need the new-game attempt to be active, so it holds for
        /// the running joins of the session that follow.
        /// </summary>
        internal bool IsRunningJoinSourcePassiveCurrent(SteamP2PManager expectedTransport,
            ActorOperationSessionBinding expectedSession, ulong generationId,
            Guid campaignId)
        {
            try
            {
                IWorldGenerationNativeRootProof roots = Volatile.Read(ref activatedRoots);
                ActiveCampaignSelectionRecord selection = Selection;
                return Volatile.Read(ref retired) == 0 &&
                    IsPublishedReleasedHostWorld(this) && expectedTransport != null &&
                    expectedSession != null && attempt != null && roots != null &&
                    ReferenceEquals(transport, expectedTransport) &&
                    ReferenceEquals(session, expectedSession) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    session.Role == ActorOperationSessionRole.Host &&
                    session.LocalActorSteamId == session.HostSteamId &&
                    generationId != 0UL && attempt.WorldGenerationId == generationId &&
                    campaignId != Guid.Empty && CampaignId == campaignId &&
                    selection != null && selection.CampaignId == CampaignId &&
                    selection.StoreId == StoreId && selection.Generation != 0UL &&
                    !string.IsNullOrEmpty(CatalogRoot) &&
                    transport.IsActiveWorldGenerationCurrent(session, generationId, roots) &&
                    IsActivatedRootsPassivelyCurrent(roots,
                        Volatile.Read(ref activatedTargets)) &&
                    Volatile.Read(ref retired) == 0;
            }
            catch (Exception) { return false; }
        }

        internal bool MatchesFailureScope(GameLoadSync sync,
            WorldEntryLoadAttempt expectedAttempt, object expectedCycle) =>
            ReferenceEquals(sync, loadSync) &&
            ReferenceEquals(expectedAttempt, attempt) &&
            ReferenceEquals(expectedCycle, cycle) && attempt != null &&
            cycle != null;

        internal bool IsPassivelyCurrent()
        {
            try
            {
                bool ownerCurrent = Volatile.Read(ref retired) == 0 &&
                    transport != null && lobby != null && session != null &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                    ReferenceEquals(MainGame.me, releasedGame) &&
                    ReferenceEquals(releasedGame?.save, releasedSave) &&
                    profileHandle != null && profileContinuation != null &&
                    profileHandle.SteamId == session.LocalActorSteamId &&
                    profileHandle.SteamId == session.HostSteamId &&
                    SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                        profileContinuation, profileRegistryGeneration);
                if (!ownerCurrent) return false;

                IWorldGenerationNativeRootProof roots = activatedRoots;
                if (roots == null)
                {
                    if (ReferenceEquals(releasedGame.save_slot, preReleaseSlot))
                        return ReferenceEquals(releasedGame.world, releasedWorld) &&
                            ReferenceEquals(releasedGame.world_root, releasedWorldRoot) &&
                            (Volatile.Read(ref releasedPlayerCleared) == 0
                                ? ReferenceEquals(releasedGame.player, releasedPlayer)
                                : releasedGame.player == null) &&
                            ReferenceEquals(releasedGame.player_char,
                                releasedPlayerCharacter);

                    // The exact new-game continuation activates its proof
                    // before the native completion invokes StartPlayingGame.
                    // Admit that same proof lazily for the host prefix, but
                    // only for this already materialized save/slot pair.
                    if (!ReferenceEquals(releasedGame.save_slot, releasedSlot) ||
                        !ReferenceEquals(releasedSlot?.linked_save, releasedSave) ||
                        attempt == null ||
                        !transport.TryCaptureActiveWorldGenerationRoots(session,
                            attempt.WorldGenerationId, attempt,
                            out IWorldGenerationNativeRootProof activeRoots) ||
                        !TryBindActivatedRoots(activeRoots))
                        return false;
                    roots = Volatile.Read(ref activatedRoots);
                    return roots != null && IsActivatedRootsPassivelyCurrent(roots,
                        Volatile.Read(ref activatedTargets));
                }

                // Once activated, the released world is the session's live
                // world while its exact generation and roots stay active. That
                // outlives the new-game attempt: a starting player who leaves
                // revokes the attempt and an accepted running join replaces
                // it, but neither changes the world.
                if (attempt == null || activatedTargets == null ||
                    !transport.IsActiveWorldGenerationCurrent(session,
                        attempt.WorldGenerationId, roots))
                    return false;

                // The proof query above is the last callback-capable read; the
                // passive comparisons below close it with identity reads.
                return IsActivatedRootsPassivelyCurrent(roots,
                    Volatile.Read(ref activatedTargets));
            }
            catch (Exception) { return false; }
        }

        private bool IsOwnedStoppedWorldCurrent()
        {
            FailureCleanupTargets targets = Volatile.Read(ref failureCleanupTargets);
            if (targets == null) return false;
            if (!ReferenceEquals(MainGame.me, releasedGame) && MainGame.me != null)
                return false;
            return releasedGame == null ||
                (IsOldOrCleared(releasedGame.world, targets.World) &&
                 IsOldOrCleared(releasedGame.world_root, targets.WorldRoot) &&
                 IsOldOrCleared(releasedGame.player, targets.Player) &&
                 IsOldOrCleared(releasedGame.player_char,
                    targets.PlayerCharacter) &&
                 IsOldOrCleared(releasedGame.save, targets.Save) &&
                 IsOldOrCleared(releasedGame.save_slot, targets.Slot));
        }

        private static bool IsOldOrCleared(object current, object captured) =>
            current == null || ReferenceEquals(current, captured);

        internal bool IsReleaseOwnerPassivelyCurrent()
        {
            try
            {
                if (Volatile.Read(ref retired) != 0 || attempt == null ||
                    cycle == null || transport == null || lobby == null ||
                    session == null ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                    !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                    !attempt.MatchesSession(session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !lobby.IsInLobby || !lobby.IsHost ||
                    lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                    !SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                        profileContinuation, profileRegistryGeneration) ||
                    !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                    !ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) ||
                    !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, attempt) ||
                    !loadSync.IsWaitingForAttempt(attempt) ||
                    !ReferenceEquals(GUIElements.me, gui) ||
                    !ReferenceEquals(gui?.saves, guiSaveMenu) ||
                    !ReferenceEquals(gui?.main_menu, mainMenu) ||
                    !ReferenceEquals(gui?.dialog, dialog) ||
                    !ReferenceEquals(gui?.loading, loadingGui) ||
                    !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !IsReleasedProfileStageCurrent(ReleasedNativeFailureStage.Pending) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    !ReferenceEquals(CosmeticsSync.Instance, cosmetics) ||
                    !ReferenceEquals(EnvironmentEngine.me, environment) ||
                    !ReferenceEquals(MainGame.me, releasedGame) ||
                    !ReferenceEquals(releasedGame?.save, releasedSave))
                    return false;

                IWorldGenerationNativeRootProof roots =
                    Volatile.Read(ref activatedRoots);
                if (roots == null)
                {
                    return ReferenceEquals(releasedGame.save_slot, preReleaseSlot) &&
                        ReferenceEquals(releasedGame.world, releasedWorld) &&
                        ReferenceEquals(releasedGame.world_root, releasedWorldRoot) &&
                        (Volatile.Read(ref releasedPlayerCleared) == 0
                            ? ReferenceEquals(releasedGame.player, releasedPlayer)
                            : releasedGame.player == null) &&
                        ReferenceEquals(releasedGame.player_char,
                            releasedPlayerCharacter);
                }

                return IsActivatedRootsPassivelyCurrent(roots,
                    Volatile.Read(ref activatedTargets));
            }
            catch (Exception) { return false; }
        }

        private bool IsReleasedProfileStageCurrent(ReleasedNativeFailureStage stage)
        {
            bool cancelled = Volatile.Read(ref profileCancelled) != 0 ||
                stage >= ReleasedNativeFailureStage.ProfileCancelled;
            return cancelled
                ? ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                      profileAttempt) &&
                  profiles?.PendingCharacterLoadPreparation == null
                : ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                      profileAttempt) &&
                  ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                      profilePreparation);
        }

        internal bool IsReleaseOwnerCurrent()
        {
            try
            {
                return IsCurrent() && IsReleaseOwnerPassivelyCurrent();
            }
            catch (Exception) { return false; }
        }

        internal bool IsCurrent()
        {
            try
            {
                return Volatile.Read(ref retired) == 0 && transport != null &&
                    session != null && lobby != null &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    transport.IsCurrentWorldEntryAdmissionSession(session) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost && LobbyId != 0UL &&
                    lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                    session.Role == ActorOperationSessionRole.Host &&
                    session.LocalActorSteamId != 0UL &&
                    session.LocalActorSteamId == session.HostSteamId &&
                    session.LobbyId == LobbyId &&
                    ActorOperationSession.TryGetCurrent(session.LobbyId,
                        session.LocalActorSteamId, session.HostSteamId,
                        out ActorOperationSessionBinding current, out _) &&
                    ReferenceEquals(current, session) && IsPassivelyCurrent();
            }
            catch (Exception) { return false; }
        }

        internal void Retire()
        {
            // The exact synchronous LeaveLobby transition retires this
            // session-level record before its captured cleanup owner finishes.
            Interlocked.Exchange(ref retired, 1);
        }

        internal bool TryBindActivatedRoots(
            IWorldGenerationNativeRootProof roots)
        {
            if (roots == null || transport == null || attempt == null ||
                !transport.TryCaptureActiveWorldGenerationRoots(session,
                    attempt.WorldGenerationId, attempt,
                    out IWorldGenerationNativeRootProof currentRoots) ||
                !ReferenceEquals(currentRoots, roots) ||
                !ReferenceEquals(MainGame.me, releasedGame) ||
                !ReferenceEquals(releasedGame.save, releasedSave) ||
                !ReferenceEquals(releasedGame.save_slot, releasedSlot) ||
                !ReferenceEquals(releasedSlot?.linked_save, releasedSave))
                return false;
            IWorldGenerationNativeRootProof existing =
                Interlocked.CompareExchange(ref activatedRoots, roots, null);
            if (existing != null && !ReferenceEquals(existing, roots))
                return false;
            var candidate = new ActivatedTargets(releasedGame, releasedSave,
                releasedSlot);
            ActivatedTargets existingTargets =
                Interlocked.CompareExchange(ref activatedTargets, candidate, null);
            bool sameTargets = existingTargets == null ||
                 (ReferenceEquals(existingTargets.Game, candidate.Game) &&
                  ReferenceEquals(existingTargets.Save, candidate.Save) &&
                  ReferenceEquals(existingTargets.Slot, candidate.Slot) &&
                  ReferenceEquals(existingTargets.WorldRoot, candidate.WorldRoot));
            ActivatedTargets retainedTargets = existingTargets ?? candidate;
            if (sameTargets && IsActivatedRootsPassivelyCurrent(roots,
                    retainedTargets))
                return true;
            if (existing == null)
                Interlocked.CompareExchange(ref activatedRoots, null, roots);
            if (existingTargets == null)
                Interlocked.CompareExchange(ref activatedTargets, null, candidate);
            return false;
        }

        private bool IsActivatedRootsPassivelyCurrent(
            IWorldGenerationNativeRootProof roots, ActivatedTargets targets)
        {
            return roots != null && targets != null && transport != null &&
                attempt != null &&
                ReferenceEquals(Volatile.Read(ref activatedRoots), roots) &&
                ReferenceEquals(Volatile.Read(ref activatedTargets), targets) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.IsHost &&
                lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                profileHandle != null && profileContinuation != null &&
                profileHandle.SteamId == session.LocalActorSteamId &&
                profileHandle.SteamId == session.HostSteamId &&
                SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                    profileContinuation, profileRegistryGeneration) &&
                ReferenceEquals(MainGame.me, targets.Game) &&
                ReferenceEquals(targets.Game, releasedGame) &&
                ReferenceEquals(targets.Game.save, targets.Save) &&
                ReferenceEquals(targets.Save, releasedSave) &&
                ReferenceEquals(targets.Game.save_slot, targets.Slot) &&
                ReferenceEquals(targets.Slot, releasedSlot) &&
                ReferenceEquals(targets.Slot.linked_save, releasedSave) &&
                ReferenceEquals(targets.Game.world_root, targets.WorldRoot);
        }

        internal bool TryBeginPreActivationFailureCleanup()
        {
            if (Volatile.Read(ref activatedRoots) != null ||
                !ReferenceEquals(MainGame.me, releasedGame) ||
                !ReferenceEquals(releasedGame?.save, releasedSave) ||
                !ReferenceEquals(releasedGame?.save_slot, releasedSlot) ||
                !ReferenceEquals(releasedSlot?.linked_save, releasedSave) ||
                !ReferenceEquals(releasedGame?.world, releasedWorld) ||
                !ReferenceEquals(releasedGame?.world_root, releasedWorldRoot) ||
                Volatile.Read(ref releasedPlayerCleared) != 1 ||
                releasedGame?.player != null ||
                !ReferenceEquals(releasedGame?.player_char,
                    releasedPlayerCharacter) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                    profileContinuation, profileRegistryGeneration))
                return false;

            Volatile.Write(ref preActivationFailureCleanup, 1);
            return TryCaptureFailureCleanupTargets();
        }

        internal bool MarkReleasedPlayerCleared()
        {
            if (!ReferenceEquals(releasedGame?.player, null) ||
                !ReferenceEquals(MainGame.me, releasedGame)) return false;
            Interlocked.Exchange(ref releasedPlayerCleared, 1);
            return IsPassivelyCurrent();
        }

        bool IReleasedNativeWorldEntryFailureOwner.Matches(GameLoadSync sync,
            WorldEntryLoadAttempt expectedAttempt, object expectedCycle) =>
            ReferenceEquals(sync, loadSync) && ReferenceEquals(expectedAttempt, attempt) &&
            ReferenceEquals(expectedCycle, cycle) && attempt != null && cycle != null;

        bool IReleasedNativeWorldEntryFailureOwner.OwnsActivatedRoots(
            IWorldGenerationNativeRootProof roots) =>
            roots != null && ReferenceEquals(Volatile.Read(ref activatedRoots), roots);

        bool IReleasedNativeWorldEntryFailureOwner.IsCurrent(
            ReleasedNativeFailureStage stage)
        {
            if (stage <= ReleasedNativeFailureStage.OnlineCoopDisabled)
            {
                bool current = transport != null &&
                    transport.IsCurrentWorldEntryAdmissionSession(session);
                return current;
            }
            return true;
        }

        bool IReleasedNativeWorldEntryFailureOwner.IsPassivelyCurrent(
            ReleasedNativeFailureStage stage) => IsFailureOwnerPassivelyCurrent(stage);

        internal void PreserveLatchedFailureRoutingTombstone()
        {
            NativeCampaignBootstrapCoordinator.PreserveReleasedFailureRoutingTombstone(
                this, loadSync, attempt, cycle);
        }

        private bool IsFailureOwnerPassivelyCurrent(
            ReleasedNativeFailureStage stage)
        {
            try
            {
                bool lobbyRetirement = stage >= ReleasedNativeFailureStage.LobbyLeft;
                bool publishedOwner = Volatile.Read(ref retired) == 0 &&
                    IsPublishedReleasedHostWorld(this);
                bool ownedRetirement = lobbyRetirement &&
                    Volatile.Read(ref cleanupRetirementArmed) == 1 &&
                    Volatile.Read(ref retired) == 1 && IsReleasedHostWorldSlotEmpty();
                if ((!publishedOwner && !ownedRetirement) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                    !ReferenceEquals(GUIElements.me, gui) ||
                    !ReferenceEquals(gui?.saves, guiSaveMenu) ||
                    !ReferenceEquals(gui?.main_menu, mainMenu) ||
                    !ReferenceEquals(gui?.dialog, dialog) ||
                    !ReferenceEquals(gui?.loading, loadingGui) ||
                    !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    !ReferenceEquals(CosmeticsSync.Instance, cosmetics) ||
                    !ReferenceEquals(EnvironmentEngine.me, environment))
                    return false;

                bool preActivationFailure =
                    Volatile.Read(ref preActivationFailureCleanup) == 1 &&
                    Volatile.Read(ref activatedRoots) == null &&
                    stage < ReleasedNativeFailureStage.LobbyLeft;
                if ((stage >= ReleasedNativeFailureStage.FailureLatched ||
                     preActivationFailure) &&
                    stage < ReleasedNativeFailureStage.LobbyLeft &&
                    !TryCaptureFailureCleanupTargets()) return false;

                if (stage < ReleasedNativeFailureStage.ProfileCancelled)
                {
                    if (!ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                            profileAttempt) ||
                        !ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                            profilePreparation)) return false;
                }
                else if (!IsReleasedProfileStageCurrent(stage)) return false;

                bool syncResetComplete = stage >= ReleasedNativeFailureStage.SyncReset;
                if (syncResetComplete != (Volatile.Read(ref syncReset) != 0))
                    return false;
                if (!syncResetComplete)
                {
                    if (!loadSync.IsReleasedNativeFailureStageCurrent(cycle,
                            attempt, stage == ReleasedNativeFailureStage.Pending
                                    ? ReleasedNativeFailureStage.Pending
                                    : ReleasedNativeFailureStage.FailureLatched))
                        return false;
                }
                else if (!loadSync.IsReleasedNativeFailureStageCurrent(null,
                    null, ReleasedNativeFailureStage.SyncReset)) return false;

                if (stage >= ReleasedNativeFailureStage.MultiplayerSessionCleared &&
                    LobbyGUI.IsMultiplayerSessionActive) return false;

                if (!lobbyRetirement)
                {
                    if (!ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                        !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                        !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != LobbyId)
                        return false;
                }
                else if (transport.WorldEntryAdmissionSession != null ||
                    transport.ActiveWorldEntryAttempt != null || lobby.IsInLobby ||
                    lobby.CurrentLobbyID.m_SteamID != 0UL ||
                    transport.CurrentWorldEntryAttemptGeneration !=
                        NextWorldEntryAttemptGeneration(cleanupAttemptGeneration) ||
                    !IsOwnedActorSessionRetirementCurrent() ||
                    stage < ReleasedNativeFailureStage.GameStopped &&
                    !IsOwnedActiveSnapshotCurrent()) return false;

                if (stage >= ReleasedNativeFailureStage.OnlineCoopDisabled &&
                    online != null && online.IsOnlineCoopEnabled) return false;

                if (stage >= ReleasedNativeFailureStage.GameStopped)
                {
                    if (Volatile.Read(ref gameStopped) == 0 ||
                        !IsOwnedStoppedWorldCurrent()) return false;
                }
                else if (lobbyRetirement)
                {
                    if (!IsOwnedActiveSnapshotCurrent()) return false;
                }
                else if ((!preActivationFailure && !IsPassivelyCurrent()) ||
                    !IsFailureCleanupPassiveBoundaryCurrent(stage)) return false;

                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsPublishedReleasedHostWorld(
            NativeBootstrapReleasedHostWorld expected) =>
            NativeCampaignBootstrapCoordinator.IsPublishedReleasedHostWorld(expected);

        private static bool IsReleasedHostWorldSlotEmpty() =>
            NativeCampaignBootstrapCoordinator.IsReleasedHostWorldSlotEmpty();

        private bool IsFailureCleanupPassiveBoundaryCurrent(
            ReleasedNativeFailureStage stage)
        {
            bool pendingFailureBoundary = false;
            if (stage == ReleasedNativeFailureStage.Pending)
            {
                bool preActivationFailure =
                    Volatile.Read(ref preActivationFailureCleanup) == 1 &&
                    Volatile.Read(ref activatedRoots) == null;
                pendingFailureBoundary = loadSync.IsReleasedNativeFailureStageCurrent(
                    cycle, attempt, ReleasedNativeFailureStage.Pending) &&
                    (preActivationFailure
                        ? IsFailureCleanupTargetsCurrent()
                        : Volatile.Read(ref activatedRoots) != null &&
                          IsActivatedRootsPassivelyCurrent(
                              Volatile.Read(ref activatedRoots),
                              Volatile.Read(ref activatedTargets)));
            }

            bool commonBoundary = Volatile.Read(ref retired) == 0 &&
            IsPublishedReleasedHostWorld(this) &&
            ReferenceEquals(SteamP2PManager.Instance, transport) &&
            ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
            ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == LobbyId &&
            profileHandle != null && profileHandle.SteamId == session.LocalActorSteamId &&
            profileHandle.SteamId == session.HostSteamId &&
            (stage >= ReleasedNativeFailureStage.LobbyLeft
                ? IsOwnedActorSessionRetirementCurrent()
                : SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                    profileContinuation, profileRegistryGeneration)) &&
            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
            ((stage < ReleasedNativeFailureStage.ProfileCancelled &&
                ReferenceEquals(profiles?.PreparedCharacterLoadAttempt, profileAttempt) &&
                ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                    profilePreparation)) ||
             (stage >= ReleasedNativeFailureStage.ProfileCancelled &&
                IsReleasedProfileStageCurrent(stage))) &&
            ((stage == ReleasedNativeFailureStage.Pending &&
                Volatile.Read(ref preActivationFailureCleanup) == 1 &&
                pendingFailureBoundary) ||
             (stage == ReleasedNativeFailureStage.Pending &&
                Volatile.Read(ref preActivationFailureCleanup) == 0 &&
                pendingFailureBoundary) ||
             (stage < ReleasedNativeFailureStage.SyncReset &&
                stage != ReleasedNativeFailureStage.Pending &&
                loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    ReleasedNativeFailureStage.FailureLatched)) ||
             (stage >= ReleasedNativeFailureStage.SyncReset &&
                loadSync.IsReleasedNativeFailureStageCurrent(null, null,
                    ReleasedNativeFailureStage.SyncReset))) &&
            (stage < ReleasedNativeFailureStage.MultiplayerSessionCleared ||
                !LobbyGUI.IsMultiplayerSessionActive) &&
            (stage < ReleasedNativeFailureStage.OnlineCoopDisabled ||
                online == null || !online.IsOnlineCoopEnabled) &&
            ReferenceEquals(GUIElements.me, gui) &&
            ReferenceEquals(gui?.saves, guiSaveMenu) &&
            ReferenceEquals(gui?.main_menu, mainMenu) &&
            ReferenceEquals(gui?.dialog, dialog) &&
            ReferenceEquals(gui?.loading, loadingGui) &&
            ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
            ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
            ReferenceEquals(OnlineCoopManager.Instance, online) &&
            ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
            ReferenceEquals(EnvironmentEngine.me, environment);
            return commonBoundary && (stage == ReleasedNativeFailureStage.Pending
                ? pendingFailureBoundary
                : IsFailureCleanupTargetsCurrent());
        }

        private bool IsFailureResetExternalOwnerCurrent()
        {
            if (Volatile.Read(ref retired) != 0 ||
                !IsPublishedReleasedHostWorld(this)) return false;

            bool releaseCurrent = Volatile.Read(ref preActivationFailureCleanup) == 0
                ? IsPassivelyCurrent()
                : IsPreActivationFailureOwnerPassivelyCurrent();
            return releaseCurrent && IsFailureResetCapturedBoundaryCurrent();
        }

        private bool IsFailureResetCapturedBoundaryCurrent()
        {
            bool profileCurrent = Volatile.Read(ref profileCancelled) == 0
                ? ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                      profileAttempt) &&
                  ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                      profilePreparation)
                : ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                      profileAttempt) &&
                  profiles?.PendingCharacterLoadPreparation == null;
            return IsFailureCleanupTargetsCurrent() &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                    profileContinuation, profileRegistryGeneration) &&
                ReferenceEquals(GUIElements.me, gui) &&
                ReferenceEquals(gui?.saves, guiSaveMenu) &&
                ReferenceEquals(gui?.main_menu, mainMenu) &&
                ReferenceEquals(gui?.dialog, dialog) &&
                ReferenceEquals(gui?.loading, loadingGui) &&
                ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
                ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                profileCurrent && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
                ReferenceEquals(EnvironmentEngine.me, environment) &&
                Volatile.Read(ref retired) == 0 &&
                IsPublishedReleasedHostWorld(this);
        }

        private bool IsOwnedActorSessionRetirementCurrent() =>
            Volatile.Read(ref cleanupRetirementArmed) == 1 &&
            !SteamIdCharacterResolver.IsSessionActive &&
            SteamIdCharacterResolver.SessionGeneration == profileRegistryGeneration;

        private bool IsPreActivationFailureOwnerPassivelyCurrent() =>
            Volatile.Read(ref activatedRoots) == null &&
            ReferenceEquals(SteamP2PManager.Instance, transport) &&
            ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
            ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == LobbyId &&
            SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                profileContinuation, profileRegistryGeneration) &&
            IsFailureCleanupTargetsCurrent();

        private static long NextWorldEntryAttemptGeneration(long generation) =>
            generation == long.MaxValue ? 1L : generation + 1L;

        private bool IsOwnedActiveSnapshotCurrent()
        {
            FailureCleanupTargets targets = Volatile.Read(ref failureCleanupTargets);
            return targets != null && ReferenceEquals(MainGame.me, targets.Game) &&
                ReferenceEquals(targets.Game, releasedGame) &&
                ReferenceEquals(targets.Game.save, targets.Save) &&
                ReferenceEquals(targets.Save, releasedSave) &&
                ReferenceEquals(targets.Game.save_slot, targets.Slot) &&
                (ReferenceEquals(targets.Slot, releasedSlot) ||
                    (activatedRoots == null && ReferenceEquals(targets.Slot,
                        Volatile.Read(ref preActivationFailureCleanup) == 1
                            ? releasedSlot : preReleaseSlot))) &&
                ReferenceEquals(targets.Slot.linked_save, releasedSave) &&
                ReferenceEquals(targets.Game.world, targets.World) &&
                ReferenceEquals(targets.Game.world_root, targets.WorldRoot) &&
                ReferenceEquals(targets.Game.player, targets.Player) &&
                ReferenceEquals(targets.Game.player_char, targets.PlayerCharacter);
        }

        private bool TryCaptureFailureCleanupTargets()
        {
            FailureCleanupTargets existing = Volatile.Read(ref failureCleanupTargets);
            if (existing != null) return IsFailureCleanupTargetsCurrent();

            ActivatedTargets activation = Volatile.Read(ref activatedTargets);
            IWorldGenerationNativeRootProof roots = Volatile.Read(ref activatedRoots);
            if (activation != null)
            {
                if (roots == null || attempt == null ||
                    !transport.TryCaptureActiveWorldGenerationRoots(session,
                        attempt.WorldGenerationId, attempt,
                        out IWorldGenerationNativeRootProof currentRoots) ||
                    !ReferenceEquals(currentRoots, roots)) return false;
            }
            else if (roots != null ||
                !ReferenceEquals(releasedGame?.save_slot,
                    Volatile.Read(ref preActivationFailureCleanup) == 1
                        ? releasedSlot : preReleaseSlot) ||
                !ReferenceEquals(releasedGame?.world, releasedWorld) ||
                !ReferenceEquals(releasedGame?.world_root, releasedWorldRoot) ||
                !ReferenceEquals(releasedGame?.player_char, releasedPlayerCharacter) ||
                Volatile.Read(ref releasedPlayerCleared) != 1 ||
                releasedGame?.player != null)
                return false;

            var candidate = new FailureCleanupTargets(releasedGame,
                releasedSave, activation == null &&
                    Volatile.Read(ref preActivationFailureCleanup) == 0
                        ? preReleaseSlot : releasedSlot);
            if (!IsFailureCleanupCaptureBoundaryCurrent(activation, roots,
                    candidate)) return false;

            existing = Interlocked.CompareExchange(ref failureCleanupTargets,
                candidate, null);
            return (existing == null || ReferenceEquals(existing, candidate)) &&
                IsFailureCleanupTargetsCurrent();
        }

        private bool IsFailureCleanupCaptureBoundaryCurrent(
            ActivatedTargets activation, IWorldGenerationNativeRootProof roots,
            FailureCleanupTargets targets)
        {
            if (targets == null || !ReferenceEquals(MainGame.me, releasedGame) ||
                !ReferenceEquals(releasedGame?.save, releasedSave) ||
                !ReferenceEquals(releasedGame?.save_slot, targets.Slot) ||
                !ReferenceEquals(targets.Slot?.linked_save, releasedSave) ||
                !ReferenceEquals(releasedGame?.world, targets.World) ||
                !ReferenceEquals(releasedGame?.world_root, targets.WorldRoot) ||
                !ReferenceEquals(releasedGame?.player, targets.Player) ||
                !ReferenceEquals(releasedGame?.player_char, targets.PlayerCharacter) ||
                !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                !(loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                      ReleasedNativeFailureStage.FailureLatched) ||
                  Volatile.Read(ref preActivationFailureCleanup) == 1 &&
                  loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                      ReleasedNativeFailureStage.Pending)) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(profileHandle,
                    profileContinuation, profileRegistryGeneration))
                return false;

            if (activation == null)
                return roots == null && ReferenceEquals(targets.Slot,
                    Volatile.Read(ref preActivationFailureCleanup) == 1
                        ? releasedSlot : preReleaseSlot) &&
                    ReferenceEquals(targets.World, releasedWorld) &&
                    ReferenceEquals(targets.WorldRoot, releasedWorldRoot) &&
                    targets.Player == null &&
                    ReferenceEquals(targets.PlayerCharacter, releasedPlayerCharacter);

            return ReferenceEquals(Volatile.Read(ref activatedTargets), activation) &&
                ReferenceEquals(Volatile.Read(ref activatedRoots), roots) &&
                ReferenceEquals(targets.Slot, releasedSlot) &&
                ReferenceEquals(targets.WorldRoot, activation.WorldRoot);
        }

        private bool IsFailureCleanupTargetsCurrent()
        {
            FailureCleanupTargets targets = Volatile.Read(ref failureCleanupTargets);
            return targets != null && ReferenceEquals(MainGame.me, targets.Game) &&
                ReferenceEquals(targets.Game, releasedGame) &&
                ReferenceEquals(targets.Game.save, targets.Save) &&
                ReferenceEquals(targets.Save, releasedSave) &&
                ReferenceEquals(targets.Game.save_slot, targets.Slot) &&
                ReferenceEquals(targets.Slot?.linked_save, releasedSave) &&
                ReferenceEquals(targets.Game.world, targets.World) &&
                ReferenceEquals(targets.Game.world_root, targets.WorldRoot) &&
                ReferenceEquals(targets.Game.player, targets.Player) &&
                ReferenceEquals(targets.Game.player_char, targets.PlayerCharacter);
        }

        bool IReleasedNativeWorldEntryFailureOwner.Run(
            ReleasedNativeFailureStep step, string reason) =>
            RunReleasedNativeFailureStep(step, reason);

        private bool RunReleasedNativeFailureStep(
            ReleasedNativeFailureStep step, string reason)
        {
            switch (step)
            {
                case ReleasedNativeFailureStep.CancelPreparedCharacter:
                    if (profiles == null ||
                        (profileAttempt == null && profilePreparation == null))
                    {
                        Volatile.Write(ref profileCancelled, 1);
                        return true;
                    }
                    if (!profiles.TryCancelPreparedCharacterLoad(reason,
                            profilePreparation, profileAttempt) ||
                        !ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                            profileAttempt) ||
                        profiles.PendingCharacterLoadPreparation != null)
                        return false;
                    Volatile.Write(ref profileCancelled, 1);
                    return true;
                case ReleasedNativeFailureStep.ResetSync:
                    if (!loadSync.ResetSyncStateForReleasedNativeFailure(cycle,
                            attempt, cosmetics, IsFailureResetExternalOwnerCurrent))
                        return false;
                    Interlocked.Exchange(ref syncReset, 1);
                    return true;
                case ReleasedNativeFailureStep.ClearMultiplayerSession:
                    if (!LobbyGUI.IsMultiplayerSessionActive) return true;
                    LobbyGUI.ClearMultiplayerSession();
                    return !LobbyGUI.IsMultiplayerSessionActive;
                case ReleasedNativeFailureStep.DisableOnlineCoop:
                    online?.DisableOnlineCoop();
                    return online == null || !online.IsOnlineCoopEnabled;
                case ReleasedNativeFailureStep.LeaveLobby:
                    if (Volatile.Read(ref cleanupRetirementArmed) != 0 ||
                        !IsOwnedActiveSnapshotCurrent() ||
                        !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                        !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                        !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != LobbyId)
                        return false;
                    cleanupAttemptGeneration =
                        transport.CurrentWorldEntryAttemptGeneration;
                    Volatile.Write(ref cleanupRetirementArmed, 1);
                    if (lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != 0UL)
                        lobby.LeaveLobby("released_world_entry_failed");
                    return !lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == 0UL;
                case ReleasedNativeFailureStep.StopGame:
                    if (Volatile.Read(ref gameStopped) != 0) return false;
                    if (!IsOwnedActiveSnapshotCurrent()) return false;
                    guiSaveMenu?.StopPlayingGame();
                    Interlocked.Exchange(ref gameStopped, 1);
                    return IsOwnedStoppedWorldCurrent();
                case ReleasedNativeFailureStep.HideLoading:
                    LoadingGUI.HideImmediate();
                    return true;
                case ReleasedNativeFailureStep.HideBackground:
                    LoadingGUI.ShowBlackBackground(false, false);
                    return true;
                case ReleasedNativeFailureStep.ResumeTime:
                    environment?.EnableTime(true);
                    return true;
                case ReleasedNativeFailureStep.FinishCosmetics:
                    cosmetics?.CompleteLoadingSynchronization();
                    return true;
                case ReleasedNativeFailureStep.ReleasePresentation:
                    loadSync.ReleaseNativeBootstrapFailurePresentation();
                    return true;
                case ReleasedNativeFailureStep.OpenMainMenu:
                    mainMenu?.Open(true);
                    return true;
                case ReleasedNativeFailureStep.ShowFailure:
                    dialog?.OpenOK("Could not start the shared game. " + reason);
                    return true;
                default:
                    return false;
            }
        }

        void IReleasedNativeWorldEntryFailureOwner.Finish()
        {
            NativeCampaignBootstrapCoordinator.RetireReleasedHostWorld(this);
        }

        private readonly LoadingGUI loadingGui;

        /// <summary>
        /// The host is loading exactly this released world: the same game
        /// root, the released save, and the materialized released slot.
        /// </summary>
        internal bool IsReleasedLoad(MainGame game, GameSave save) =>
            game != null && save != null && releasedGame != null &&
            ReferenceEquals(game, releasedGame) && ReferenceEquals(MainGame.me, game) &&
            ReferenceEquals(game.save, save) && ReferenceEquals(save, releasedSave) &&
            ReferenceEquals(game.save_slot, releasedSlot) && IsCurrent();

        /// <summary>
        /// One-shot explicit fresh-character admission for the host's own
        /// character in its exact released world.
        /// </summary>
        internal bool TryClaimCharacterAdmission(MainGame game, GameSave save) =>
            IsReleasedLoad(game, save) &&
            Interlocked.CompareExchange(ref characterAdmissionClaimed, 1, 0) == 0 &&
            IsReleasedLoad(game, save);

        internal bool IsCharacterAdmissionCurrent(MainGame game, GameSave save) =>
            Volatile.Read(ref characterAdmissionClaimed) == 1 && IsReleasedLoad(game, save);

        /// <summary>
        /// Binds the exact local Item only after JoinerProfileManager's trusted
        /// fresh-install path returned success. The callback is the install's
        /// captured currentness closure, so this method cannot turn the earlier
        /// one-shot admission claim into install success by itself.
        /// </summary>
        internal bool TryBindSuccessfulFreshCharacterInstall(MainGame game,
            GameSave save, Item item, GameRes parameters,
            Func<bool> exactInstallCurrent)
        {
            if (game == null || save == null || item == null ||
                parameters == null || exactInstallCurrent == null ||
                !exactInstallCurrent() ||
                !IsCharacterAdmissionCurrent(game, save) ||
                !IsPublishedReleasedHostWorld(this) ||
                !ReferenceEquals(game.save_slot, releasedSlot) ||
                !ReferenceEquals(releasedSlot?.linked_save, releasedSave) ||
                !ReferenceEquals(item.GetParams(), parameters) ||
                !exactInstallCurrent() ||
                !IsCharacterAdmissionCurrent(game, save) ||
                !IsPublishedReleasedHostWorld(this))
                return false;

            var candidate = new FreshCharacterInstallAdmission(this, game,
                save, releasedSlot, item, parameters);
            FreshCharacterInstallAdmission existing =
                Interlocked.CompareExchange(ref freshCharacterInstallAdmission,
                    candidate, null);
            if (existing != null &&
                (!ReferenceEquals(existing.Owner, this) ||
                 !ReferenceEquals(existing.Game, game) ||
                 !ReferenceEquals(existing.Save, save) ||
                 !ReferenceEquals(existing.Slot, releasedSlot) ||
                 !ReferenceEquals(existing.PlayerItem, item) ||
                 !ReferenceEquals(existing.PlayerParameters, parameters)))
                return false;

            return exactInstallCurrent() &&
                IsCharacterAdmissionCurrent(game, save) &&
                IsPublishedReleasedHostWorld(this) &&
                ReferenceEquals(freshCharacterInstallAdmission,
                    existing ?? candidate);
        }

        /// <summary>
        /// Checks the already-bound released world and successful fresh
        /// character install against the exact player spawned from that Item.
        /// The root proof must have been bound before this check; it never
        /// lazily captures or adopts replacement roots.
        /// </summary>
        internal bool IsFreshCharacterInstallPresentationCurrent(
            object opaqueAdmission,
            IWorldGenerationNativeRootProof expectedRoots,
            PlayerComponent expectedPlayer, object expectedPlayerCharacter,
            bool expectedGameStarted, bool inspectNativeItem)
        {
            if (!(opaqueAdmission is FreshCharacterInstallAdmission admission) ||
                expectedRoots == null || expectedPlayer == null ||
                expectedPlayerCharacter == null ||
                !ReferenceEquals(admission.Owner, this) ||
                !ReferenceEquals(freshCharacterInstallAdmission, admission) ||
                Volatile.Read(ref characterAdmissionClaimed) != 1 ||
                Volatile.Read(ref retired) != 0 ||
                !IsPublishedReleasedHostWorld(this) ||
                !ReferenceEquals(activatedRoots, expectedRoots) ||
                !ReferenceEquals(activatedTargets?.Game, admission.Game) ||
                !ReferenceEquals(activatedTargets?.Save, admission.Save) ||
                !ReferenceEquals(activatedTargets?.Slot, admission.Slot) ||
                !ReferenceEquals(admission.Game, releasedGame) ||
                !ReferenceEquals(admission.Save, releasedSave) ||
                !ReferenceEquals(admission.Slot, releasedSlot) ||
                !ReferenceEquals(MainGame.me, admission.Game) ||
                !ReferenceEquals(admission.Game.save, admission.Save) ||
                !ReferenceEquals(admission.Game.save_slot, admission.Slot) ||
                !ReferenceEquals(admission.Slot.linked_save, admission.Save) ||
                !ReferenceEquals(admission.Game.player, expectedPlayer.wgo) ||
                !ReferenceEquals(expectedPlayer.wgo?.components?.character?.player,
                    expectedPlayer) ||
                !ReferenceEquals(admission.Game.player_char,
                    expectedPlayerCharacter) ||
                !ReferenceEquals(expectedPlayer.wgo?.data,
                    admission.PlayerItem) ||
                MainGame.game_started != expectedGameStarted ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                !ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) ||
                !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, attempt) ||
                !attempt.MatchesSession(session) ||
                !IsActivatedRootsPassivelyCurrent(expectedRoots,
                    Volatile.Read(ref activatedTargets)))
                return false;

            try
            {
                if (inspectNativeItem &&
                    (!ReferenceEquals(admission.Save.GetSavedPlayerInventory(),
                         admission.PlayerItem) ||
                     !ReferenceEquals(admission.PlayerItem.GetParams(),
                         admission.PlayerParameters)))
                    return false;
            }
            catch (Exception) { return false; }

            if (!IsPassivelyCurrent()) return false;

            // IsPassivelyCurrent can enter profile and root-proof callbacks.
            // Re-close every captured identity after it, including
            // player_char independently of MainGame.player and the spawned
            // PlayerComponent. This check is intentionally passive so a
            // reentrant successor cannot be adopted during the final fence.
            return IsFreshCharacterInstallPresentationIdentityCurrent(
                admission, expectedRoots, expectedPlayer,
                expectedPlayerCharacter, loadSync, cycle, attempt,
                expectedGameStarted);
        }

        internal bool TryCaptureFreshCharacterInstallForPresentation(
            GameLoadSync expectedSync, object expectedCycle,
            WorldEntryLoadAttempt expectedAttempt,
            ActorOperationSessionBinding expectedSession,
            out object admission, out IWorldGenerationNativeRootProof roots,
            out PlayerComponent player, out object playerCharacter)
        {
            admission = null;
            roots = null;
            player = null;
            playerCharacter = null;
            FreshCharacterInstallAdmission capturedAdmission =
                Volatile.Read(ref freshCharacterInstallAdmission);
            IWorldGenerationNativeRootProof capturedRoots =
                Volatile.Read(ref activatedRoots);
            MainGame game = releasedGame;
            PlayerComponent capturedPlayer =
                game?.player?.components?.character?.player;
            object capturedPlayerCharacter = game?.player_char;
            if (expectedSync == null || expectedCycle == null ||
                expectedAttempt == null || expectedSession == null ||
                capturedAdmission == null || capturedRoots == null || attempt == null ||
                !attempt.IsNewGame ||
                !ReferenceEquals(capturedAdmission.Owner, this) ||
                !ReferenceEquals(capturedAdmission.Game, game) ||
                !ReferenceEquals(capturedAdmission.Save, releasedSave) ||
                !ReferenceEquals(capturedAdmission.Slot, releasedSlot) ||
                !ReferenceEquals(GameLoadSync.Instance, expectedSync) ||
                !ReferenceEquals(expectedSync.CurrentWorldEntryCycle,
                    expectedCycle) ||
                !ReferenceEquals(expectedSync.CurrentWorldEntryAttempt,
                    expectedAttempt) ||
                !ReferenceEquals(loadSync, expectedSync) ||
                !ReferenceEquals(cycle, expectedCycle) ||
                !ReferenceEquals(attempt, expectedAttempt) ||
                !ReferenceEquals(session, expectedSession) ||
                expectedSession.Role != ActorOperationSessionRole.Host ||
                expectedSession.LocalActorSteamId == 0UL ||
                expectedSession.LocalActorSteamId != expectedSession.HostSteamId ||
                !expectedAttempt.MatchesSession(expectedSession) ||
                !MatchesServeScope(transport, expectedSession, expectedAttempt) ||
                !IsPublishedReleasedHostWorld(this) ||
                !IsReleaseOwnerPassivelyCurrent() ||
                !ReferenceEquals(Volatile.Read(ref activatedRoots), capturedRoots) ||
                capturedPlayer == null || capturedPlayerCharacter == null ||
                !IsFreshCharacterInstallPresentationCurrent(
                    capturedAdmission, capturedRoots, capturedPlayer,
                    capturedPlayerCharacter, expectedGameStarted: false,
                    inspectNativeItem: true))
                return false;

            admission = capturedAdmission;
            roots = capturedRoots;
            player = capturedPlayer;
            playerCharacter = capturedPlayerCharacter;
            // IsPassivelyCurrent can query/bind the active root proof. Close
            // every captured character and world identity after that
            // callback-capable query, including player_char independently of
            // MainGame.player and PlayerComponent.wgo.
            return IsPassivelyCurrent() &&
                IsFreshCharacterInstallPresentationIdentityCurrent(
                    capturedAdmission, capturedRoots, capturedPlayer,
                    capturedPlayerCharacter, expectedSync, expectedCycle,
                    expectedAttempt, expectedGameStarted: false);
        }

        private bool IsFreshCharacterInstallPresentationIdentityCurrent(
            FreshCharacterInstallAdmission admission,
            IWorldGenerationNativeRootProof roots, PlayerComponent player,
            object playerCharacter, GameLoadSync expectedSync,
            object expectedCycle, WorldEntryLoadAttempt expectedAttempt,
            bool expectedGameStarted)
        {
            ActivatedTargets targets = Volatile.Read(ref activatedTargets);
            return admission != null && roots != null && player != null &&
                playerCharacter != null && expectedSync != null &&
                expectedCycle != null && expectedAttempt != null &&
                ReferenceEquals(freshCharacterInstallAdmission, admission) &&
                Volatile.Read(ref characterAdmissionClaimed) == 1 &&
                Volatile.Read(ref retired) == 0 &&
                IsPublishedReleasedHostWorld(this) &&
                ReferenceEquals(activatedRoots, roots) && targets != null &&
                ReferenceEquals(targets, Volatile.Read(ref activatedTargets)) &&
                ReferenceEquals(targets.Game, releasedGame) &&
                ReferenceEquals(targets.Save, releasedSave) &&
                ReferenceEquals(targets.Slot, releasedSlot) &&
                ReferenceEquals(targets.WorldRoot, releasedWorldRoot) &&
                ReferenceEquals(admission.Owner, this) &&
                ReferenceEquals(admission.Game, releasedGame) &&
                ReferenceEquals(admission.Save, releasedSave) &&
                ReferenceEquals(admission.Slot, releasedSlot) &&
                ReferenceEquals(MainGame.me, releasedGame) &&
                ReferenceEquals(releasedGame.save, releasedSave) &&
                ReferenceEquals(releasedGame.save_slot, releasedSlot) &&
                ReferenceEquals(releasedSlot.linked_save, releasedSave) &&
                ReferenceEquals(releasedGame.player, player.wgo) &&
                ReferenceEquals(player.wgo?.components?.character?.player,
                    player) &&
                ReferenceEquals(releasedGame.player_char, playerCharacter) &&
                ReferenceEquals(player.wgo?.data, admission.PlayerItem) &&
                MainGame.game_started == expectedGameStarted &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(loadSync, expectedSync) &&
                ReferenceEquals(loadSync.CurrentWorldEntryCycle, expectedCycle) &&
                ReferenceEquals(loadSync.CurrentWorldEntryAttempt,
                    expectedAttempt) &&
                ReferenceEquals(expectedAttempt, attempt) &&
                expectedAttempt.IsNewGame &&
                expectedAttempt.MatchesSession(session);
        }
    }

    internal static partial class NativeCampaignBootstrapCoordinator
    {
        /// <summary>
        /// Product hook (NativeCampaignBootstrapCoordinator.ReleasedSlotCampaignLink.cs):
        /// links the released world's save slot to the new campaign's first save, so the
        /// host's campaign saves, records and custody find the campaign in the first session.
        /// </summary>
        static partial void LinkReleasedSlotToCampaign(SaveSlotData slot,
            CheckpointNativeMaterializationReadReceipt materialized);

        private sealed class ReleasedNativeFailureRoutingTombstone
        {
            internal readonly GameLoadSync Sync;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Cycle;

            internal ReleasedNativeFailureRoutingTombstone(GameLoadSync sync,
                WorldEntryLoadAttempt attempt, object cycle)
            {
                Sync = sync;
                Attempt = attempt;
                Cycle = cycle;
            }

            internal bool Matches(GameLoadSync sync,
                WorldEntryLoadAttempt attempt, object cycle) =>
                ReferenceEquals(Sync, sync) &&
                ReferenceEquals(Attempt, attempt) &&
                ReferenceEquals(Cycle, cycle);
        }

        private static NativeBootstrapReleasedHostWorld releasedHostWorld;
        private static ReleasedNativeFailureRoutingTombstone
            releasedNativeFailureRoutingTombstone;

        /// <summary>The released host world of the current session, if any.</summary>
        internal static NativeBootstrapReleasedHostWorld CurrentReleasedHostWorld
        {
            get
            {
                NativeBootstrapReleasedHostWorld record;
                lock (Gate) record = releasedHostWorld;
                return record != null && record.IsCurrent() ? record : null;
            }
        }

        internal static NativeBootstrapReleasedHostWorld PublishedReleasedHostWorld
        {
            get { lock (Gate) return releasedHostWorld; }
        }

        internal static bool IsPublishedReleasedHostWorld(
            NativeBootstrapReleasedHostWorld expected)
        {
            lock (Gate) return ReferenceEquals(releasedHostWorld, expected);
        }

        internal static bool IsReleasedHostWorldSlotEmpty()
        {
            lock (Gate) return releasedHostWorld == null;
        }

        internal static void PreserveReleasedFailureRoutingTombstone(
            NativeBootstrapReleasedHostWorld expected, GameLoadSync sync,
            WorldEntryLoadAttempt attempt, object cycle)
        {
            if (expected == null || sync == null || attempt == null || cycle == null ||
                !sync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    ReleasedNativeFailureStage.FailureLatched)) return;
            lock (Gate)
            {
                if (ReferenceEquals(releasedHostWorld, expected))
                    releasedNativeFailureRoutingTombstone =
                        new ReleasedNativeFailureRoutingTombstone(sync, attempt, cycle);
            }
        }

        internal static bool MatchesReleasedFailureRoutingTombstone(
            GameLoadSync sync, WorldEntryLoadAttempt attempt, object cycle)
        {
            lock (Gate)
                return releasedNativeFailureRoutingTombstone?.Matches(sync,
                    attempt, cycle) == true;
        }

        /// <summary>
        /// Session teardown drops the released record. Its own fence already
        /// refuses a changed session; this only releases the reference.
        /// </summary>
        internal static void RetireReleasedHostWorld(ActorOperationSessionBinding session)
        {
            NativeBootstrapReleasedHostWorld retiring;
            lock (Gate)
            {
                retiring = releasedHostWorld;
                if (retiring == null ||
                    (session != null && !ReferenceEquals(retiring.Session, session)))
                    return;
            }

            // This preserves routing for an already-latched failure only; it
            // never authorizes cleanup after the released owner is retired.
            retiring.PreserveLatchedFailureRoutingTombstone();
            lock (Gate)
            {
                if (!ReferenceEquals(releasedHostWorld, retiring) ||
                    (session != null && !ReferenceEquals(retiring.Session, session)))
                    return;
                retiring.Retire();
                releasedHostWorld = null;
            }
        }

        internal static void RetireReleasedHostWorld(
            NativeBootstrapReleasedHostWorld expected)
        {
            if (expected == null) return;
            expected.PreserveLatchedFailureRoutingTombstone();
            lock (Gate)
            {
                if (!ReferenceEquals(releasedHostWorld, expected)) return;
                releasedHostWorld.Retire();
                releasedHostWorld = null;
            }
        }

        internal static bool TryClaimReleasedHostCharacterLoad(MainGame game, GameSave save)
        {
            NativeBootstrapReleasedHostWorld record = CurrentReleasedHostWorld;
            return record != null && record.TryClaimCharacterAdmission(game, save);
        }

        internal static bool IsReleasedHostCharacterLoadCurrent(MainGame game, GameSave save)
        {
            NativeBootstrapReleasedHostWorld record = CurrentReleasedHostWorld;
            return record != null && record.IsCharacterAdmissionCurrent(game, save);
        }

        private static void PublishReleasedHostWorld(NativeBootstrapReleasedHostWorld record)
        {
            lock (Gate)
            {
                releasedHostWorld?.PreserveLatchedFailureRoutingTombstone();
                releasedHostWorld?.Retire();
                releasedHostWorld = record;
            }
        }

        internal sealed partial class Attempt
        {
            /// <summary>
            /// Bound on a failed released world entry whose completion threw
            /// after activation: tear down rather than wait indefinitely for a
            /// native intro that may never arrive.
            /// </summary>
            internal const float ReleasedWorldEntryFailureWatchdogSeconds = 30f;

            private int nativeH2ReleaseScheduled;
            private int nativeH2ReleaseTerminal;
            private CheckpointNativeMaterializationReadReceipt nativeH2Materialization;
            private SaveSlotData nativeH2ReleaseSlot;
            private SteamIdCharacterHandle freshProfileReleaseHandle;
            private CharacterHandleContinuation freshProfileReleaseContinuation;
            private ulong freshProfileReleaseRegistryGeneration;

            partial void PreserveNativeBootstrapReleaseAdmission(
                SteamIdCharacterHandle handle,
                CharacterHandleContinuation continuation,
                ulong registryGeneration)
            {
                freshProfileReleaseHandle = handle;
                freshProfileReleaseContinuation = continuation;
                freshProfileReleaseRegistryGeneration = registryGeneration;
            }

            /// <summary>True once this Attempt reached its released terminal.</summary>
            internal bool IsNativeBootstrapReleased =>
                Volatile.Read(ref nativeH2ReleaseTerminal) == 1;
            internal CheckpointNativeMaterializationReadReceipt NativeBootstrapH2Materialization =>
                nativeH2Materialization;
            internal SaveSlotData NativeBootstrapReleaseSlot => nativeH2ReleaseSlot;

            partial void AfterNativeBootstrapH2Published(ref bool continued)
            {
                continued = TryBeginNativeBootstrapRelease();
                ReportLoadFenceCountersAt("after H2");
            }

            /// <summary>
            /// The frequent release owner for storage callbacks: the session-
            /// level post-commit fence, the captured H1 identity (frozen native
            /// roots), the untouched native boundary, the account save folder,
            /// the load owner, and the exact world-entry attempt. Like the H1
            /// and H2 storage fences it skips the costly serializer-probe
            /// proof, which <see cref="IsNativeBootstrapReleaseCurrent"/> adds
            /// at every release boundary.
            /// </summary>
            private bool IsNativeBootstrapReleaseOwnerCurrent()
            {
                try
                {
                    return Volatile.Read(ref nativeH2ReleaseTerminal) == 0 &&
                        IsNativeBootstrapH2PostCommitCurrent() &&
                        Volatile.Read(ref nativeH2IdentityCaptured) != 0 &&
                        nativeH2Identity.IsCurrentIdentity(this) &&
                        IsNativeBoundaryPassiveCurrent &&
                        NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes &&
                        string.Equals(PlatformSpecific.GetSaveFolder(), saveFolder,
                            StringComparison.Ordinal) &&
                        ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                        transport.IsCurrentWorldEntryAttempt(loadAttempt) &&
                        loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) &&
                        IsNativeBootstrapH2PostCommitCurrent();
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// The full release owner for boundaries: the frequent owner plus
            /// the full post-commit proof with the serializer-probe check.
            /// </summary>
            private bool IsNativeBootstrapReleaseCurrent()
            {
                try
                {
                    return IsNativeBootstrapReleaseOwnerCurrent() &&
                        IsNativeBootstrapH2PostCommitFullyCurrent() &&
                        IsNativeBootstrapReleaseOwnerCurrent();
                }
                catch (Exception) { return false; }
            }

            // The H2 slot is refreshed, so the sealed intent has no further
            // recovery work. A failure leaves storage bookkeeping for startup;
            // it never invalidates the committed H2 or the refreshed slot.
            private void CompleteH2MaterializationIntent(
                CampaignRevisionReference committed)
            {
                CheckpointNativeMaterializationIntentOwner owner = nativeH2IntentOwner;
                CheckpointPublicationReservation reservation = nativeH2Reservation;
                if (owner == null || committed == null || reservation == null) return;
                try
                {
                    if (!owner.TryComplete(committed, reservation.OperationId,
                            out string intentRefusal))
                        LogReleaseProblem("the H2 native-slot recovery intent could not be " +
                            "cleared: " + (string.IsNullOrEmpty(intentRefusal)
                                ? "unknown" : intentRefusal));
                }
                catch (Exception exception)
                {
                    LogReleaseProblem("the H2 native-slot recovery intent could not be " +
                        "cleared: " + exception.GetType().Name);
                }
            }

            /// <summary>
            /// Runs once after H2 is published and selected: materializes the
            /// exact selected H2 into this campaign's managed native slot and
            /// schedules native startup on its own one-shot timer, outside the
            /// H1 hook and the enrollment pump, as vanilla runs its SaveGame
            /// completion from a timer. Any refusal here happens before a
            /// single native effect and is reported as an ordinary failure.
            /// </summary>
            private bool TryBeginNativeBootstrapRelease()
            {
                if (Interlocked.CompareExchange(ref nativeH2ReleaseScheduled, 1, 0) != 0)
                    return Fail("the native bootstrap release was scheduled more than once");
                NativeBootstrapH1Namespace ns = nativeH1Namespace;
                NativeBootstrapH2PublicationReceipt receipt = nativeH2Receipt;
                ActiveCampaignSelectionRecord selection = nativeH2Selection;
                CampaignRevisionReference committed =
                    Volatile.Read(ref nativeH2CommittedReference);
                if (!IsNativeBootstrapH2Published || ns == null || receipt == null ||
                    selection == null || committed == null ||
                    !receipt.Reference.Equals(committed) || newSave == null ||
                    string.IsNullOrEmpty(saveFolder) || !IsNativeBootstrapReleaseCurrent())
                    return Fail("the published H2 was not ready for native release");

                CheckpointNativeMaterializationReadReceipt materialized;
                string refusal;
                bool materializedForRelease;
                using (NativeSaveStepTimer.Start("H2 materialize selected campaign", "Finishing The World Setup"))
                {
                    materializedForRelease =
                        NativeBootstrapH2Publication.TryMaterializeSelectedCampaign(ns, receipt,
                            selection, saveFolder,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                            IsNativeBootstrapReleaseOwnerCurrent,
                            out materialized, out refusal) && materialized != null &&
                        IsNativeBootstrapReleaseCurrent();
                }
                if (!materializedForRelease)
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the published H2 could not be materialized for native release"
                        : refusal);
                CompleteH2MaterializationIntent(committed);

                SaveSlotData slot;
                try
                {
                    slot = new SaveSlotData
                    {
                        filename_no_extension = materialized.Basename,
                        stats = materialized.NativeStats,
                        real_time = materialized.NativeRealTime,
                        game_time = materialized.NativeGameTime,
                        version = materialized.NativeVersion,
                        linked_save = newSave
                    };
                }
                catch (Exception exception)
                {
                    return Fail("the materialized release slot could not be constructed: " +
                        exception.GetType().Name);
                }
                if (ReferenceEquals(slot, priorSlot) ||
                    !materialized.MatchesNativeMetadata(slot.stats, slot.real_time,
                        slot.game_time, slot.version,
                        NativeBootstrapNativeInfoFormat2.InfoFormatVersion))
                    return Fail("the materialized release slot did not match its exact native metadata");

                nativeH2Materialization = materialized;
                nativeH2ReleaseSlot = slot;
                try
                {
                    if (GJTimer.AddTimer(0f, ReleaseNativeBootstrapWorld) == null)
                        return Fail("the native release timer could not be scheduled");
                }
                catch (Exception exception)
                {
                    return Fail("the native release could not be scheduled: " +
                        exception.GetType().Name);
                }
                return true;
            }

            /// <summary>
            /// The one-shot release timer. Every check runs before the success
            /// terminal; after it the Attempt is retired as released (never
            /// through failure cleanup) and the exact held native completion
            /// runs as vanilla: player cleared, first-intro flag set, then the
            /// SaveGame success callback with the materialized slot.
            /// </summary>
            private void ReleaseNativeBootstrapWorld()
            {
                if (Volatile.Read(ref retired) != 0) return;
                SaveSlotData slot = nativeH2ReleaseSlot;
                CheckpointNativeMaterializationReadReceipt materialized =
                    nativeH2Materialization;
                NativePayloadOwner owner = nativePayloadOwner;
                MainGame target = game;
                if (slot == null || materialized == null || owner == null ||
                    target == null || !IsNativeBootstrapReleaseCurrent() ||
                    !materialized.IsCurrent() || !IsNativeCallbackGraphCurrent(out _) ||
                    !IsNativeBootstrapReleaseCurrent())
                {
                    Fail("the native release owner or materialized slot changed before native startup");
                    return;
                }
                // Callback-free prechecks for what the native continuation and
                // the game-start prefixes will require. Refusing here is still
                // an ordinary pre-release failure with full cleanup.
                string routeError = null;
                if (!transport.IsWorldGenerationStagedFor(loadAttempt, session) ||
                    !CampaignSaveManifestPatches.CanUseSave(newSave) ||
                    profiles == null ||
                    !profiles.CanAdmitReleasedNativeBootstrapHostLoad(newSave, out routeError) ||
                    !IsNativeBootstrapReleaseCurrent())
                {
                    Fail("the released host world could not pass its startup preconditions" +
                        (string.IsNullOrEmpty(routeError) ? string.Empty : ": " + routeError));
                    return;
                }
                if (!owner.TryClaimHeldNativeCompletion(
                        out PlatformSpecific.OnSaveCompleteDelegate completion,
                        out string claimError) || completion == null ||
                    !IsNativeBootstrapReleaseCurrent())
                {
                    Fail("the exact held native completion could not be released: " +
                        claimError);
                    return;
                }
                if (!CompleteNativeBootstrapRelease(materialized,
                        out NativeBootstrapReleasedHostWorld releasedWorld))
                {
                    // H2 is already durable. A refused callback-bearing
                    // handoff or disposal abandons only this native release;
                    // it must not route through ordinary bootstrap failure
                    // cleanup or consume successor roots.
                    LogReleaseProblem("the native bootstrap release was abandoned before native completion");
                    return;
                }

                // Past the terminal the Attempt is retired as released; the
                // native completion runs outside bootstrap custody, exactly as
                // the original action would have run it.
                GameLoadSync releasedLoadSync = loadSync;
                WorldEntryLoadAttempt releasedAttempt = loadAttempt;
                object releasedCycle = cycle;
                if (releasedWorld == null ||
                    !releasedWorld.IsReleaseOwnerCurrent() ||
                    !releasedWorld.IsReleaseOwnerPassivelyCurrent())
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                target.player = null;
                if (!releasedWorld.MarkReleasedPlayerCleared())
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                if (!releasedWorld.IsReleaseOwnerCurrent() ||
                    !releasedWorld.IsReleaseOwnerPassivelyCurrent())
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                Intro.need_show_first_intro = true;
                if (!releasedWorld.IsReleaseOwnerCurrent() ||
                    !releasedWorld.IsReleaseOwnerPassivelyCurrent())
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                if (!releasedWorld.IsReleaseOwnerCurrent() ||
                    !releasedWorld.IsReleaseOwnerPassivelyCurrent())
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                Exception completionFailure = null;
                try { completion(slot); }
                catch (Exception exception) { completionFailure = exception; }

                IWorldGenerationNativeRootProof activatedRoots = null;
                bool generationActive = transport.TryCaptureActiveWorldGenerationRoots(
                    session, releasedAttempt.WorldGenerationId, releasedAttempt,
                    out activatedRoots) &&
                    releasedWorld.TryBindActivatedRoots(activatedRoots);

                if (!generationActive)
                {
                    bool expectedReleaseSlot = ReferenceEquals(target.save_slot, slot);
                    bool scopedPreActivationFailure = expectedReleaseSlot &&
                        releasedWorld.TryBeginPreActivationFailureCleanup();
                    bool untouchedPreReleaseFailure = !expectedReleaseSlot &&
                        releasedWorld.IsCurrent() &&
                        releasedWorld.IsPassivelyCurrent();
                    if (scopedPreActivationFailure || untouchedPreReleaseFailure)
                    {
                        string reason = completionFailure != null
                            ? "the released native completion threw before world activation: " +
                                completionFailure.GetType().Name
                            : "the released native completion did not activate its world generation";
                        LogReleaseProblem(reason);
                        releasedLoadSync.AbortReleasedNativeWorldEntry(
                            releasedAttempt, releasedCycle, reason, releasedWorld,
                            activatedRoots);
                        return;
                    }

                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }

                bool releasedOwnerCurrent = releasedWorld.IsCurrent();
                bool releasedOwnerPassive = releasedWorld.IsPassivelyCurrent();
                if (!releasedOwnerCurrent || !releasedOwnerPassive)
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                if (!ReferenceEquals(target.save_slot, slot))
                {
                    AbandonPublishedReleasedWorld(releasedWorld);
                    return;
                }
                // The released world runs on the new campaign's first save. A loaded campaign
                // save gets its link in the save menu; this slot never passed through it.
                if (completionFailure == null)
                    LinkReleasedSlotToCampaign(slot, materialized);
                if (completionFailure != null)
                {
                    // The continuation already failed world entry after
                    // activation; bound the wait for its deferred teardown.
                    string reason = "the released native completion threw after world activation: " +
                        completionFailure.GetType().Name;
                    LogReleaseProblem(reason);
                    try
                    {
                        GJTimer.AddTimer(ReleasedWorldEntryFailureWatchdogSeconds, () =>
                            releasedLoadSync.AbortReleasedNativeWorldEntry(releasedAttempt,
                                releasedCycle, reason, releasedWorld, activatedRoots));
                    }
                    catch (Exception)
                    {
                        releasedLoadSync.AbortReleasedNativeWorldEntry(releasedAttempt,
                            releasedCycle, reason, releasedWorld, activatedRoots);
                    }
                }
            }

            private void AbandonPublishedReleasedWorld(
                NativeBootstrapReleasedHostWorld releasedWorld)
            {
                if (releasedWorld != null)
                {
                    NativeCampaignBootstrapCoordinator
                        .PreserveReleasedFailureRoutingTombstone(releasedWorld,
                            loadSync, loadAttempt, cycle);
                    RetireReleasedHostWorld(releasedWorld);
                }
                LogReleaseProblem("the released native world owner changed before its completion could run");
            }

            /// <summary>
            /// The success terminal. It hands the published enrollment to the
            /// session-scoped released record, retires this Attempt without a
            /// failure reason or failure cleanup, disposes its native custody,
            /// and publishes the released record. A later Fail is inert.
            /// </summary>
            private bool CompleteNativeBootstrapRelease(
                CheckpointNativeMaterializationReadReceipt materialized,
                out NativeBootstrapReleasedHostWorld publishedRecord)
            {
                publishedRecord = null;
                NativeBootstrapH1Namespace ns = nativeH1Namespace;
                NativeBootstrapH1PublicationReceipt h1 = nativeH1Receipt;
                CampaignRevisionReference committed =
                    Volatile.Read(ref nativeH2CommittedReference);
                ActiveCampaignSelectionRecord selection = nativeH2Selection;
                if (ns == null || h1 == null || committed == null || selection == null ||
                    Interlocked.CompareExchange(ref nativeH2ReleaseTerminal, 1, 0) != 0)
                    return false;

                var record = new NativeBootstrapReleasedHostWorld(transport, lobby,
                    session, lobbyId, ns, h1.Reference, committed, selection, materialized,
                    game, newSave, nativeH2ReleaseSlot, priorSlot, loadSync, cycle,
                    loadAttempt, world, worldRoot, player, playerCharacter,
                    gui, guiSaveMenu, mainMenu, dialog, lobbyGui, profiles,
                    profileAttempt, profilePreparation, online, cosmetics,
                    environment, freshProfileReleaseHandle,
                    freshProfileReleaseContinuation,
                    freshProfileReleaseRegistryGeneration);
                NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment =
                    Interlocked.Exchange(ref nativeH2Enrollment, null);
                bool handoffAccepted = enrollment == null ||
                    NativeBootstrapEnrollmentCoordinator.TryHandOffPublishedHostOwner(
                        enrollment, IsNativeBootstrapH2PostCommitCurrent,
                        record.IsCurrent);
                bool postCommitCurrent = IsNativeBootstrapH2PostCommitCurrent();
                bool recordCurrent = record.IsReleaseOwnerCurrent();
                bool recordPassive = record.IsReleaseOwnerPassivelyCurrent();
                if (!handoffAccepted || !postCommitCurrent || !recordCurrent ||
                    !recordPassive)
                {
                    AbandonNativeBootstrapRelease(record);
                    return false;
                }

                try { DisposeNativeBootstrapH1AttemptResources(); }
                catch (Exception) { }
                bool currentAfterDisposal = record.IsReleaseOwnerCurrent();
                bool passiveAfterDisposal = record.IsReleaseOwnerPassivelyCurrent();
                if (!currentAfterDisposal || !passiveAfterDisposal)
                {
                    AbandonNativeBootstrapRelease(record);
                    return false;
                }

                Interlocked.Exchange(ref retired, 1);
                ClearNativePayloadCapture();
                RetireExact(this);
                PublishReleasedHostWorld(record);
                publishedRecord = record;
                return true;
            }

            private void AbandonNativeBootstrapRelease(
                NativeBootstrapReleasedHostWorld record)
            {
                Interlocked.Exchange(ref nativeH2ReleaseTerminal, 2);
                if (record != null) record.Retire();
                try { DisposeNativeBootstrapH1AttemptResources(); }
                catch (Exception) { }
                Interlocked.Exchange(ref retired, 1);
                ClearNativePayloadCapture();
                RetireExact(this);
                LogReleaseProblem("durable H2 was retained, but the native release owner changed");
            }

            private static void LogReleaseProblem(string message)
            {
                try { CoopMod.Logger.LogWarning("[NativeBootstrap] " + message); }
                catch (Exception) { }
            }
        }
    }

    public partial class GameLoadSync
    {
        partial void TryHandleReleasedNativeWorldEntryFailure(string reason,
            object cycle, WorldEntryLoadAttempt attempt, ref bool ownerMatched)
        {
            NativeBootstrapReleasedHostWorld record =
                NativeCampaignBootstrapCoordinator.PublishedReleasedHostWorld;
            if (record == null || !record.MatchesFailureScope(this, attempt, cycle))
            {
                if (NativeCampaignBootstrapCoordinator
                        .MatchesReleasedFailureRoutingTombstone(this, attempt, cycle))
                    ownerMatched = true;
                return;
            }

            // This identity match owns the refusal even when a later callback
            // already replaced the session or native roots. In that case the
            // exact scoped runner safely refuses; never fall back to global
            // teardown that could destroy the successor.
            ownerMatched = true;
            AbortReleasedNativeWorldEntry(attempt, cycle, reason, record,
                record.ActivatedRoots);
        }
    }
}
