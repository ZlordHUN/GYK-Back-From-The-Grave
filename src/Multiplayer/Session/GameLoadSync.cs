using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Synchronizes game loading and cutscene start between host and client.
    /// Ensures both players are fully loaded before gameplay begins.
    /// This works by blocking the intro animation completion until all players are ready.
    /// </summary>
    public partial class GameLoadSync : MonoBehaviour
    {
        // See WorldEntryWaitBudget for the three bounded waits of one load attempt.
        private const float PostLoadWarmupTimeoutSeconds = WorldEntryWaitBudget.PostLoadWarmupSeconds;
        private const float PostLoadWarmupSettleSeconds = 1.5f;
        private const float LoadingIndicatorIntervalSeconds = 0.35f;
        private const float LoadingStatusBelowBarOffset = 34f;
        private const float LoadingStatusFallbackYRatio = -0.24f;
        private const float WorldEntryBarrierRetrySeconds = 0.5f;
        private const string HostLoadStatusLobbyKey = "load_status";
        private const float HostLoadStatusPollSeconds = 1f;

        private static GameLoadSync _instance;
        public static GameLoadSync Instance => _instance;

        // When true, LoadingGuiSyncPatch lets LoadingGUI.Hide run normally.
        // Set to true once sync actually finishes so we can dismiss the bar.
        public static bool AllowLoadingHide;

        // Sync state
        private bool isWaitingForSync;
        private bool localPlayerReady;
        private bool introBlocked;
        private HashSet<CSteamID> readyPlayers = new HashSet<CSteamID>();
        private readonly HashSet<CSteamID> preparedPlayers = new HashSet<CSteamID>();
        private int expectedPlayerCount;
        private bool worldEntryPrepareSent;
        private bool worldEntryPrepareReceived;
        private bool worldEntryReleaseSent;
        private float nextWorldEntryBarrierRetryAt;

        // Pending intro callback - stored when intro finishes but we're still waiting for sync
        private Action pendingIntroCallback;

        // Callbacks stashed by LoadingGuiSyncPatch while we were blocking
        // LoadingGUI.Hide. Invoked once after we drop our overlay so the base
        // game's post-load flow still runs.
        private readonly List<GJCommons.VoidDelegate> pendingHideCallbacks = new List<GJCommons.VoidDelegate>();

        // UI Elements
        private GameObject syncOverlay;
        private UIRoot syncUiRoot;
        private UISprite syncBackground;
        private UILabel statusLabel;
        private UILabel nativeLoadingLabel;
        private string statusBaseText = "Synchronizing";
        private float nextStatusRenderTime;
        private float statusStartedAt;
        private float loadStartedAt;
        private float nextHostLoadStatusPollAt;
        private string lastPublishedHostPhase;
        private string lastObservedHostPhase;
        private int loadingIndicatorStep;

        // Once the base game's native load finishes and tries to Hide, our
        // patch blocks the call and we take ownership of the loading bar.
        // The base game filled it 0→1 during its own load; we then drop it
        // back to 0.5 ("game prep done, sync starting") and animate it up
        // toward 0.95 as sync runs. The final 0.95→1.0 jump happens only
        // when sync actually completes — that way the bar never lies about
        // being done.
        private bool ownsLoadingBar;
        private float currentProgressBarValue = -1f;
        private float syncBarStartedAt = -1f;
        private bool saveTransferPresentationActive;
        private float saveTransferProgress;
        private bool reuseTransferLoadingScreenForNextShow;
        private ulong worldEntryAttemptGeneration;

        // Post-release hold for a joining client's starting data (driven by
        // OnlineCoopManager.TickJoinerBaselineHold). It is not the pre-intro
        // barrier and never sets isWaitingForSync: baseline offers begin only
        // after that barrier released and the native continuation reached
        // OnGameStartedPlaying, so a barrier that waited for them would wait
        // for traffic that cannot start. The hold owns one switch, the local
        // keeper's control; vanilla's IsTimeStopped then stops local game time.
        private bool stateBaselineHoldActive;
        // The keeper whose control the hold disabled; null when the hold found
        // control already off and so owes nothing back. A scene that takes the
        // same keeper's control during the hold (the opening scene arriving
        // from the host, say) owns it from then on, so the hold forgets it:
        // giving it back at the hold's end would hand control to the player in
        // the middle of that scene.
        private object stateBaselineHoldCharacter;
        private bool writingStateBaselineHoldControl;

        // Expected duration of the sync phase, used for the ease-out curve
        // that animates the bar from 0.5 → 0.95. Picked generously so the bar
        // keeps moving during long syncs without ever reaching 1.0 on its own.
        private const float SyncBarAnimationSeconds = 12f;
        private const float SyncBarStartValue = 0.5f;
        private const float SyncBarCruiseValue = 0.95f;
        
        // Events
        public static event Action OnAllPlayersReady;
        
        // Track if we've already synced for this game session
        private bool hasSyncedThisSession;

        // Keep the loading overlay up briefly after both peers report ready so heavy
        // initial sync scans happen before players regain control.
        private bool postLoadWarmupInProgress;
        
        // Track if we're in the intro cutscene phase (from ShowIntro until we leave sync)
        private bool isInIntroPhase;
        
        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            
            _instance = this;
            DontDestroyOnLoad(gameObject);
            
            CoopMod.Logger.LogInfo("[GameLoadSync] Initialized");
        }
        
        private void OnEnable()
        {
            // Subscribe to P2P events
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnPlayerReadyToPlay -= OnRemotePlayerReady;
                SteamP2PManager.Instance.OnPlayerReadyToPlay += OnRemotePlayerReady;
                SteamP2PManager.Instance.OnWorldEntryBarrier -= OnWorldEntryBarrier;
                SteamP2PManager.Instance.OnWorldEntryBarrier += OnWorldEntryBarrier;
            }
        }
        
        private void OnDisable()
        {
            EndStateBaselineHold();
            ResetWorldEntryPreparation();
            pendingIntroCallback = null;
            pendingHideCallbacks.Clear();
            GraveyardKeeperCoop.Patches.IntroSyncPatch.ResetState();
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnPlayerReadyToPlay -= OnRemotePlayerReady;
                SteamP2PManager.Instance.OnWorldEntryBarrier -= OnWorldEntryBarrier;
            }
        }

        /// <summary>
        /// True while the loading screen stays up after world entry until every
        /// player has finished loading (GameLoadSync.PartyLoadingHold.cs).
        /// </summary>
        public bool IsPartyLoadingHoldActive { get; private set; }

        // Implemented in GameLoadSync.PartyLoadingHold.cs; absent in harnesses.
        partial void TryBeginPartyLoadingHold(object cycle, ref bool began);
        partial void TickPartyLoadingHold();
        partial void ResetPartyLoadingHold();

        // Implemented in GameLoadSync.HostWorldEntryFallback.cs; absent in harnesses.
        partial void PromoteMissedHostWorldEntry(string source);

        private void Update()
        {
            TickPartyLoadingHold();
            if (!isWaitingForSync && !saveTransferPresentationActive && !stateBaselineHoldActive &&
                !IsPartyLoadingHoldActive)
                return;

            TickWorldEntryBarrier();
            PollHostLoadStatus();

            // Lazy (re)capture of the native loading bar's UILabel. The base
            // game constructs LoadingGUI lazily during its first Show() call,
            // which often runs AFTER StartWaitingForPlayers. It can also
            // rebuild the label while the bar is visible, so recapture when the
            // bound one is gone or inactive.
            if (nativeLoadingLabel == null ||
                (LoadingGUI.is_shown && !nativeLoadingLabel.gameObject.activeInHierarchy))
                CaptureNativeLoadingLabel();

            if (syncOverlay == null || !syncOverlay.activeSelf)
            {
                // Even when our fallback overlay is hidden, we still want to push
                // status text to the native loading bar if it's currently up.
                if (nativeLoadingLabel == null)
                    return;
            }

            UpdateOverlayBackground();
            PositionStatusLabelUnderLoadingBar();
            UpdateProgressBar();

            if (Time.realtimeSinceStartup < nextStatusRenderTime)
                return;

            loadingIndicatorStep = (loadingIndicatorStep + 1) % 4;
            RenderStatusText();
            nextStatusRenderTime = Time.realtimeSinceStartup + LoadingIndicatorIntervalSeconds;
        }

        /// <summary>
        /// Drive the native loading bar's fill to reflect sync progress.
        /// Phases:
        ///   • Base game load: 0.0 → 1.0 (driven by the base game; we don't touch)
        ///   • Native load done, sync starting: drop to 0.5
        ///   • Sync running: animate 0.5 → 0.95 over ~12s (ease-out)
        ///   • Sync done (FinishStartingGameplay): jump to 1.0, then fade out
        /// The bar approaches but never reaches 1.0 on its own — only the
        /// actual completion of sync triggers the final 0.95 → 1.0 jump, so
        /// the bar never lies about being done.
        /// </summary>
        private void UpdateProgressBar()
        {
            if (saveTransferPresentationActive)
            {
                float transferTarget = Mathf.Clamp01(saveTransferProgress);
                if (Mathf.Abs(currentProgressBarValue - transferTarget) < 0.001f)
                    return;

                currentProgressBarValue = transferTarget;
                try
                {
                    LoadingGUI.SetProgressBar(transferTarget);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to set save-transfer progress: {ex.Message}");
                }
                return;
            }

            if (!ownsLoadingBar || syncBarStartedAt < 0f)
                return;

            float elapsed = Time.realtimeSinceStartup - syncBarStartedAt;
            float t = Mathf.Clamp01(elapsed / SyncBarAnimationSeconds);
            // Ease-out quadratic: fast progress early, slow approach to cruise.
            t = 1f - (1f - t) * (1f - t);
            float target = SyncBarStartValue + (SyncBarCruiseValue - SyncBarStartValue) * t;

            if (Mathf.Abs(currentProgressBarValue - target) < 0.005f)
                return;

            currentProgressBarValue = target;
            try
            {
                LoadingGUI.SetProgressBar(target);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to set progress bar: {ex.Message}");
            }
        }

        /// <summary>
        /// Grab the UILabel that the native LoadingGUI uses for its "Loading"
        /// text. We rewrite its text in RenderStatusText so the loading bar
        /// shows sync status instead of the localized "Loading" string.
        /// </summary>
        private void CaptureNativeLoadingLabel()
        {
            try
            {
                LoadingGUI loading = GUIElements.me?.loading;
                if (loading == null)
                {
                    nativeLoadingLabel = null;
                    return;
                }

                // LocalizedLabel sits on the same GameObject as the UILabel it
                // controls — the LocalizedLabel.Localize() call writes the
                // localized "Loading" text into that UILabel.
                LocalizedLabel localized = loading.GetComponentInChildren<LocalizedLabel>(true);
                UILabel captured = localized != null
                    ? localized.GetComponent<UILabel>()
                    : loading.GetComponentInChildren<UILabel>(true);
                if (!ReferenceEquals(captured, nativeLoadingLabel))
                {
                    nativeLoadingLabel = captured;
                    if (captured != null)
                        CoopMod.Logger.LogInfo(
                            "[GameLoadSync] Captured native loading label for sync status");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to capture native loading label: {ex.Message}");
                nativeLoadingLabel = null;
            }
        }

        private void RestoreNativeLoadingLabel()
        {
            if (nativeLoadingLabel == null)
                return;

            try
            {
                // Re-run localization so the label returns to its proper "Loading"
                // string (in case our text is still showing when the bar hides).
                LocalizedLabel localized = nativeLoadingLabel.GetComponent<LocalizedLabel>();
                if (localized != null)
                    localized.Localize();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to restore native loading label: {ex.Message}");
            }

            nativeLoadingLabel = null;
        }
        
        /// <summary>
        /// Start waiting for all players to finish loading.
        /// Called when game starts loading (either host starting or client receiving save).
        /// </summary>
        public bool StartWaitingForPlayers(WorldEntryLoadAttempt attempt)
        {
            if (attempt == null || ReferenceEquals(attempt, lastStartedWorldEntryAttempt))
                return false;
            // A new load attempt owns time and control again; a hold for the
            // previous world's data has nothing left to wait for.
            EndStateBaselineHold();
            object previousCycle = worldEntryCycle;
            ResetWorldEntryPreparation(
                preserveActiveCampaignEnrollment: true);
            GraveyardKeeperCoop.Patches.IntroSyncPatch.ResetState();
            // IMPORTANT: Always allow sync to start - don't skip based on hasSyncedThisSession
            // The hasSyncedThisSession flag could be stale if players didn't return to main menu
            // We reset it here to ensure fresh sync state
            if (hasSyncedThisSession)
            {
                CoopMod.Logger.LogInfo("[GameLoadSync] Resetting hasSyncedThisSession flag for new game");
                hasSyncedThisSession = false;
            }

            isWaitingForSync = true;
            localPlayerReady = false;
            introBlocked = false;
            readyPlayers.Clear();
            preparedPlayers.Clear();
            worldEntryPrepareSent = false;
            worldEntryPrepareReceived = false;
            worldEntryReleaseSent = false;
            nextWorldEntryBarrierRetryAt = 0f;
            pendingIntroCallback = null;
            pendingHideCallbacks.Clear();
            AllowLoadingHide = false;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            saveTransferPresentationActive = false;
            saveTransferProgress = 0f;
            reuseTransferLoadingScreenForNextShow = false;

            if (!BeginWorldEntryPreparation(attempt, previousCycle))
            {
                if (ReferenceEquals(worldEntryAttempt, attempt))
                    AbortFailedWorldEntry("Could not accept the required load attempt and lobby players. Please recreate the lobby.");
                return false;
            }
            object cycle = worldEntryCycle;
            CoopMod.Logger.LogInfo($"[GameLoadSync] Starting sync wait for {expectedPlayerCount} players");

            CosmeticsSync.Instance?.BeginLoadingSynchronization();
            if (!IsCurrentWorldEntryCycle(cycle)) return false;

            // Pause game time immediately
            PauseGameTime();
            if (!IsCurrentWorldEntryCycle(cycle)) return false;

            // Capture the native loading bar's UILabel so we can rewrite its
            // text with sync status (the localized "Loading" string otherwise
            // stays on screen for the whole sync window).
            CaptureNativeLoadingLabel();
            if (!IsCurrentWorldEntryCycle(cycle)) return false;

            loadStartedAt = Time.realtimeSinceStartup;
            lastObservedHostPhase = null;

            // Show the sync overlay (acts as a fallback dark backdrop + status
            // text only when the native loading bar isn't visible).
            CreateSyncOverlay();
            if (!IsCurrentWorldEntryCycle(cycle)) return false;
            ReportWorldEntryPhase("Loading World And Keeper Data");
            if (!IsCurrentWorldEntryCycle(cycle))
                return false;
            if (!IsWorldEntryRosterCurrent())
            {
                if (IsCurrentWorldEntryCycle(cycle))
                    AbortFailedWorldEntry("The accepted load attempt changed before loading could start. Please recreate the lobby.");
                return false;
            }
            return true;
        }

        /// <summary>
        /// Show the native loading presentation before the client has a local save to
        /// deserialize. The transfer itself owns the progress bar until the completed
        /// file is handed to SaveSlotsMenuGUI.
        /// </summary>
        public void BeginClientSaveTransferPresentation()
        {
            saveTransferPresentationActive = true;
            saveTransferProgress = 0f;
            currentProgressBarValue = -1f;
            reuseTransferLoadingScreenForNextShow = false;

            CreateSyncOverlay();

            try
            {
                if (!LoadingGUI.is_shown)
                    LoadingGUI.ShowWithProgressBar();
                else
                    LoadingGUI.ShowProgressBar();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to show save-transfer loading screen: {ex.Message}");
            }

            CaptureNativeLoadingLabel();
            UpdateOverlayBackground();
            UpdateStatusText("Requesting World And Keeper Data");
            UpdateProgressBar();
        }

        public void ReportClientSaveTransferProgress(float progress)
        {
            if (!saveTransferPresentationActive ||
                float.IsNaN(progress) || float.IsInfinity(progress))
            {
                return;
            }

            saveTransferProgress = Mathf.Clamp01(progress);
            UpdateProgressBar();
        }

        /// <summary>
        /// End the transfer-owned progress phase immediately before the normal save
        /// loader calls LoadingGUI.Show. LoadingGuiSyncPatch consumes that one Show call
        /// while keeping the current screen visible, then invokes its callback on the next
        /// UI tick so the downloaded slot begins deserializing without a hide/reopen flash.
        /// </summary>
        public void PrepareForReceivedSaveLoad()
        {
            if (!saveTransferPresentationActive)
                return;

            saveTransferProgress = 1f;
            UpdateProgressBar();
            saveTransferPresentationActive = false;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            UpdateStatusText("Loading World And Keeper Data");
            reuseTransferLoadingScreenForNextShow = LoadingGUI.is_shown;
        }

        /// <summary>
        /// Unwinds a client-side transfer/load presentation when campaign or
        /// character validation rejects entry before gameplay begins.
        /// </summary>
        public void AbortClientLoadPresentation()
        {
            TryAbortClientLoadStep("reset synchronization state", ResetSyncState);
            TryAbortClientLoadStep("resume game time", ResumeGameTime);
            TryAbortClientLoadStep(
                "hide the loading screen",
                LoadingGUI.HideImmediate);
            TryAbortClientLoadStep(
                "hide the loading background",
                () => LoadingGUI.ShowBlackBackground(false, false));
        }

        private void AbortFailedWorldEntry(string reason)
        {
            // No save is written for an incomplete world entry. Clear both
            // callback stores before independently tearing down each subsystem.
            TryAbortClientLoadStep("cancel prepared character loading",
                () => JoinerProfileManager.Instance?.CancelPreparedCharacterLoad("world entry failed"));
            TryAbortClientLoadStep("reset loading", ResetSyncState);
            TryAbortClientLoadStep("clear multiplayer session", LobbyGUI.ClearMultiplayerSession);
            TryAbortClientLoadStep("disable online co-op", () => OnlineCoopManager.Instance?.DisableOnlineCoop());
            TryAbortClientLoadStep("leave the lobby", () => SteamLobbyManager.Instance?.LeaveLobby("world_entry_failed"));
            TryAbortClientLoadStep("stop the partially loaded game", () => GUIElements.me?.saves?.StopPlayingGame());
            TryAbortClientLoadStep("hide loading", LoadingGUI.HideImmediate);
            TryAbortClientLoadStep("hide loading background", () => LoadingGUI.ShowBlackBackground(false, false));
            TryAbortClientLoadStep("restore time", ResumeGameTime);
            TryAbortClientLoadStep("open the main menu", () => GUIElements.me?.main_menu?.Open(true));
            TryAbortClientLoadStep("show load failure", () => GUIElements.me?.dialog?.OpenOK(
                "Could not start the shared game. " + reason));
        }

        private static void TryAbortClientLoadStep(
            string step,
            Action action)
        {
            try
            {
                action?.Invoke();
            }
            catch (Exception ex)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        $"[GameLoadSync] Could not {step}: {ex.Message}");
                }
                catch
                {
                    // Presentation teardown must continue even if diagnostics fail.
                }
            }
        }

        /// <summary>
        /// Called from the LoadingGUI.Show prefix for the save loader's first Show after
        /// transfer completion. Returning true means the current loading screen was reused
        /// and the original Show must be skipped because LoadingGUI rejects duplicate Show
        /// calls without invoking their callback.
        /// </summary>
        internal bool TryReuseTransferLoadingScreen(
            GJCommons.VoidDelegate loadCallback)
        {
            if (!reuseTransferLoadingScreenForNextShow)
                return false;

            // This is a one-shot handoff. If the screen disappeared unexpectedly,
            // let vanilla Show rebuild it instead of intercepting a later load.
            if (!LoadingGUI.is_shown)
            {
                reuseTransferLoadingScreenForNextShow = false;
                return false;
            }

            if (loadCallback == null)
                return false;

            reuseTransferLoadingScreenForNextShow = false;
            try
            {
                GJTimer.AddTimer(0f, () => loadCallback());
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[GameLoadSync] Failed to defer reused loading-screen callback: {ex.Message}");
                loadCallback();
            }
            CoopMod.Logger.LogInfo(
                "[GameLoadSync] Reusing save-transfer loading screen for native world load");
            return true;
        }

        public void NotifyHostSaveTransferStarted()
        {
            ReportWorldEntryPhase("Sending World And Keeper Data");
        }

        /// <summary>
        /// Updates the loading screen while the host is still preparing the
        /// world, before the normal save-transfer/ready phases begin. The
        /// message carries the host/client role and an elapsed-time suffix so
        /// a long world creation never looks like a frozen "Loading" screen.
        /// </summary>
        public void ReportWorldEntryPhase(string text)
        {
            try
            {
                if (isWaitingForSync)
                    UpdateStatusText(text);
            }
            catch (System.Exception)
            {
                // A destroyed or rebuilt loading label must not stop the
                // phase from reaching the clients that poll the lobby.
            }
            PublishHostLoadStatus(text);
        }

        /// <summary>
        /// Publishes the host's current load phase in the lobby so every client
        /// can say what the host is actually doing. Lobby data is used because
        /// the load itself is synchronous and cannot carry a status frame.
        /// </summary>
        private void PublishHostLoadStatus(string text)
        {
            if (!isWaitingForSync || string.IsNullOrEmpty(text) ||
                text == lastPublishedHostPhase)
                return;
            // The host's online co-op manager enables only after the world is
            // ready, so its IsHost is still false while the world is being
            // created. The lobby role is the authority that exists throughout
            // the load.
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost)
                return;
            lastPublishedHostPhase = text;
            try { lobby.SetLobbyData(HostLoadStatusLobbyKey, text); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[GameLoadSync] Could not publish host load status: " + ex.Message);
            }
        }

        private void ClearHostLoadStatus()
        {
            if (lastPublishedHostPhase == null) return;
            lastPublishedHostPhase = null;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost)
                return;
            try { lobby.SetLobbyData(HostLoadStatusLobbyKey, string.Empty); }
            catch (Exception) { }
        }

        /// <summary>
        /// The host's published load phase, if this client is in the host's
        /// lobby. The entrant route uses it while it waits for the host's world
        /// to be created, so that wait shows the host's real step.
        /// </summary>
        /// <summary>
        /// Set by the new-game entrant route: true while that route owns the
        /// client's loading presentation. The ordinary host-phase poll then
        /// leaves the label to the route, which shows the host's phase itself
        /// while it waits and its own transfer phases afterwards. Null in hosts
        /// that do not link the entrant route.
        /// </summary>
        internal static Func<bool> PreHandoffEntrantPresentationProbe;

        internal static string ReadPublishedHostLoadPhase()
        {
            try
            {
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                if (lobby == null || !lobby.IsInLobby || lobby.IsHost) return null;
                return lobby.GetLobbyData(HostLoadStatusLobbyKey);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Client-side poll of the host's published load phase. Steam delivers
        /// lobby data on the client's own frame, so this keeps updating while
        /// the host is blocked inside the native save.
        /// </summary>
        private void PollHostLoadStatus()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextHostLoadStatusPollAt) return;
            nextHostLoadStatusPollAt = now + HostLoadStatusPollSeconds;
            if (!isWaitingForSync || localPlayerReady) return;
            // A new-game entrant owns its own presentation: it shows the host's
            // published phase while it waits for the world, then its own local
            // transfer phases. Do not overwrite those from here.
            if (PreHandoffEntrantPresentationProbe?.Invoke() == true) return;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost) return;
            string phase = lobby.GetLobbyData(HostLoadStatusLobbyKey);
            if (string.IsNullOrEmpty(phase))
            {
                if (lastObservedHostPhase != null)
                {
                    lastObservedHostPhase = null;
                    UpdateStatusText("Loading World And Keeper Data", log: false);
                }
                return;
            }
            if (phase == lastObservedHostPhase) return;
            lastObservedHostPhase = phase;
            string hostName = lobby.GetLobbyData("host_name");
            string who = string.IsNullOrEmpty(hostName) ? "The Host" : hostName;
            UpdateStatusText(who + " Is " + phase);
        }
        

        private void FinishStartingGameplay(object cycle)
        {
            if (!IsCurrentWorldEntryCycle(cycle) || !isWaitingForSync)
                return;
            CosmeticsSync.Instance?.CompleteLoadingSynchronization();
            ReportWorldEntryPhase("World Ready");
            ClearHostLoadStatus();

            // Hide the sync overlay
            HideSyncOverlay();

            // Restore the native loading label text (in case we replaced it).
            RestoreNativeLoadingLabel();

            // Snap the bar from its cruise value (~0.95) to 1.0 so the player
            // sees the loading bar actually complete before it fades out.
            try
            {
                if (LoadingGUI.is_shown)
                    LoadingGUI.SetProgressBar(1f);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to set progress bar to 1.0: {ex.Message}");
            }

            // Allow the native loading bar to hide now, then dismiss it
            // ourselves so the player isn't left staring at a "Loading" screen.
            AllowLoadingHide = true;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            if (!IsCurrentWorldEntryCycle(cycle))
                return;
            // User decision 12-03: the loading screen stays up until every
            // player and all starting world data are loaded. World entry still
            // completes now (the starting world data needs it); the opening
            // scene and the fade-out wait for the hold.
            bool partyHold = false;
            TryBeginPartyLoadingHold(cycle, ref partyHold);
            if (partyHold)
            {
                CompleteWorldEntryAfterLoadingFade(cycle);
                return;
            }
            try
            {
                if (LoadingGUI.is_shown)
                {
                    LoadingGUI.Hide(() => CompleteWorldEntryAfterLoadingFade(cycle));
                    return;
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Failed to hide native loading bar: {ex.Message}");
                FailWorldEntry("The loading screen could not finish. Please try again.");
                return;
            }
            CompleteWorldEntryAfterLoadingFade(cycle);
        }

        /// <summary>
        /// Spawn the remote player so they're visible during the intro cutscene.
        /// This is called when all players are synced, BEFORE the intro plays.
        /// </summary>
        private void SpawnRemotePlayerForIntro()
        {
            try
            {
                var lobbyManager = SteamLobbyManager.Instance;
                if (lobbyManager == null || !lobbyManager.IsInLobby)
                {
                    CoopMod.Logger.LogInfo("[GameLoadSync] Not in lobby, skipping remote player spawn");
                    return;
                }
                
                var onlineCoopManager = OnlineCoopManager.Instance;
                if (onlineCoopManager == null)
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] OnlineCoopManager not found!");
                    return;
                }
                
                if (onlineCoopManager.IsOnlineCoopEnabled)
                {
                    CoopMod.Logger.LogInfo("[GameLoadSync] Online coop already enabled, skipping");
                    return;
                }
                
                int memberCount = lobbyManager.GetLobbyMemberCount();
                if (memberCount <= 1)
                {
                    CoopMod.Logger.LogInfo("[GameLoadSync] Only 1 member in lobby, skipping remote player spawn");
                    return;
                }
                
                bool isHost = lobbyManager.IsHost;
                CoopMod.Logger.LogInfo($"[GameLoadSync] Spawning remote player for intro. IsHost: {isHost}");
                
                CSteamID myID = SteamUser.GetSteamID();
                
                if (isHost)
                {
                    // Find the first client
                    for (int i = 0; i < memberCount; i++)
                    {
                        CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyManager.CurrentLobbyID, i);
                        if (memberID != myID)
                        {
                            CoopMod.Logger.LogInfo($"[GameLoadSync] Host enabling online coop with client {memberID}");
                            if (onlineCoopManager.EnableAsHost(memberID))
                                break;
                        }
                    }
                }
                else
                {
                    // Get the host's ID
                    CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyManager.CurrentLobbyID);
                    CoopMod.Logger.LogInfo($"[GameLoadSync] Client enabling online coop with host {hostID}");
                    onlineCoopManager.EnableAsClient(hostID);
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[GameLoadSync] Error spawning remote player for intro: {ex.Message}\n{ex.StackTrace}");
            }
        }
        
        /// <summary>
        /// Called from IntroSyncPatch when ShowIntro is reached.
        /// This is the sync point - marks player ready and stores the intro callback.
        /// </summary>
        public void NotifyReadyForIntro(Action introCallback)
        {
            if (worldEntryFailed)
            {
                string reason = pendingWorldEntryFailure ?? "World entry was cancelled.";
                if (!TryHandleReleasedNativeWorldEntryFailureIfOwned(reason,
                        CurrentWorldEntryCycle, CurrentWorldEntryAttempt))
                    AbortFailedWorldEntry(reason);
                return;
            }
            if (isWaitingForSync && introBlocked)
                return;
            // A no-Intro typed startup is registered at Intro.ShowIntro, where
            // the exact callback and active startup receipt are both present.
            // This legacy callback-only API must never adopt a globally current
            // receipt after the native callsite has returned.
            JoinerProfileManager typedOwner = JoinerProfileManager.Instance;
            if (introCallback != null && !Intro.need_show_first_intro &&
                typedOwner != null && typedOwner.HasCurrentTypedStartupReceipt())
                return;
            // Enter the intro phase (dialogue sync + intro-follow positioning) only when the
            // new-game intro cutscene is actually going to play. The game calls ShowIntro on
            // EVERY world load, but marks the real intro with Intro.need_show_first_intro
            // (OnNewGame sets it, OnLoadSlot clears it; vanilla ShowIntro no-ops without it).
            // Entering the phase on an existing-save load left it stuck forever: no cutscene
            // means no control disabled->enabled transition to end it, and without a position
            // sidecar the intro-follow kept both players glued together for the whole session.
            isInIntroPhase = Intro.need_show_first_intro;
            CoopMod.Logger.LogInfo($"[GameLoadSync] NotifyReadyForIntro: IsInIntroPhase set to {isInIntroPhase} (need_show_first_intro={Intro.need_show_first_intro})");
            
            if (!isWaitingForSync)
            {
                CoopMod.Logger.LogInfo("[GameLoadSync] Not waiting for sync, executing intro immediately");
                introCallback?.Invoke();
                return;
            }
            
            CoopMod.Logger.LogInfo("[GameLoadSync] Player reached intro point - marking ready");
            
            // Store the callback
            introBlocked = true;
            pendingIntroCallback = introCallback;
            
            NotifyLocalPlayerReady();
        }
        
        /// <summary>
        /// Called from our patch on Intro.ShowIntro.
        /// Returns true if the intro should be delayed (waiting for sync).
        /// </summary>
        public bool ShouldDelayIntro()
        {
            if (!isWaitingForSync)
            {
                CoopMod.Logger.LogInfo("[GameLoadSync] Not waiting for sync, allowing intro to start");
                return false;
            }
            
            CoopMod.Logger.LogInfo("[GameLoadSync] Sync in progress - intro will be delayed until all players ready");
            return true;
        }
        
        /// <summary>
        /// Sets the callback to execute when all players are ready and intro should start
        /// </summary>
        public void SetIntroReadyCallback(Action callback)
        {
            CoopMod.Logger.LogInfo("[GameLoadSync] Intro ready callback registered");
            introBlocked = true;
            pendingIntroCallback = callback;
        }
        
        /// <summary>
        /// DEPRECATED: Called from our old patch on Intro.OnIntroAnimationFinished.
        /// Returns true if the intro should be blocked (waiting for sync).
        /// If blocked, stores the callback to execute later when sync completes.
        /// </summary>
        public bool ShouldBlockIntro(Action introCallback)
        {
            if (!isWaitingForSync)
            {
                CoopMod.Logger.LogInfo("[GameLoadSync] Not waiting for sync, allowing intro to proceed");
                return false;
            }
            
            CoopMod.Logger.LogInfo("[GameLoadSync] Blocking intro animation until all players ready");
            introBlocked = true;
            pendingIntroCallback = introCallback;
            
            // Update status to show we're waiting
            UpdateStatusText($"Waiting For Players ({GetReadyCount()}/{expectedPlayerCount})");
            
            return true;
        }
        
        /// <summary>
        /// Pause game time while waiting for sync.
        /// </summary>
        public void PauseGameTime()
        {
            try
            {
                if (EnvironmentEngine.me != null)
                {
                    EnvironmentEngine.me.EnableTime(false);
                    CoopMod.Logger.LogInfo("[GameLoadSync] Game time paused for sync");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not pause game time: {ex.Message}");
            }
            
            // Only try to disable player control if the game has actually started
            // and the player is properly spawned
            // Check MainGame.game_started to avoid accessing uninitialized player
            try
            {
                if (MainGame.game_started && MainGame.me?.player_char != null && MainGame.me.player != null)
                {
                    MainGame.me.player_char.control_enabled = false;
                    CoopMod.Logger.LogInfo("[GameLoadSync] Player control disabled for sync");
                }
                else
                {
                    CoopMod.Logger.LogInfo("[GameLoadSync] Skipping player control disable (game not started or player not spawned)");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not disable player control: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Resume game time after sync.
        /// </summary>
        private void ResumeGameTime()
        {
            try
            {
                if (EnvironmentEngine.me != null)
                {
                    EnvironmentEngine.me.EnableTime(true);
                    CoopMod.Logger.LogInfo("[GameLoadSync] Game time resumed");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not resume game time: {ex.Message}");
            }
            
            // Only re-enable player control if game has started and player exists
            try
            {
                if (MainGame.game_started && MainGame.me?.player_char != null && MainGame.me.player != null)
                {
                    MainGame.me.player_char.control_enabled = true;
                    CoopMod.Logger.LogInfo("[GameLoadSync] Player control re-enabled");
                }
                else
                {
                    CoopMod.Logger.LogInfo("[GameLoadSync] Skipping player control re-enable (game not started or player not spawned)");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not re-enable player control: {ex.Message}");
            }
        }

        /// <summary>
        /// Whether the joining player is held on the loading overlay for its
        /// starting data. The stuck-control watchdog treats the disabled control
        /// as intentional while this is true.
        /// </summary>
        public bool IsHoldingForStateBaselines => stateBaselineHoldActive;

        /// <summary>
        /// Starts the post-release hold: the loading overlay with this status
        /// and the local keeper's control off. Refused while the pre-intro
        /// barrier still owns time and control, and before the game has started
        /// with a spawned keeper. Repeating it only updates the status.
        /// </summary>
        public bool BeginStateBaselineHold(string status)
        {
            if (stateBaselineHoldActive)
            {
                SetStateBaselineHoldStatus(status);
                return true;
            }
            if (isWaitingForSync || !MainGame.game_started)
                return false;
            var character = MainGame.me?.player_char;
            if (MainGame.me?.player == null || character == null)
                return false;

            stateBaselineHoldActive = true;
            stateBaselineHoldCharacter = null;
            try
            {
                if (character.control_enabled)
                {
                    WriteStateBaselineHoldControl(character, false);
                    stateBaselineHoldCharacter = character;
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not disable control for the baseline hold: {ex.Message}");
            }
            CreateSyncOverlay();
            UpdateStatusText(status);
            CoopMod.Logger.LogInfo("[GameLoadSync] Holding play for the starting world data");
            return true;
        }

        private void WriteStateBaselineHoldControl(BaseCharacterComponent character, bool enabled)
        {
            writingStateBaselineHoldControl = true;
            try
            {
                character.control_enabled = enabled;
            }
            finally
            {
                writingStateBaselineHoldControl = false;
            }
        }

        /// <summary>
        /// Every write of a keeper's control: one that takes the held keeper's
        /// control during the hold, and is not the hold's own, belongs to a
        /// scene or another owner, which then also gives it back.
        /// </summary>
        internal void ObserveCharacterControlWrite(BaseCharacterComponent character, bool enabled)
        {
            if (enabled || !stateBaselineHoldActive || writingStateBaselineHoldControl ||
                stateBaselineHoldCharacter == null ||
                !ReferenceEquals(character, stateBaselineHoldCharacter))
                return;
            stateBaselineHoldCharacter = null;
            CoopMod.Logger.LogInfo(
                "[GameLoadSync] Something else took the player's control during the baseline hold; " +
                "the hold leaves it to that owner");
        }

        /// <summary>Updates the hold's status text. Does nothing when no hold is active.</summary>
        public void SetStateBaselineHoldStatus(string status)
        {
            if (stateBaselineHoldActive)
                UpdateStatusText(status, log: false);
        }

        /// <summary>
        /// Ends the hold: gives control back to the keeper it disabled, and only
        /// if that keeper is still the live one and still off, then hides the
        /// overlay unless the load barrier or a save transfer is showing it.
        /// Safe to repeat and safe when no hold began.
        /// </summary>
        public void EndStateBaselineHold()
        {
            if (!stateBaselineHoldActive)
                return;
            stateBaselineHoldActive = false;
            object held = stateBaselineHoldCharacter;
            stateBaselineHoldCharacter = null;
            try
            {
                var current = MainGame.me?.player_char;
                if (held != null && ReferenceEquals(held, current) && !current.control_enabled)
                {
                    WriteStateBaselineHoldControl(current, true);
                    CoopMod.Logger.LogInfo("[GameLoadSync] Player control restored after the baseline hold");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[GameLoadSync] Could not restore control after the baseline hold: {ex.Message}");
            }
            if (!isWaitingForSync && !saveTransferPresentationActive)
            {
                RestoreNativeLoadingLabel();
                HideSyncOverlay();
            }
        }

#if !CONNECTED_CAMPAIGN_HOST_STARTUP
        private partial void SetPreHandoffFallbackPlayerControlEnabled(
            MainGame expectedGame, object expectedPlayer, object expectedPlayerCharacter)
        {
            if (expectedGame == null || !MainGame.game_started ||
                !ReferenceEquals(MainGame.me, expectedGame) || expectedPlayer == null ||
                expectedPlayerCharacter == null ||
                !ReferenceEquals(expectedGame.player, expectedPlayer) ||
                !ReferenceEquals(expectedGame.player_char, expectedPlayerCharacter))
                return;

            expectedGame.player_char.control_enabled = true;
        }
#endif
        
        /// <summary>
        /// Check if we're currently blocking the intro.
        /// </summary>
        public bool IsIntroBlocked => introBlocked;
        
        /// <summary>
        /// Create the sync overlay UI.
        /// </summary>
        private void CreateSyncOverlay()
        {
            if (syncOverlay != null)
            {
                syncOverlay.SetActive(true);
                return;
            }
            
            try
            {
                // Find the UI root
                UIRoot uiRoot = NGUITools.FindInParents<UIRoot>(GUIElements.me?.gameObject);
                if (uiRoot == null)
                {
                    uiRoot = UnityEngine.Object.FindObjectOfType<UIRoot>();
                }
                
                if (uiRoot == null)
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] Could not find UIRoot for sync overlay");
                    return;
                }
                
                // Create overlay container
                syncOverlay = new GameObject("GameLoadSyncOverlay");
                syncOverlay.transform.SetParent(uiRoot.transform, false);
                syncOverlay.layer = uiRoot.gameObject.layer;
                syncUiRoot = uiRoot;
                
                // Add a panel for rendering
                UIPanel panel = syncOverlay.AddComponent<UIPanel>();
                panel.depth = 1000; // On top of everything
                
                // Create a dark background
                GameObject bgObj = new GameObject("Background");
                bgObj.transform.SetParent(syncOverlay.transform, false);
                bgObj.layer = syncOverlay.layer;
                
                syncBackground = bgObj.AddComponent<UISprite>();
                syncBackground.atlas = NGUITools.FindInParents<UISprite>(GUIElements.me?.gameObject)?.atlas;
                syncBackground.spriteName = "pixel"; // Simple solid sprite
                syncBackground.color = new Color(0, 0, 0, 0.85f);
                syncBackground.width = Screen.width;
                syncBackground.height = Screen.height;
                syncBackground.depth = 0;
                
                // Create status label
                GameObject labelObj = new GameObject("StatusLabel");
                labelObj.transform.SetParent(syncOverlay.transform, false);
                labelObj.layer = syncOverlay.layer;
                
                statusLabel = labelObj.AddComponent<UILabel>();
                
                // Try to find a font from the game
                UILabel existingLabel = UnityEngine.Object.FindObjectOfType<UILabel>();
                if (existingLabel != null)
                {
                    statusLabel.trueTypeFont = existingLabel.trueTypeFont;
                    statusLabel.bitmapFont = existingLabel.bitmapFont;
                }
                
                statusLabel.fontSize = 28;
                statusLabel.color = Color.white;
                statusLabel.alignment = NGUIText.Alignment.Center;
                statusLabel.overflowMethod = UILabel.Overflow.ShrinkContent;
                statusLabel.width = 900;
                statusLabel.height = 44;
                statusLabel.depth = 1;
                statusLabel.text = "Synchronizing";
                PositionStatusLabelUnderLoadingBar();
                UpdateOverlayBackground();
                RenderStatusText();
                
                CoopMod.Logger.LogInfo("[GameLoadSync] Sync overlay created");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[GameLoadSync] Error creating sync overlay: {ex.Message}");
            }
        }
        
        private void UpdateStatusText(string text)
        {
            UpdateStatusText(text, log: true);
        }

        private void UpdateStatusText(string text, bool log)
        {
            statusBaseText = string.IsNullOrEmpty(text) ? "Synchronizing" : text;
            statusStartedAt = Time.realtimeSinceStartup;
            loadingIndicatorStep = 0;
            nextStatusRenderTime = Time.realtimeSinceStartup + LoadingIndicatorIntervalSeconds;
            RenderStatusText();

            if (log)
                CoopMod.Logger.LogInfo($"[GameLoadSync] Status: {statusBaseText}");
        }

        private void RenderStatusText()
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            string role = online?.IsHost == true ? "Host: " :
                online?.IsOnlineCoopEnabled == true ? "Client: " : string.Empty;
            float started = loadStartedAt > 0f ? loadStartedAt : statusStartedAt;
            float elapsed = Time.realtimeSinceStartup - started;
            string elapsedSuffix = elapsed >= 10f
                ? " (" + FormatElapsed(elapsed) + ")" : string.Empty;
            string text = role + statusBaseText +
                new string('.', loadingIndicatorStep) + elapsedSuffix;

            if (statusLabel != null)
                statusLabel.text = text;

            // Push the same status to the native loading bar's label so players
            // see live sync progress on the actual loading screen (instead of
            // the static localized "Loading" string).
            if (nativeLoadingLabel != null)
                nativeLoadingLabel.text = text;
        }

        private static string FormatElapsed(float seconds)
        {
            int total = (int)Mathf.Max(0f, seconds);
            if (total < 60) return total + "s";
            if (total < 3600)
                return (total / 60) + "m " + (total % 60).ToString("00") + "s";
            return (total / 3600) + "h " + ((total % 3600) / 60).ToString("00") + "m";
        }

        private void UpdateOverlayBackground()
        {
            if (syncBackground == null)
                return;

            bool nativeLoadingVisible = LoadingGUI.is_shown;
            Color color = syncBackground.color;
            color.a = nativeLoadingVisible ? 0f : 0.85f;
            syncBackground.color = color;
        }

        private void PositionStatusLabelUnderLoadingBar()
        {
            if (statusLabel == null || statusLabel.transform == null)
                return;

            Transform labelParent = statusLabel.transform.parent;
            if (labelParent == null)
                return;

            Vector3 position;
            if (!TryGetLoadingBarStatusPosition(labelParent, out position))
                position = GetFallbackLoadingStatusPosition();

            statusLabel.transform.localPosition = position;
        }

        private bool TryGetLoadingBarStatusPosition(Transform targetParent, out Vector3 localPosition)
        {
            localPosition = Vector3.zero;

            LoadingGUI loading = GUIElements.me?.loading;
            GameObject progressBar = loading?.progress_bar_go;
            if (progressBar == null || !LoadingGUI.is_shown)
                return false;

            UIWidget[] widgets = progressBar.GetComponentsInChildren<UIWidget>(true);
            if (widgets == null || widgets.Length == 0)
                return false;

            bool foundBounds = false;
            float minX = 0f;
            float maxX = 0f;
            float minY = 0f;

            for (int i = 0; i < widgets.Length; i++)
            {
                UIWidget widget = widgets[i];
                if (widget == null)
                    continue;

                Vector3[] corners = widget.worldCorners;
                if (corners == null || corners.Length < 4)
                    continue;

                for (int cornerIndex = 0; cornerIndex < 4; cornerIndex++)
                {
                    Vector3 localCorner = targetParent.InverseTransformPoint(corners[cornerIndex]);

                    if (!foundBounds)
                    {
                        minX = maxX = localCorner.x;
                        minY = localCorner.y;
                        foundBounds = true;
                    }
                    else
                    {
                        minX = Mathf.Min(minX, localCorner.x);
                        maxX = Mathf.Max(maxX, localCorner.x);
                        minY = Mathf.Min(minY, localCorner.y);
                    }
                }
            }

            if (!foundBounds)
                return false;

            localPosition = new Vector3((minX + maxX) * 0.5f, minY - LoadingStatusBelowBarOffset, 0f);
            return true;
        }

        private Vector3 GetFallbackLoadingStatusPosition()
        {
            UIRoot uiRoot = syncUiRoot ?? NGUITools.FindInParents<UIRoot>(GUIElements.me?.gameObject);
            if (uiRoot == null)
                uiRoot = UnityEngine.Object.FindObjectOfType<UIRoot>();
            int manualHeight = uiRoot != null ? uiRoot.manualHeight : 800;
            if (manualHeight <= 0)
                manualHeight = 800;

            return new Vector3(0f, manualHeight * LoadingStatusFallbackYRatio, 0f);
        }
        
        private void HideSyncOverlay()
        {
            if (syncOverlay != null)
            {
                syncOverlay.SetActive(false);
            }
        }

        /// <summary>Whether our fallback overlay is currently on screen.</summary>
        private bool IsOverlayVisible => syncOverlay != null && syncOverlay.activeSelf;
        
        /// <summary>
        /// Reset the sync state when returning to main menu.
        /// </summary>
        public void ResetSyncState()
        {
            ResetPartyLoadingHold();
            EndStateBaselineHold();
            ResetWorldEntryPreparation();
            GraveyardKeeperCoop.Patches.IntroSyncPatch.ResetState();
            CosmeticsSync.Instance?.CompleteLoadingSynchronization();
            isWaitingForSync = false;
            localPlayerReady = false;
            introBlocked = false;
            isInIntroPhase = false;
            readyPlayers.Clear();
            preparedPlayers.Clear();
            worldEntryPrepareSent = false;
            worldEntryPrepareReceived = false;
            worldEntryReleaseSent = false;
            nextWorldEntryBarrierRetryAt = 0f;
            hasSyncedThisSession = false;
            postLoadWarmupInProgress = false;
            pendingIntroCallback = null;
            AllowLoadingHide = true;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            saveTransferPresentationActive = false;
            saveTransferProgress = 0f;
            reuseTransferLoadingScreenForNextShow = false;
            pendingHideCallbacks.Clear();
            loadStartedAt = 0f;
            lastObservedHostPhase = null;
            ClearHostLoadStatus();
            RestoreNativeLoadingLabel();
            HideSyncOverlay();

            CoopMod.Logger.LogInfo("[GameLoadSync] Sync state reset");
        }

        /// <summary>
        /// Called by LoadingGuiSyncPatch when the base game tries to hide the
        /// loading bar while sync is still in progress. We hold onto the
        /// callback so FinishStartingGameplay can fire it after our overlay drops.
        /// </summary>
        public void StashPendingHideCallback(GJCommons.VoidDelegate callback)
        {
            // The base game only calls Hide after its own load completes, so
            // the first time we see this is the moment we transition from
            // "base game owns the loading bar" to "sync owns the loading bar".
            if (!ownsLoadingBar)
            {
                ownsLoadingBar = true;
                syncBarStartedAt = Time.realtimeSinceStartup;
                CoopMod.Logger.LogInfo("[GameLoadSync] Native load complete — taking ownership of loading bar for sync progress");
            }

            if (callback == null)
                return;

            pendingHideCallbacks.Add(callback);
        }

        private void FlushPendingHideCallbacks(object cycle)
        {
            if (pendingHideCallbacks.Count == 0)
                return;

            // Snapshot then clear before invoking — a callback might re-enter Hide.
            var callbacks = pendingHideCallbacks.ToArray();
            pendingHideCallbacks.Clear();
            for (int i = 0; i < callbacks.Length; i++)
            {
                if (!IsCurrentWorldEntryCycle(cycle) ||
                    !IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                    return;
                try { callbacks[i]?.TryInvoke(); }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[GameLoadSync] Pending hide callback threw: {ex.Message}");
                }
                // Both successful and throwing callbacks can re-enter teardown
                // or retire the enrolled source while the cycle remains same.
                if (!IsCurrentWorldEntryCycle(cycle) ||
                    !IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                    return;
            }
        }
        
        /// <summary>
        /// Check if we're currently waiting for sync.
        /// </summary>
        public bool IsWaitingForSync => isWaitingForSync;
        
        /// <summary>
        /// Check if local player is ready.
        /// </summary>
        public bool IsLocalPlayerReady => localPlayerReady;
        
        /// <summary>
        /// Check if we're in the intro cutscene phase (between ShowIntro and leaving sync).
        /// Used by DialogueSync to know if we should sync dialogue regardless of distance.
        /// Used by OnlineCoopManager to ENABLE position sync during intro (so remote player
        /// follows teleports and remains visible during the cutscene with the red-eyed ghost).
        /// </summary>
        public bool IsInIntroPhase => isInIntroPhase;
        
        /// <summary>
        /// Mark the start of the intro phase. Called when player spawns in online coop.
        /// During intro phase, position sync is ENABLED so remote player follows teleports
        /// and both players are visible together during the intro cutscene.
        /// </summary>
        public void StartIntroPhase()
        {
            isInIntroPhase = true;
            CoopMod.Logger.LogInfo("[GameLoadSync] Intro phase STARTED - IsInIntroPhase is now TRUE");
        }
        
        /// <summary>
        /// Mark the end of the intro phase. Called when the intro animation finishes.
        /// This allows position syncing to resume.
        /// </summary>
        public void EndIntroPhase()
        {
            isInIntroPhase = false;
            Network.OnlineCoopManager.Instance?.EndRedEyeIntroFormation(
                "intro phase ended");
            CoopMod.Logger.LogInfo("[GameLoadSync] Intro phase ENDED - IsInIntroPhase is now FALSE");
            PromoteMissedHostWorldEntry("opening intro ended");
        }
    }
}
