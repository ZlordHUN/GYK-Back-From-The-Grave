using Steamworks;
using GraveyardKeeperCoop;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.UI
{
    public partial class LobbyGUI
    {
        private CSteamID pendingHostID;
        private Multiplayer.WorldEntryLoadAttempt pendingWorldEntryAttempt;
        private bool saveLoadHandoffClaimed;

        private bool IsPendingSaveLoadCurrent(Multiplayer.WorldEntryLoadAttempt attempt) =>
            attempt != null && ReferenceEquals(pendingWorldEntryAttempt, attempt) &&
            IsWorldEntryLoadCurrent(attempt) &&
            ReferenceEquals(pendingWorldEntryAttempt, attempt);

        private static bool IsWorldEntryLoadCurrent(Multiplayer.WorldEntryLoadAttempt attempt)
        {
            Multiplayer.GameLoadSync load = Multiplayer.GameLoadSync.Instance;
            Network.SteamP2PManager transport = Network.SteamP2PManager.Instance;
            return load?.IsWaitingForAttempt(attempt) == true &&
                transport?.IsCurrentWorldEntryAttempt(attempt) == true &&
                ReferenceEquals(load, Multiplayer.GameLoadSync.Instance) &&
                ReferenceEquals(transport, Network.SteamP2PManager.Instance) &&
                load.IsWaitingForAttempt(attempt);
        }

        private void SubscribeToSaveTransferEvents()
        {
            Multiplayer.SaveTransferManager.OnSaveReceived -= OnSaveDataReceived;
            Multiplayer.SaveTransferManager.OnSaveReceived += OnSaveDataReceived;
            Multiplayer.SaveTransferManager.OnTransferProgress -= OnSaveTransferProgress;
            Multiplayer.SaveTransferManager.OnTransferProgress += OnSaveTransferProgress;
            Multiplayer.SaveTransferManager.OnTransferError -= OnSaveTransferError;
            Multiplayer.SaveTransferManager.OnTransferError += OnSaveTransferError;
        }

        private void OnSaveTransferProgress(float progress)
        {
            Multiplayer.GameLoadSync.Instance?.ReportClientSaveTransferProgress(progress);

            int percent = (int)(progress * 100);
            if (percent % 25 == 0) // Log every 25%
            {
                CoopMod.Logger.LogInfo($"[UI] Save transfer progress: {percent}%");
            }
        }

        private void OnSaveTransferError(string error)
        {
            Multiplayer.WorldEntryLoadAttempt failedAttempt = pendingWorldEntryAttempt;
            if (failedAttempt == null || !IsPendingSaveLoadCurrent(failedAttempt))
                return;

            Network.SteamP2PManager transport = Network.SteamP2PManager.Instance;
            Multiplayer.GameLoadSync loadSync = Multiplayer.GameLoadSync.Instance;
            Network.SteamLobbyManager lobby = Network.SteamLobbyManager.Instance;
            CSteamID actor = SteamUser.GetSteamID();
            OnReceivedSaveLoadFailure(
                this, failedAttempt, loadSync, transport, lobby, actor,
                null, null, null, error,
                presentationAlreadyPrepared: false);
        }

        private void OnSaveDataReceived(SaveSlotData slotData)
        {
            var attempt = pendingWorldEntryAttempt;
            if (saveLoadHandoffClaimed)
                return;

            // An obsolete callback has no authority to clear, cancel, or
            // otherwise affect a replacement world-entry attempt.
            if (attempt == null || !IsPendingSaveLoadCurrent(attempt))
                return;

            if (slotData == null)
            {
                OnSaveTransferError(
                    "The received save no longer belongs to the accepted lobby load. " +
                    "Return to the multiplayer menu and create a fresh lobby to retry.");
                return;
            }

            saveLoadHandoffClaimed = true;
            CoopMod.Logger.LogInfo($"[UI] Save data received! Loading game: {slotData.filename_no_extension}");
            ChatManager.AddMessage($"[System] Save received! Loading game...");

            // Unsubscribe from events
            Multiplayer.SaveTransferManager.OnSaveReceived -= OnSaveDataReceived;
            Multiplayer.SaveTransferManager.OnTransferProgress -= OnSaveTransferProgress;

            // Hide the lobby UI
            Hide(false);

            // Load the received save
            Multiplayer.GameLoadSync loadSync = Multiplayer.GameLoadSync.Instance;
            Network.SteamP2PManager transport = Network.SteamP2PManager.Instance;
            Network.SteamLobbyManager lobby = Network.SteamLobbyManager.Instance;
            CSteamID actor = SteamUser.GetSteamID();
            GraveyardKeeperCoop.Multiplayer.Operations.ActorOperationSessionBinding
                recoverySession = transport?.WorldEntryAdmissionSession;
            LobbyGUI lobbyGui = this;
            Multiplayer.SaveTransferManager.LoadReceivedSave(
                slotData,
                attempt,
                () => IsPendingSaveLoadCurrent(attempt),
                (profiles, profileAttempt, targetCurrent, error) =>
                    OnReceivedSaveLoadFailure(
                        lobbyGui, attempt, loadSync, transport, lobby, actor,
                        profiles, profileAttempt, targetCurrent, error),
                (profiles, profileAttempt, targetCurrent, error) =>
                    OnReceivedSaveLoadFailure(
                        lobbyGui, attempt, loadSync, transport, lobby, actor,
                        profiles, profileAttempt, targetCurrent, error,
                        presentationAlreadyPrepared: true,
                        allowNativeReadRecovery: true,
                        recoverySession: recoverySession));

            // Preparation errors are reported synchronously by LoadReceivedSave,
            // so retain the handler until the profile gate has accepted the load.
            Multiplayer.SaveTransferManager.OnTransferError -= OnSaveTransferError;
        }

        /// <summary>
        /// Called when the client receives GAME_START from the host
        /// </summary>
        private void OnGameStartReceived(CSteamID hostID, Multiplayer.WorldEntryLoadAttempt attempt)
        {
            Network.SteamLobbyManager lobby =
                Network.SteamLobbyManager.Instance;
            CSteamID lobbyOwner = lobby?.GetLobbyOwner() ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true ||
                lobbyOwner == CSteamID.Nil ||
                hostID != lobbyOwner)
            {
                CoopMod.Logger.LogWarning(
                    $"[UI] Ignoring GAME_START from non-host {hostID}; " +
                    $"owner is {lobbyOwner}");
                return;
            }

            if (MainGame.game_started)
            {
                CoopMod.Logger.LogWarning(
                    "[UI] Ignoring GAME_START after world entry; in-session " +
                    "loads require ending the current online session first");
                ChatManager.AddMessage(
                    "[System] The host must end this online session before " +
                    "loading another save.");
                return;
            }

            if (Network.SteamP2PManager.Instance?.IsCurrentWorldEntryAttempt(attempt) != true)
                return;
            // A join screen left open over the lobby would stay open in the
            // world: it would take clicks and keep name tags hidden. Close it
            // now, before the world loads.
            if (JoinGameGUI.Instance != null && JoinGameGUI.Instance.is_shown)
            {
                CoopMod.Logger.LogInfo("[UI] Closing the join screen left open over the lobby");
                JoinGameGUI.Instance.Hide(false);
            }
            pendingWorldEntryAttempt = attempt;
            saveLoadHandoffClaimed = false;
            // Put the loading screen up in the same frame the start arrives,
            // before the lobby teardown and sync setup. The presentation the
            // path starts below reuses it instead of waiting for those steps.
            bool earlyLoadScreen = false;
            try
            {
                if (!LoadingGUI.is_shown)
                {
                    LoadingGUI.ShowWithProgressBar();
                    LoadingGUI.ShowBlackBackground(true, false);
                    earlyLoadScreen = true;
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[UI] Could not show the client loading screen immediately: " +
                    ex.Message);
            }
            CoopMod.Logger.LogInfo($"[UI] Received GAME_START from host! Save slot: {attempt.SaveSlotName}");
            CharacterCustomizationGUI.Instance?.CloseForLobbyTransition();

            // The host's typed descriptor, never a magic display name, selects the load kind.
            if (attempt.IsNewGame)
            {
                CoopMod.Logger.LogInfo("[UI] Host starting NEW_GAME - enrolling as an entrant");
                ChatManager.AddMessage($"[System] Host is starting a new game...");

                // Hide the lobby UI
                Hide(false);

                CoopMod.Logger.LogInfo("[UI] Starting GameLoadSync for client");
                if (Multiplayer.GameLoadSync.Instance?.StartWaitingForPlayers(attempt) != true)
                {
                    HideEarlyLoadScreen(earlyLoadScreen);
                    return;
                }

                // Only the host creates the new world. This client never starts
                // its own native new game: the entrant route takes this exact
                // load before any presentation is shown, enrolls a fresh keeper,
                // and acquires the host's published campaign inside the loading
                // screen. Every later failure ends through the route's cleanup.
                if (!Multiplayer.NativeBootstrapEntrantRoute.TryBegin(
                        Network.SteamP2PManager.Instance, attempt, out string entrantError))
                {
                    CoopMod.Logger.LogError(
                        "[UI] The new-game entrant route could not take the load: " +
                        entrantError);
                    HideEarlyLoadScreen(earlyLoadScreen);
                    return;
                }
                Multiplayer.NativeBootstrapEntrantRoute.ShowLoadPresentation(attempt);
                return;
            }

            // For existing saves, start sync tracking
            CoopMod.Logger.LogInfo("[UI] Starting GameLoadSync for client (existing save)");
            if (Multiplayer.GameLoadSync.Instance?.StartWaitingForPlayers(attempt) != true)
            {
                HideEarlyLoadScreen(earlyLoadScreen);
                return;
            }

            // Until the received save's native read hands off to the native
            // load, this client has no continuation that could carry a
            // world-entry failure to its teardown. The pre-handoff owner takes this exact load before
            // any presentation is shown or the save is requested, so such a
            // failure leaves the lobby instead of waiting forever.
            if (!Multiplayer.ReceivedSavePreHandoffOwner.TryBegin(
                    Network.SteamP2PManager.Instance, attempt, out string ownerError))
            {
                CoopMod.Logger.LogError(
                    "[UI] The received-save owner could not take the load: " + ownerError);
                // Nothing can carry this load's failures to a teardown, so the
                // pending cycle is unwound now and the lobby stays visible.
                Multiplayer.GameLoadSync.Instance?.AbortClientLoadPresentation(attempt,
                    () => ReferenceEquals(pendingWorldEntryAttempt, attempt));
                HideEarlyLoadScreen(earlyLoadScreen);
                ChatManager.AddMessage("[System] The shared game could not be loaded; " +
                    "leave the lobby and join again.");
                return;
            }
            if (!Multiplayer.ReceivedSavePreHandoffOwner.IsLiveFor(attempt))
            {
                // The owner already ended this load and opened the main menu.
                HideEarlyLoadScreen(earlyLoadScreen);
                Hide(false);
                return;
            }

            // Leave the lobby as soon as GAME_START arrives. Save transfer is the
            // first phase of the loading screen, not a lobby-side prerequisite.
            Hide(false);
            Multiplayer.GameLoadSync.Instance?.BeginClientSaveTransferPresentation();

            // Show message to user
            ChatManager.AddMessage($"[System] Host is starting the game...");
            ChatManager.AddMessage($"[System] Requesting save data from host...");

            // Store host ID for later use
            pendingHostID = hostID;

            // Subscribe to save transfer events
            SubscribeToSaveTransferEvents();

            // Request only while the exact accepted start still owns this handoff.
            if (IsPendingSaveLoadCurrent(attempt))
                Multiplayer.SaveTransferManager.RequestSaveFromHost(hostID);
        }

        private static void HideEarlyLoadScreen(bool shown)
        {
            if (!shown) return;
            try { LoadingGUI.HideImmediate(); }
            catch (System.Exception) { }
            try { LoadingGUI.ShowBlackBackground(false, false); }
            catch (System.Exception) { }
        }
    }
}
