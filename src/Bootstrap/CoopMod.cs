using System;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop
{
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_LOADER_VERSION)]
    public class CoopMod : BaseUnityPlugin
    {
        internal static new ManualLogSource Logger;
        internal static CoopMod Instance;
        
        // Local co-op manager
        private GameObject localCoopManagerObj;
        
        // Online co-op manager
        private GameObject onlineCoopManagerObj;
        
        private void Awake()
        {
            Instance = this;
            Logger = base.Logger;
            // First, so the mod's own start reaches the host's log when this game joins one.
            ClientLogRelay.InstallCapture();
            // A38/L4: the host load's publication reports the bytes it decoded; the callee returns at
            // once while the legacy conversion switch is off.
            Multiplayer.LocalHostNativeReadCoordinator.NativeLoadedObserver =
                Multiplayer.LegacyConversionProduction.NoteNativeHostLoaded;
            Multiplayer.LocalHostNativeReadCoordinator.NativeConversionOnlyReadObserver =
                Multiplayer.LegacyConversionProduction.TryHandleConversionOnlyNativeRead;
            Multiplayer.LocalHostNativeReadCoordinator.NativeConversionOnlyReadCompletedObserver =
                Multiplayer.LegacyConversionProduction.CompleteConversionOnlyNativeRead;
            Multiplayer.LocalHostNativeReadCoordinator.NativeConversionOnlyReadFailureObserver =
                Multiplayer.LegacyConversionProduction.AbortConversionOnlyNativeRead;
            Multiplayer.LocalHostNativeReadCoordinator.NativeDecodedRootObserver =
                Multiplayer.LegacyConversionProduction.NoteNativeHostDecodedRoot;
            
            Logger.LogInfo($"Plugin {PluginInfo.PLUGIN_GUID} is loaded!");
            Logger.LogInfo($"Build: {System.IO.File.GetLastWriteTime(System.Reflection.Assembly.GetExecutingAssembly().Location):yyyy-MM-dd HH:mm:ss}");
            Logger.LogInfo("Graveyard Keeper already has UNET networking infrastructure!");
            
            // Initialize config
            ModConfig.InitConfig(base.Config);
            GraveyardKeeperCoop.Patches.SaveDiagnosticPatches.InitializeLoadProgress();
            // The multiplayer save lane follows the player's own setting, on by default.
            GraveyardKeeperCoop.Multiplayer.Persistence.HostCheckpointMultiMember.UseSetting(
                () => ModConfig.EnableMultiplayerTypedSave != null &&
                      ModConfig.EnableMultiplayerTypedSave.Value);
            SessionLogContext.InitializeProcess();
            // After the main thread is recorded: storage checks reuse answers
            // only on that thread.
            GraveyardKeeperCoop.Multiplayer.Persistence.PersistenceHotPathCache.Install();
            StateOwnershipPolicy.DiagnosticHook = diagnostic =>
                Logger.LogWarning(
                    $"[StateOwnership] Rejected unclassified " +
                    $"{diagnostic.Surface} key '{diagnostic.NormalizedKey}'");
            StateFieldManifest.DiagnosticSink = diagnostic =>
                Logger.LogWarning(
                    $"[StateFieldManifest] {diagnostic.Code} " +
                    $"{diagnostic.PayloadId}.{diagnostic.FieldName}: " +
                    diagnostic.Message);
            StateBoundaryCatalog.DiagnosticSink = diagnostic =>
                Logger.LogWarning(
                    $"[StateBoundaryCatalog] {diagnostic.Code} " +
                    $"{diagnostic.BoundaryId}: {diagnostic.Message}");
            StateFieldManifest.ReportInvalidPayloadsOnce();
            StateBoundaryCatalog.ReportInvalidBoundariesOnce();
            StateOwnershipPolicy.InventoryDiagnosticHook = diagnostic =>
                Logger.LogWarning(
                    $"[StateOwnership] {diagnostic.Key}");
            StateOwnershipPolicy.ReportInvalidPlayerGameResInventoryOnce();
            Logger.LogInfo(
                "[StateOwnership] " +
                StateFieldManifest.DescribeAllPayloads());
            Logger.LogInfo(
                "[StateOwnership] " +
                StateBoundaryCatalog.DescribeBoundaries());
            Logger.LogInfo(
                "[OpcodeOwnership] " +
                OpcodeOwnershipPolicy.DescribeCoverage());
            Logger.LogInfo(
                "[StateOwnership] " +
                StateOwnershipPolicy.DescribePlayerGameResInventory());
            StoryCatalogRuntime.Initialize();

            // Stores that repair themselves after a crash (moving torn or stranded
            // files aside) report each repair here; the sink must exist before the
            // startup recovery below runs.
            StoreRecoveryNotices.Sink = message => Logger.LogWarning(message);

            // Recover interrupted checkpoint publications before any campaign can
            // be selected. Bounded and non-destructive: ambiguous evidence is
            // preserved and only reported.
            try
            {
                string nativeSaveFolder = PlatformSpecific.GetSaveFolder();
                bool completed = CheckpointStartupRecovery.TryRun(nativeSaveFolder,
                    out CheckpointStartupRecoveryReport checkpointRecovery);
                if (!completed)
                {
                    Logger.LogWarning("[CheckpointRecovery] Startup recovery could not " +
                        "complete: " + checkpointRecovery.Describe());
                }
                else if (checkpointRecovery.HasWork)
                {
                    Logger.LogInfo("[CheckpointRecovery] " +
                        checkpointRecovery.Describe());
                }

                // Tidy old checkpoints once, on a worker, only after recovery has
                // completed (an interrupted publication keeps its revisions until
                // recovery has settled it).
                if (completed) CheckpointAutoRetentionHost.RequestAtStartup();
            }
            catch (Exception exception)
            {
                Logger.LogWarning("[CheckpointRecovery] Startup recovery failed: " +
                    exception.GetType().Name);
            }
            
            // Apply Harmony patches
            var harmony = new Harmony(PluginInfo.PLUGIN_GUID);
            harmony.PatchAll();

            // Observer camera ownership is an all-or-nothing native adapter.
            // Missing camera signatures leave ordinary local camera behavior
            // untouched and cannot abort the global PatchAll above.
            bool observerCameraReady =
                Patches.CutsceneSyncPatches.TryInstallObserverCameraHooks(
                    harmony,
                    out string observerCameraError);
            if (!observerCameraReady)
                Logger.LogWarning(
                    "[CutsceneSync] Remote observer camera unavailable: " +
                    observerCameraError);

            // Keep early world-origin observation independent from ordinary
            // native startup. Unsupported native metadata disables only the
            // future modern bootstrap prerequisite.
            bool originObserverReady = Patches.NativeBootstrapOriginPatches.TryInstall(
                harmony, out string originObserverError);
            if (!originObserverReady)
                Logger.LogWarning("[Bootstrap] Native world-origin observation unavailable: " +
                    originObserverError);

            // Keep this version-specific adapter separate from PatchAll so an
            // unsupported native compare body cannot stop local co-op startup.
            // Unrelated PatchAll failures still propagate normally.
            bool compareProtectionReady = Patches.PlayerParamCompareFlowPatches.TryInstall(
                harmony, out string compareInstallError);
            if (!compareProtectionReady)
                Logger.LogError("[OnlineCoop] Native compare reader protection unavailable: " +
                    compareInstallError);
            bool pureReaderProtectionReady = Patches.PlayerParamPureReadPatches.TryInstall(
                harmony, out string pureReaderInstallError);
            if (!pureReaderProtectionReady)
                Logger.LogError("[OnlineCoop] Native pure player-parameter reader protection unavailable: " +
                    pureReaderInstallError);

            Logger.LogInfo("Harmony patches applied");
            
            // Log all patched methods for debugging
            var patchedMethods = harmony.GetPatchedMethods().ToList();
            Logger.LogInfo($"Total patched methods: {patchedMethods.Count}");
            foreach (var method in patchedMethods)
            {
                Logger.LogInfo($"  - Patched {method.DeclaringType?.Name}.{method.Name}");
            }
            
            // Verify animation diagnostic patch targets
            try
            {
                Logger.LogInfo("[ANIM DIAG] Verifying patch targets...");
                var bccType = typeof(BaseCharacterComponent);
                Logger.LogInfo($"[ANIM DIAG] BaseCharacterComponent type found: {bccType.FullName}");
                
                var setAnimState = AccessTools.Method(bccType, "SetAnimationState");
                Logger.LogInfo($"[ANIM DIAG] SetAnimationState: {(setAnimState != null ? setAnimState.ToString() : "NOT FOUND")}");
                
                var setGlobalInt = AccessTools.Method(bccType, "SetGlobalState", new[] { typeof(int) });
                Logger.LogInfo($"[ANIM DIAG] SetGlobalState(int): {(setGlobalInt != null ? setGlobalInt.ToString() : "NOT FOUND")}");
                
                var setToolGfx = AccessTools.Method(bccType, "SetToolGraphics", new[] { typeof(int) });
                Logger.LogInfo($"[ANIM DIAG] SetToolGraphics(int): {(setToolGfx != null ? setToolGfx.ToString() : "NOT FOUND")}");
                
                var onStartWalk = AccessTools.Method(bccType, "OnStartWalking");
                Logger.LogInfo($"[ANIM DIAG] OnStartWalking: {(onStartWalk != null ? onStartWalk.ToString() : "NOT FOUND")}");
                
                var onStopped = AccessTools.Method(bccType, "OnStopped");
                Logger.LogInfo($"[ANIM DIAG] OnStopped: {(onStopped != null ? onStopped.ToString() : "NOT FOUND")}");
                
                var tcType = typeof(ToolComponent);
                Logger.LogInfo($"[ANIM DIAG] ToolComponent type found: {tcType.FullName}");
                
                var useTool = AccessTools.Method(tcType, "UseTool");
                Logger.LogInfo($"[ANIM DIAG] UseTool: {(useTool != null ? useTool.ToString() : "NOT FOUND")}");
                
                var useCurrent = AccessTools.Method(tcType, "UseCurrentTool");
                Logger.LogInfo($"[ANIM DIAG] UseCurrentTool: {(useCurrent != null ? useCurrent.ToString() : "NOT FOUND")}");
                
                var animEvent = AccessTools.Method(tcType, "AnimationEventAction");
                Logger.LogInfo($"[ANIM DIAG] AnimationEventAction: {(animEvent != null ? animEvent.ToString() : "NOT FOUND")}");
                
                // Check if patches were actually applied to these methods
                if (setAnimState != null)
                {
                    var patchInfo = Harmony.GetPatchInfo(setAnimState);
                    Logger.LogInfo($"[ANIM DIAG] SetAnimationState patch info: prefixes={patchInfo?.Prefixes?.Count ?? 0}, postfixes={patchInfo?.Postfixes?.Count ?? 0}");
                }
                if (setGlobalInt != null)
                {
                    var patchInfo = Harmony.GetPatchInfo(setGlobalInt);
                    Logger.LogInfo($"[ANIM DIAG] SetGlobalState(int) patch info: prefixes={patchInfo?.Prefixes?.Count ?? 0}, postfixes={patchInfo?.Postfixes?.Count ?? 0}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError($"[ANIM DIAG] Verification failed: {ex}");
            }
            
            // Initialize Local Co-op if enabled
            if (ModConfig.EnableLocalCoop.Value)
            {
                InitializeLocalCoop();
                Logger.LogInfo("Note: Local co-op will only activate when game is started from multiplayer menu");
            }
            // Note: ModConfig.IsHost is a legacy config setting for local co-op mode
            // For online multiplayer, host status is determined by SteamLobbyManager when creating/joining lobbies
            
            // Always initialize Online Co-op Manager for network multiplayer
            string compareProtectionError = string.Empty;
            bool compareProtectionInstalled = compareProtectionReady &&
                Patches.PlayerParamCompareFlowPatches.ValidateInstalled(
                    out compareProtectionError);
            string pureReaderProtectionError = string.Empty;
            bool pureReaderProtectionInstalled = pureReaderProtectionReady &&
                Patches.PlayerParamPureReadPatches.ValidateInstalled(
                    out pureReaderProtectionError);
            if (!compareProtectionInstalled || !pureReaderProtectionInstalled)
            {
                string protectionError = !compareProtectionInstalled
                    ? (compareProtectionReady ? compareProtectionError : compareInstallError)
                    : (pureReaderProtectionReady
                        ? pureReaderProtectionError : pureReaderInstallError);
                Logger.LogError("[OnlineCoop] Refusing initialization: " + protectionError);
                return;
            }
            InitializeOnlineCoop();
        }
        
        /// <summary>
        /// Initialize local co-op system
        /// </summary>
        private void InitializeLocalCoop()
        {
            Logger.LogInfo("=== LOCAL CO-OP MODE ENABLED ===");
            Logger.LogInfo("Local co-op will activate when you start a game from the multiplayer menu");
            
            // Create LocalCoopManager GameObject
            localCoopManagerObj = new GameObject("LocalCoopManager");
            DontDestroyOnLoad(localCoopManagerObj);
            localCoopManagerObj.AddComponent<LocalCoopManager>();
            
            Logger.LogInfo("LocalCoopManager initialized");
        }
        
        /// <summary>
        /// Initialize online co-op system for network multiplayer
        /// </summary>
        private void InitializeOnlineCoop()
        {
            Logger.LogInfo("=== ONLINE CO-OP MANAGER INITIALIZATION ===");
            
            // Create every persistent online subsystem up front so EnableSync calls cannot silently no-op.
            onlineCoopManagerObj = CreatePersistentComponent<OnlineCoopManager>("OnlineCoopManager").gameObject;

            CreatePersistentComponent<Multiplayer.GameLoadSync>("GameLoadSync");
            CreatePersistentComponent<Multiplayer.DialogueSync>("DialogueSync");
            CreatePersistentComponent<Multiplayer.GameTimeSync>("GameTimeSync");
            CreatePersistentComponent<Multiplayer.WGODestructionSync>("WGODestructionSync");
            CreatePersistentComponent<Multiplayer.WGOStateSync>("WGOStateSync");
            CreatePersistentComponent<Multiplayer.WGORegistry>("WGORegistry");
            CreatePersistentComponent<Multiplayer.WeatherSync>("WeatherSync");
            CreatePersistentComponent<Multiplayer.PlayerParitySync>("PlayerParitySync");
            CreatePersistentComponent<Multiplayer.PlayerVisualSync>("PlayerVisualSync");
            CreatePersistentComponent<Multiplayer.NpcVisualSync>("NpcVisualSync");
            CreatePersistentComponent<Multiplayer.InventorySync>("InventorySync");
            CreatePersistentComponent<Multiplayer.CosmeticsSync>("CosmeticsSync");
            CreatePersistentComponent<Multiplayer.PlayerIdentificationColorSync>(
                "PlayerIdentificationColorSync");
            CreatePersistentComponent<Multiplayer.CraftSync>("CraftSync");
            CreatePersistentComponent<Multiplayer.WorkIndicatorSync>("WorkIndicatorSync");
            CreatePersistentComponent<Multiplayer.TechSync>("TechSync");
            CreatePersistentComponent<Multiplayer.QuestSync>("QuestSync");
            CreatePersistentComponent<Multiplayer.ZoneNavSync>("ZoneNavSync");
            CreatePersistentComponent<Multiplayer.CombatSync>("CombatSync");
            CreatePersistentComponent<Multiplayer.SpawnSync>("SpawnSync");
            CreatePersistentComponent<Multiplayer.DungeonSync>("DungeonSync");
            CreatePersistentComponent<Multiplayer.WorkerSync>("WorkerSync");
            CreatePersistentComponent<Multiplayer.FishingSync>("FishingSync");
            CreatePersistentComponent<Multiplayer.FishingPresentationSync>("FishingPresentationSync");
            CreatePersistentComponent<Multiplayer.DLCSync>("DLCSync");
            CreatePersistentComponent<Multiplayer.LiveWGOTransformSync>("LiveWGOTransformSync");
            CreatePersistentComponent<Multiplayer.HostAuthorityInteractionSync>("HostAuthorityInteractionSync");
            CreatePersistentComponent<Multiplayer.JoinerProfileManager>("JoinerProfileManager");
            CreatePersistentComponent<Multiplayer.PlayerTradeManager>("PlayerTradeManager");
            CreatePersistentComponent<UI.NetworkDebugOverlay>("NetworkDebugOverlay");
            CreatePersistentComponent<UI.PingIndicator>("PingIndicator");
            if (Utils.FrameProfiler.Enabled)
            {
                CreatePersistentComponent<Utils.FrameProfilerStart>("FrameProfilerStart");
                CreatePersistentComponent<Utils.FrameProfilerEnd>("FrameProfilerEnd");
            }
            
            // Initialize Steam Rich Presence join flow
            Network.SteamJoinFlow.Init();
            Network.SteamJoinFlow.OnJoinRequested += OnSteamJoinRequested;

            // Initialize host-save-list mirror sync (clients see host's save list in lobby)
            Network.HostSaveListSync.Init();
            
            Logger.LogInfo("Online co-op subsystems initialized - they will activate when joining online multiplayer");
        }

        private T CreatePersistentComponent<T>(string objectName) where T : Component
        {
            T existing = FindObjectOfType<T>();
            if (existing != null)
            {
                DontDestroyOnLoad(existing.gameObject);
                return existing;
            }

            var obj = new GameObject(objectName);
            DontDestroyOnLoad(obj);
            return obj.AddComponent<T>();
        }
        
        /// <summary>
        /// Called when someone requests to join via Steam overlay "Join Game" button
        /// </summary>
        private void OnSteamJoinRequested(string connectToken, Steamworks.CSteamID friend)
        {
            Logger.LogInfo($"[CoopMod] Steam join requested: token={connectToken}, friend={friend}");

            // A newer Join Game replaces any earlier lobby lookup, even when this
            // one is refused below, so the earlier host's answer cannot start a join.
            Network.SteamP2PManager.CancelPendingLobbyLookup();

            // Parse the connect token to get host ID
            var hostId = Network.SteamJoinFlow.ParseConnectToken(connectToken);
            if (hostId == Steamworks.CSteamID.Nil)
            {
                Logger.LogWarning("[CoopMod] Invalid connect token, cannot join");
                return;
            }
            
            // Get the friend's name for logging
            string friendName = Steamworks.SteamFriends.GetFriendPersonaName(friend);
            Logger.LogInfo($"[CoopMod] Steam Rich Presence join: Joining {friendName}'s game (host: {hostId})");

            string dlcRequirements = Steamworks.SteamFriends.GetFriendRichPresence(friend, Network.SteamLobbyManager.LobbyDataDLC);
            if (!Network.SteamLobbyManager.TryValidateDLCRequirements(dlcRequirements, out string dlcRejectMessage))
            {
                Logger.LogWarning($"[CoopMod] Steam Rich Presence join blocked by DLC requirements: {dlcRejectMessage}");
                if (GUIElements.me != null && GUIElements.me.dialog != null)
                {
                    GUIElements.me.dialog.OpenOK(dlcRejectMessage);
                }
                return;
            }

            // Directly request lobby info from host and join
            // No need to open menu or show invitation - just connect!
            Network.SteamP2PManager.Instance?.RequestLobbyFromHost(hostId);
        }

        private void Update()
        {
            long __profStart = Utils.FrameProfiler.BeginSection();
            try { UpdateInternal(); }
            finally { Utils.FrameProfiler.EndSection("CoopMod.Update", __profStart); }
        }

        private void UpdateInternal()
        {
            // Bound the received-save read and its exact pre-map handoff wait
            // even while game time is paused.
            Multiplayer.ReceivedSaveNativeReadCoordinator.Update();
            Multiplayer.ReceivedSaveNativeReadCoordinator.UpdatePostHandoffMapWait();
            Multiplayer.LocalHostNativeReadCoordinator.Update();
            Multiplayer.LegacyConversionProduction.Tick();

            // Process incoming P2P messages every frame
            // This allows us to receive invite notifications in real-time
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.Update();
            }

            Network.SteamLobbyManager.Instance.Update();
            Network.HostSaveListSync.Tick();

            // Process incoming chat sync messages
            Multiplayer.LobbyChatSync.ProcessIncomingMessages();

            // Retry joiner save requests if the initial request packet was lost.
            Multiplayer.SaveTransferManager.UpdateRetry();

            // HUD, clock and Bishop arrival left behind by prologue scenes that
            // played in another player's game.
            Patches.ProloguePresentationRelease.Tick();
            // Host: log why running joins would be refused; set a missed in-world mark.
            Network.RunningJoinAdmissionWatch.Tick();
            // Other players' footsteps, with distance volume.
            Multiplayer.RemoteFootsteps.Tick();
            // Other players' deaths play their dying animation.
            Multiplayer.RemoteDyingPresentation.Tick();
        }

        private void OnApplicationQuit()
        {
            // Unity sends this before it destroys any object, while the game's
            // SteamManager still runs. Only the live plugin owns the process-wide
            // services this releases.
            if (ReferenceEquals(Instance, this))
                PluginShutdown.Run("quit");
        }

        private void OnDestroy()
        {
            try
            {
                Multiplayer.SaveTransferManager.RetireReceivedNativeWorldForLifecycleTeardown();
                Network.SteamP2PManager.ShutdownCheckpointTransferRuntime();
            }
            finally
            {
                Network.SteamJoinFlow.OnJoinRequested -= OnSteamJoinRequested;
                // A no-op after a quit; releases the services when the plugin is
                // destroyed without one, such as a development reload.
                if (ReferenceEquals(Instance, this))
                    PluginShutdown.Run("destroy");
            }
        }
    }
    
}
