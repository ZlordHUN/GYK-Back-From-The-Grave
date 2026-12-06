using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Patches
{
    public partial class SaveSlotsMenuPatches
    {
        private static object currentCharacterSpawnAttempt;

        // A rejected load may finish its own teardown after clearing its profile
        // and ending its admission. Neither event permits cleanup of a NEW load.
        private sealed class RejectedCharacterLoadScope
        {
            private readonly object spawnAttempt;
            private readonly JoinerProfileManager profiles;
            private readonly object characterAttempt;
            private readonly ulong sessionGeneration;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly WorldGameObject player;
            private readonly SteamLobbyManager lobby;
            private readonly ulong lobbyId;
            private readonly bool wasInLobby, wasHost;
            private readonly OnlineCoopManager online;
            private readonly object receivedEntryCleanupOwner;
            private readonly object nativeHostStartupEntryIdentity;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding worldEntrySession;
            private readonly WorldEntryLoadAttempt worldEntryAttempt;
            private readonly GameLoadSync loadSync;
            private readonly object worldEntryCycle;
            private readonly long worldEntryGeneration;
            private bool mayLeaveLobby, teardownStarted;
            private bool abortingReceivedEntryPresentation;
            private bool receivedEntryPresentationAborted;
            private bool receivedEntryLobbyLeft;

            internal RejectedCharacterLoadScope(JoinerProfileManager profiles,
                GameSave save, object receivedEntryCleanupOwner,
                object nativeHostStartupEntryIdentity)
            {
                spawnAttempt = currentCharacterSpawnAttempt = new object();
                this.profiles = profiles;
                this.save = save;
                this.receivedEntryCleanupOwner = receivedEntryCleanupOwner;
                this.nativeHostStartupEntryIdentity =
                    nativeHostStartupEntryIdentity;
                characterAttempt = profiles?.PreparedCharacterLoadAttempt;
                sessionGeneration = SteamIdCharacterResolver.SessionGeneration;
                game = MainGame.me;
                player = game?.player;
                lobby = SteamLobbyManager.Instance;
                lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                wasInLobby = lobby?.IsInLobby == true;
                wasHost = lobby?.IsHost == true;
                online = OnlineCoopManager.Instance;
                if (receivedEntryCleanupOwner != null)
                {
                    transport = SteamP2PManager.Instance;
                    worldEntrySession = transport?.WorldEntryAdmissionSession;
                    worldEntryAttempt = transport?.ActiveWorldEntryAttempt;
                    loadSync = GameLoadSync.Instance;
                    worldEntryCycle = loadSync?.CurrentWorldEntryCycle;
                    worldEntryGeneration = transport?.CurrentWorldEntryAttemptGeneration ?? 0L;
                }
            }

            internal bool IsCurrent()
            {
                if (!ReferenceEquals(currentCharacterSpawnAttempt, spawnAttempt) ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !ReferenceEquals(profiles?.PreparedCharacterLoadAttempt, characterAttempt) ||
                    (profiles != null &&
                     !profiles.IsNativeTypedHostStartupEntryIdentityCurrent(
                         nativeHostStartupEntryIdentity, save)) ||
                    SteamIdCharacterResolver.SessionGeneration != sessionGeneration ||
                    !ReferenceEquals(MainGame.me, game) ||
                    !ReferenceEquals(game?.save, save) ||
                    !ReferenceEquals(game?.player, player) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online)) return false;
                ulong currentLobby = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                bool inLobby = lobby?.IsInLobby == true;
                bool ordinaryRootsCurrent = (currentLobby == lobbyId && inLobby == wasInLobby &&
                        (lobby?.IsHost == true) == wasHost) ||
                    (mayLeaveLobby && currentLobby == 0 && !inLobby);
                return ordinaryRootsCurrent &&
                    (receivedEntryCleanupOwner == null ||
                     IsReceivedEntryCleanupOwnerCurrent());
            }

            private bool IsReceivedEntryCleanupOwnerCurrent()
            {
                if (transport == null || loadSync == null ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(GameLoadSync.Instance, loadSync))
                    return false;

                bool attemptGenerationCurrent =
                    transport.CurrentWorldEntryAttemptGeneration == worldEntryGeneration;
                bool expectedLeaveGeneration = receivedEntryLobbyLeft &&
                    transport.CurrentWorldEntryAttemptGeneration ==
                        NextWorldEntryAttemptGeneration(worldEntryGeneration);
                if (!attemptGenerationCurrent && !expectedLeaveGeneration)
                    return false;

                bool originalOwnerStillCurrent = worldEntrySession != null &&
                    worldEntryAttempt != null && worldEntryCycle != null &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession,
                        worldEntrySession) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt,
                        worldEntryAttempt);
                if (originalOwnerStillCurrent &&
                    SaveTransferManager.IsReceivedNativeEntryCleanupOwnerCurrent(
                        receivedEntryCleanupOwner, save) &&
                    ReferenceEquals(loadSync.CurrentWorldEntryCycle, worldEntryCycle) &&
                    ReferenceEquals(loadSync.CurrentWorldEntryAttempt, worldEntryAttempt))
                    return true;

                bool exactOwnedLeave = receivedEntryLobbyLeft &&
                    expectedLeaveGeneration &&
                    SaveTransferManager.IsReceivedNativeEntryCleanupOwnerIdentityCurrent(
                        receivedEntryCleanupOwner, save) &&
                    transport.WorldEntryAdmissionSession == null &&
                    transport.ActiveWorldEntryAttempt == null &&
                    loadSync.CurrentWorldEntryCycle == null &&
                    loadSync.CurrentWorldEntryAttempt == null &&
                    !loadSync.IsWaitingForSync && lobby?.IsInLobby != true &&
                    (lobby?.CurrentLobbyID.m_SteamID ?? 0UL) == 0UL;
                if (exactOwnedLeave) return true;

                // The scoped presentation abort is the only permitted owner
                // transition to an empty cycle. A successor's attempt/session
                // or any newly created cycle remains outside this scope.
                return (abortingReceivedEntryPresentation ||
                        receivedEntryPresentationAborted) &&
                    originalOwnerStillCurrent &&
                    SaveTransferManager.IsReceivedNativeEntryCleanupOwnerIdentityCurrent(
                        receivedEntryCleanupOwner, save) &&
                    loadSync.CurrentWorldEntryAttempt == null &&
                    loadSync.CurrentWorldEntryCycle == null &&
                    !loadSync.IsWaitingForSync;
            }

            internal void AbortLoadingPresentation()
            {
                if (receivedEntryCleanupOwner == null)
                {
                    GameLoadSync.Instance?.AbortClientLoadPresentation();
                    return;
                }
                if (receivedEntryPresentationAborted || !IsCurrent()) return;
                abortingReceivedEntryPresentation = true;
                try
                {
                    loadSync.AbortClientLoadPresentation(worldEntryAttempt,
                        IsCurrent);
                    receivedEntryPresentationAborted =
                        SaveTransferManager.IsReceivedNativeEntryCleanupOwnerIdentityCurrent(
                            receivedEntryCleanupOwner, save) &&
                        ReferenceEquals(SteamP2PManager.Instance, transport) &&
                        ReferenceEquals(transport.WorldEntryAdmissionSession,
                            worldEntrySession) &&
                        ReferenceEquals(transport.ActiveWorldEntryAttempt,
                            worldEntryAttempt) &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        loadSync.CurrentWorldEntryCycle == null &&
                        loadSync.CurrentWorldEntryAttempt == null &&
                        !loadSync.IsWaitingForSync;
                }
                finally { abortingReceivedEntryPresentation = false; }
            }

            internal bool Step(string step, Action action)
            {
                if (!IsCurrent()) return false;
                TryRejectedLoadStep(step, action);
                return IsCurrent();
            }

            internal bool TryBeginTeardown()
            {
                if (teardownStarted || !IsCurrent()) return false;
                teardownStarted = true;
                return true;
            }

            internal void LeaveLobby()
            {
                mayLeaveLobby = true;
                if (receivedEntryCleanupOwner == null)
                {
                    lobby?.LeaveLobby("character_load_rejected");
                    return;
                }

                lobby?.LeaveLobby("character_load_rejected");
                receivedEntryLobbyLeft =
                    (lobby?.IsInLobby != true) &&
                    (lobby?.CurrentLobbyID.m_SteamID ?? 0UL) == 0UL &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.CurrentWorldEntryAttemptGeneration ==
                        NextWorldEntryAttemptGeneration(worldEntryGeneration) &&
                    transport.WorldEntryAdmissionSession == null &&
                    transport.ActiveWorldEntryAttempt == null &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    loadSync.CurrentWorldEntryCycle == null &&
                    loadSync.CurrentWorldEntryAttempt == null &&
                    !loadSync.IsWaitingForSync;
            }

            private static long NextWorldEntryAttemptGeneration(long generation) =>
                generation == long.MaxValue ? 1 : generation + 1;
        }

        /// <summary>
        /// Installs the verified Steam-ID character before vanilla passes the
        /// downloaded Item to SpawnPlayer. A superseded invocation never spawns
        /// or tears down the replacement character.
        /// </summary>
        [HarmonyPatch("StartPlayingGame")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool StartPlayingGame_Prefix()
        {
            JoinerProfileManager profiles = JoinerProfileManager.Instance;
            GameSave exactSave = MainGame.me?.save;
            // Capture this passive identity before any callback-capable
            // received-entry lookup. Rejected cleanup must not attach to a
            // same-manager host startup entry published by a reentrant call.
            object nativeHostStartupEntryIdentity = profiles?.
                CaptureNativeTypedHostStartupEntryIdentity(exactSave);
            object receivedEntryCleanupOwner =
                SaveTransferManager.CaptureReceivedNativeEntryCleanupOwner(exactSave);
            bool receivedTypedRoute =
                LocalHostNativeReadCoordinator.IsReceivedTypedCheckpointRequiredForExactSave(
                    exactSave);
            if ((receivedTypedRoute && receivedEntryCleanupOwner == null) ||
                (receivedEntryCleanupOwner != null &&
                 !SaveTransferManager.IsReceivedNativeEntryCleanupOwnerCurrent(
                    receivedEntryCleanupOwner, exactSave)))
            {
                // The actual installer still gets to refuse its pinned source,
                // but this stale call never creates a cleanup scope around
                // successor transport, profile, or loading-cycle globals.
                if (profiles != null)
                    profiles.InstallPreparedCharacterBeforeSpawn(out _);
                return false;
            }
            var scope = new RejectedCharacterLoadScope(profiles, exactSave,
                receivedEntryCleanupOwner, nativeHostStartupEntryIdentity);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool activeJoiner = lobby?.IsInLobby == true && lobby.IsHost == false;
            bool exactSaveRequiresTypedCheckpoint =
                LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(exactSave);
            bool positivelyOffline = lobby?.IsInLobby != true &&
                online?.IsOnlineCoopEnabled != true;
            if (!activeJoiner && profiles == null && positivelyOffline &&
                !exactSaveRequiresTypedCheckpoint) return true;

            string error = string.Empty;
            bool installed = false;
            if (profiles != null)
            {
                try { installed = profiles.InstallPreparedCharacterBeforeSpawn(out error); }
                catch (Exception ex)
                {
                    error = "The personal character record could not be installed safely.";
                    scope.Step("record the unexpected pre-spawn install failure",
                        () => CoopMod.Logger.LogError(
                            "[SaveSlotsPatch] Unexpected pre-spawn character install failure: " + ex.Message));
                }
            }
            if (!scope.IsCurrent()) return false;
            if (installed) return true;
            if (string.IsNullOrEmpty(error))
                error = "The Steam-ID character manager is unavailable.";

            if (!scope.Step("reject the prepared character",
                () => profiles?.RejectPreparedCharacterLoad(
                    "pre-spawn install rejected", scope.IsCurrent))) return false;
            if (!scope.Step("record the rejected player spawn",
                () => CoopMod.Logger.LogError(
                    $"[SaveSlotsPatch] Refusing player spawn: {error}"))) return false;
            if (!scope.Step("abort the loading presentation",
                scope.AbortLoadingPresentation)) return false;
            string rejection = StateOwnershipPolicy.BoundDiagnosticKey(error);
            bool scheduled = TryRejectedLoadStep("schedule rejected-load teardown",
                () => GJTimer.AddTimer(0f, () => AbortRejectedCharacterLoad(rejection, scope)));
            if (!scheduled) AbortRejectedCharacterLoad(rejection, scope);
            return false;
        }

        private static void AbortRejectedCharacterLoad(string error, RejectedCharacterLoadScope scope)
        {
            if (!scope.TryBeginTeardown()) return;
            // Independent exception handling, but not independent authority:
            // every external callback can supersede this attempt/session.
            if (!scope.Step("abort the loading presentation",
                scope.AbortLoadingPresentation)) return;
            if (!scope.Step("clear multiplayer session state", LobbyGUI.ClearMultiplayerSession)) return;
            if (!scope.Step("disable online co-op",
                () => OnlineCoopManager.Instance?.DisableOnlineCoop())) return;
            if (!scope.Step("leave the Steam lobby", scope.LeaveLobby)) return;
            if (!scope.Step("stop the partially loaded game",
                () => GUIElements.me?.saves?.StopPlayingGame())) return;
            if (!scope.Step("hide the rejected loading screen", LoadingGUI.HideImmediate)) return;
            if (!scope.Step("hide the rejected loading background",
                () => LoadingGUI.ShowBlackBackground(false, false))) return;
            if (!scope.Step("open the main menu", () => GUIElements.me?.main_menu?.Open(true))) return;
            string boundedError = StateOwnershipPolicy.BoundDiagnosticKey(error);
            scope.Step("show the character-load rejection",
                () => GUIElements.me?.dialog?.OpenOK(
                    "Could not load your multiplayer character. " + boundedError));
        }

        private static bool TryRejectedLoadStep(string step, Action action)
        {
            try { action?.Invoke(); return true; }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogError($"[SaveSlotsPatch] Could not {step}: {ex.Message}"); }
                catch { /* Diagnostic failure must not prevent independent cleanup. */ }
                return false;
            }
        }
    }
}
