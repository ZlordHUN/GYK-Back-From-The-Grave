using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Synchronizes FlowScript cutscenes between online co-op players.
    ///
    /// Problem: When one player's actions trigger a FlowScript (e.g., digging up Gerry's grave
    /// triggers his cutscene), only that player sees it. The remote player sees nothing.
    ///
    /// Solution: Intercept FlowScript creation plus events dispatched into already
    /// running global/WGO graphs, then promote the pending source when vanilla
    /// actually shows its cinematic letterbox. Craft completion and WGO zero-HP
    /// scripts can still be announced immediately because those triggers are
    /// authoritative. Nearby peers observe the initiator; only known global
    /// cutscenes run a second local presentation.
    ///
    /// Context flags ensure we only sync FlowScripts triggered by:
    /// - CraftComponent.ProcessFinishedCraft → end_script (e.g., grave digging → Gerry)
    /// - WorldGameObject.DoZeroHPActivity → script_after_hp_0 (e.g., destroying an object)
    ///
    /// Story graphs are never replayed merely to reproduce presentation because doing
    /// so would execute their quest, item, and world mutations twice.
    /// </summary>
    [HarmonyPatch]
    public static partial class CutsceneSyncPatches
    {
        /// <summary>
        /// Re-entry guard: set when we are executing a FlowScript received from the remote player.
        /// Prevents the prefix from broadcasting it back (infinite loop).
        /// </summary>
        private static int processingRemoteDepth;

        /// <summary>
        /// Context flag: true only while inside ProcessFinishedCraft or DoZeroHPActivity.
        /// Only FlowScripts triggered within these contexts are synced.
        /// </summary>
        private static int syncableContextDepth;

        internal struct SyncableContextState
        {
            public SyncableContextState(int previousDepth)
            {
                PreviousDepth = previousDepth;
                Entered = true;
            }

            public int PreviousDepth { get; }
            public bool Entered { get; }
        }

        private const float CUTSCENE_ACTIVATION_DISTANCE = 350f;
        // A scene already running is joined only by walking up to the player
        // running it: within this distance (about two tiles) of that player.
        // CUTSCENE_ACTIVATION_DISTANCE still decides who takes part when the
        // scene starts. In a live test a player 349 units away, in the house
        // yard, was pulled into the donkey's scene at the morgue.
        private const float LIVE_JOIN_DISTANCE = 200f;
        // Set while the periodic check tries to join a running scene.
        private static bool joiningRunningScene;
        private const float DEFERRED_CUTSCENE_TIMEOUT = 90f;
        private const float COMPLETED_DEFERRED_CUTSCENE_TTL = 180f;
        private const int MAX_COMPLETED_DEFERRED_CUTSCENES = 128;
        private const float LOCAL_SYNCED_CUTSCENE_TTL = 180f;
        private const float REMOTE_CUTSCENE_SESSION_TIMEOUT = 180f;
        private const float CUTSCENE_ORIGIN_MATCH_TOLERANCE = 24f;
        private const float DEFERRED_FAST_FORWARD_STEP_TIMEOUT = 2f;
        private const float DEFERRED_FAST_FORWARD_STEP_DELAY = 0.08f;
        // Most flow nodes execute synchronously. A modest attribution window covers
        // short movement/fade preambles; an active dialogue keeps its own candidate
        // alive because the player may leave a bubble open indefinitely.
        private const float CINEMATIC_CANDIDATE_TTL = 15f;
        private const float LOCAL_ACTOR_COMPLETION_SETTLE_SECONDS = 0.25f;
        private const float LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS = 12f;
        private const float FIRST_BURIAL_CUTSCENE_HANDOFF_SECONDS = 2f;
        private const int MAX_DEFERRED_DIALOGUE_OPS = 64;
        private const int MAX_ACTOR_BINDING_DIAGNOSTICS = 16;
        private const int MAX_GERRY_SIDE_EFFECT_DIAGNOSTICS = 16;
        private const int MAX_CONTROL_OWNERSHIP_DIAGNOSTICS = 16;
        private const string GERRY_DIG_UP_SCRIPT = "skull_spawn_after_dig";
        private const string FIRST_BURIAL_FOLLOWUP_QUEST =
            "ghost_come_after_1st_burial";
        private const string YORICK_FIRST_SLEEP_SCRIPT =
            "ghost_comes_after_players_sleep";
        private const string YORICK_PENDING_PLAYER_PARAM =
            "ghost_comes_2_home_after_1st_burial";
        private const string TALKING_SKULL_TAG = "talking_skull";
        private const string GERRY_RIVER_PENDING_PARAM =
            "on_showing_gerry_near_river";
        private const string GERRY_WGO_ID = "talking_skull";
        private const string GERRY_NPC_ID = "crafting_skull_3";
        private const string GERRY_DIG_QUEST_ID = "dig_graved_skull";
        private const string GERRY_PLAYER_TASK_ID = "player_gerry";
        private const string GERRY_FINAL_POINT_TAG = "skull_talk_before_donkey_3";
        private const string DONKEY_WGO_ID = "donkey";
        private const string DONKEY_CUSTOM_TAG = "donkey";
        private const string DONKEY_CEMETERY_POINT_TAG = "donkey_cemetery_point";
        private const string DONKEY_CEMETERY_ARRIVAL_EVENT = "on_came_to_cemetery";
        private const string DONKEY_FIRST_QUEST_ID = "go_to_talk_with_donkey_first_time";
        private const float GERRY_DIG_UP_PLAYER_WALK_SPEED = 1.4f;
        private const float GERRY_DIG_UP_CUTSCENE_SPEED_TIMEOUT = 90f;
        private static readonly Vector3 GERRY_DIG_UP_FINAL_WORLD_POS = new Vector3(3996f, -1374f, 0f);

        private static PendingRemoteCutscene pendingRemoteCutscene;
        // The last run number this machine put on its own scene start (frame 70); never reset.
        private static uint localCutsceneRunCounter;
        // The Gerry dig-up chain whose write helpers are running. The helpers take
        // no session, so the chain publishes its authorizing state here, restored
        // on exit, for the rechecks they make after a native spawn or event.
        private static PendingRemoteCutscene gerryWriteGuard;
        private static RemoteCutsceneSession remoteCutsceneSession;
        private static readonly Queue<DeferredDialogueOp> deferredCatchUpDialogueOps = new Queue<DeferredDialogueOp>();
        private static readonly HashSet<DeferredMenuLifetime>
            deferredCatchUpConsumedMenuGenerations =
                new HashSet<DeferredMenuLifetime>();
        private static PotentialCinematic recentPotentialCinematic;
        private static bool isGerryDigUpCutsceneActive;
        private static float gerryDigUpCutsceneStartedAt;
        private static bool hasGerryDigUpPreCutscenePlayerSpeed;
        private static float gerryDigUpPreCutscenePlayerSpeed = LazyConsts.PLAYER_SPEED;
        private static CSteamID deferredCatchUpSenderID = CSteamID.Nil;
        private static CharacterActorContext deferredCatchUpActor;
        private static string deferredCatchUpScriptName = "";
        private static int suppressedDeferredCatchUpDialogueCaptures;
        private static readonly ObserverCameraLeaseOwner observerCameraLeaseOwner =
            new ObserverCameraLeaseOwner();
        private static float suppressDisabledInteractionUntil;
        private static int cinematicPresentationCallDepth;
        private static int actorBindingDiagnosticCount;
        private static int gerrySideEffectDiagnosticCount;
        private static int controlOwnershipDiagnosticCount;
        private static bool postScopeCompletionDrainRequested;
        private static bool postScopeCompletionDrainCoroutineRunning;
        private static bool servicingPostScopeCompletionDrain;
        private static bool deferredQuestRepairPending;

        private struct DeferredMenuLifetime : System.IEquatable<DeferredMenuLifetime>
        {
            public DeferredMenuLifetime(ulong ownerSteamId, ulong generation)
            {
                OwnerSteamId = ownerSteamId;
                Generation = generation;
            }

            public ulong OwnerSteamId { get; }
            public ulong Generation { get; }

            public bool Equals(DeferredMenuLifetime other)
            {
                return OwnerSteamId == other.OwnerSteamId &&
                       Generation == other.Generation;
            }

            public override bool Equals(object obj)
            {
                return obj is DeferredMenuLifetime other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (OwnerSteamId.GetHashCode() * 397) ^
                           Generation.GetHashCode();
                }
            }
        }

        /// <summary>
        /// True only while this machine is running another player's FlowScript for
        /// presentation. Personal side effects from that mirror must not mutate the
        /// observing player's character state.
        /// </summary>
        internal static bool IsApplyingRemotePresentation =>
            processingRemoteDepth > 0 ||
            remoteCutsceneSession?.MirrorsLocalExecution == true ||
            HasActiveMirroredLocalCutsceneWithoutPruning();

        private sealed class PendingRemoteCutscene
        {
            public CSteamID SenderID;
            public CharacterActorContext Actor;
            public string ScriptName;
            public Vector3 OriginWorldPos;
            public byte Facing;
            public string OriginZoneId;
            public uint RunId;
            // The native world the authorizing session was admitted under. The
            // Gerry dig-up chain rechecks it, with the actor, before each write.
            public object WorldNamespace;
            public ulong WorldGeneration;
            // A player watching the scene live: the host's task event completes player_gerry, with its popup.
            public bool LeavesPlayerTaskToHostEvent;
            public float ReceivedAt;
            public bool RemoteCompleted;
            public bool ProgressionApplied;
            public bool FinalWorldStateApplied;
            public bool CampaignSideEffectsAuthorized;
            public readonly List<DeferredDialogueOp> BufferedDialogueOps = new List<DeferredDialogueOp>();
        }

        public sealed class CinematicPresentationCallState
        {
            internal int PreviousDepth;
            internal bool Restored;
        }

        private sealed class PotentialCinematic
        {
            public string ScriptName;
            public float StartedAt;
            public WorldGameObject OriginActor;
            public CutsceneCameraState PendingCameraState;
            public DialogueBranchCandidate DialogueBranch;
            public NativeFlowScriptLifetime NativeLifetime;
        }

        /// <summary>
        /// Subscribe to CutsceneSync network events. Called when online coop starts.
        /// </summary>
        public static void Enable()
        {
            ResetNativeFlowSession();
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCutsceneSyncReceived -= OnCutsceneSyncReceived;
                SteamP2PManager.Instance.OnCutsceneSyncReceived += OnCutsceneSyncReceived;
                SteamP2PManager.Instance.OnCutsceneCompleteReceived -= OnCutsceneCompleteReceived;
                SteamP2PManager.Instance.OnCutsceneCompleteReceived += OnCutsceneCompleteReceived;
                SteamP2PManager.Instance.OnCutsceneCameraReceived -= OnCutsceneCameraReceived;
                SteamP2PManager.Instance.OnCutsceneCameraReceived += OnCutsceneCameraReceived;
                SteamP2PManager.Instance.OnSceneTeleportReceived -= ReceiveSceneTeleportFrame;
                SteamP2PManager.Instance.OnSceneTeleportReceived += ReceiveSceneTeleportFrame;
                SteamP2PManager.Instance.OnSceneFacingReceived -= ReceiveSceneFacingFrame;
                SteamP2PManager.Instance.OnSceneFacingReceived += ReceiveSceneFacingFrame;
            }
            InstallSceneTeleportSeams();
            CoopMod.Logger.LogInfo("[CutsceneSync] Enabled");
        }

        internal static bool TryInstallObserverCameraHooks(
            Harmony harmony,
            out string error)
        {
            return ObserverCameraNativePatches.TryInstall(
                harmony,
                observerCameraLeaseOwner,
                typeof(CameraTools),
                out error);
        }

        /// <summary>
        /// Unsubscribe from network events. Called when online coop ends.
        /// </summary>
        public static void Disable()
        {
            ResetNativeFlowSession();
            ResetSceneTeleport();
            ResetSceneFacing();
            ResetSceneEndControls();
            DialogueBranchSyncPatches.Reset();
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCutsceneSyncReceived -= OnCutsceneSyncReceived;
                SteamP2PManager.Instance.OnCutsceneCompleteReceived -= OnCutsceneCompleteReceived;
                SteamP2PManager.Instance.OnCutsceneCameraReceived -= OnCutsceneCameraReceived;
                SteamP2PManager.Instance.OnSceneTeleportReceived -= ReceiveSceneTeleportFrame;
                SteamP2PManager.Instance.OnSceneFacingReceived -= ReceiveSceneFacingFrame;
            }
            bool remoteControlsRestored =
                remoteCutsceneSession?.IsParticipating == true;
            TerminateRemoteCutsceneSession(
                remoteCutsceneSession,
                "cutscene sync disabled",
                true);
            for (int i = localSyncedCutscenes.Count - 1;
                 i >= 0;
                i--)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.MirrorsRemoteExecution ||
                    (local.CompletionSent &&
                     !local.RemoteExecutionProtectionActive))
                    continue;

                AbortMirroredLocalCutscene(
                    local,
                    "cutscene sync disabled",
                    !remoteControlsRestored);
                if (local.PendingRemoteEngineCompletion)
                    local.PendingRemoteEngineTerminalCleanup = true;
                remoteControlsRestored = true;
            }
            ResetRetainedRemoteCutscenes();
            syncableContextDepth = 0;
            processingRemoteDepth = 0;
            pendingRemoteCutscene = null;
            remoteCutsceneSession = null;
            remoteNpcVisualTail = null;
            ResetCompletedDeferredCutscenes();
            localSyncedCutscenes.RemoveAll(
                local =>
                    !local.RemoteExecutionProtectionActive &&
                    !local.PendingRemoteEngineCompletion &&
                    local.PendingLocalCompletionCallback == null);
            recentPotentialCinematic = null;
            cinematicPresentationCallDepth = 0;
            actorBindingDiagnosticCount = 0;
            gerrySideEffectDiagnosticCount = 0;
            gerryWriteGuard = null;
            controlOwnershipDiagnosticCount = 0;
            suppressDisabledInteractionUntil = 0f;
            try
            {
                OnlineCoopManager.Instance?
                    .EndObservedCutsceneFollow("cutscene sync disabled");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Failed to end observed follow during " +
                    "disable: " + ex.Message);
            }
            ReleaseAllObservedControlLeases("cutscene sync disabled");
            try
            {
                EndDeferredCutsceneCatchUp("sync disabled");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Failed to end deferred catch-up during " +
                    "disable: " + ex.Message);
            }
            EndGerryDigUpCutsceneIfActive("sync disabled");
            DrainPendingLocalCompletionCallbacks();
            RequestPostScopeCompletionDrain();
            CoopMod.Logger.LogInfo("[CutsceneSync] Disabled");
        }

        #region Context Tracking — CraftComponent.ProcessFinishedCraft

        /// <summary>
        /// Set sync context before craft's end_script is processed.
        /// The 3 end_script branches inside ProcessFinishedCraft are:
        ///   "g:name"      → GS.RunFlowScript(name)                    [global]
        ///   "name:event"  → GS.RunFlowScript(name) + FireEvent(event) [global + event]
        ///   "plain_name"  → wgo.AttachFlowScript(name)                [WGO-attached]
        /// Our GS.RunFlowScript and AttachFlowScript prefixes will fire within this context.
        /// </summary>
        [HarmonyPatch(typeof(CraftComponent), "ProcessFinishedCraft")]
        [HarmonyPrefix]
        internal static void CraftFinished_Prefix(
            out SyncableContextState __state)
        {
            __state = EnterSyncableContext();
        }

        [HarmonyPatch(typeof(CraftComponent), "ProcessFinishedCraft")]
        [HarmonyFinalizer]
        internal static System.Exception CraftFinished_Finalizer(
            System.Exception __exception,
            SyncableContextState __state)
        {
            ExitSyncableContext(__state);
            return __exception;
        }

        #endregion

        #region Context Tracking — WorldGameObject.DoZeroHPActivity

        /// <summary>
        /// Set sync context before WGO zero-HP script runs.
        /// DoZeroHPActivity processes script_after_hp_0 with:
        ///   "g:name"      → GS.RunFlowScript(name)       [global]
        ///   "plain_name"  → wgo.AttachFlowScript(name)    [WGO-attached]
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        internal static void ZeroHP_Prefix(out SyncableContextState __state)
        {
            __state = EnterSyncableContext();
        }

        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyFinalizer]
        internal static System.Exception ZeroHP_Finalizer(
            System.Exception __exception,
            SyncableContextState __state)
        {
            ExitSyncableContext(__state);
            return __exception;
        }

        #endregion

        /// <summary>
        /// Decisions 93 and CI: the host logs its own copy of a lobby-host scene. Log only; it changes no effect and
        /// blocks no talk. Only the lobby host, in an online session, records it.
        /// </summary>
        private static void NoteHostLobbyHostRunStarted(string scriptName)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool hostRuns = online != null && online.IsOnlineCoopEnabled && online.IsHost &&
                !string.IsNullOrEmpty(scriptName) &&
                StoryCatalogRuntime.RequiresLobbyHostExecution(scriptName);
            if (hostRuns)
            {
                SceneStartApprovalGate.NoteHostRunStarted(
                    SteamUser.GetSteamID().m_SteamID,
                    StoryCatalogRuntime.CopyKeyOf(scriptName),
                    true,
                    line => CoopMod.Logger.LogInfo(line));
            }
        }

        /// <summary>
        /// Decisions 93 and CG (slice d-scene3b): the host's own run of a lobby-host scene, whatever branch starts it,
        /// goes into the run ledger. The ledger's live copy then answers a guest's request UnderWay. Returns the scene
        /// the ledger now holds, which the native completion ends, or null when nothing was recorded.
        /// </summary>
        private static string NoteHostOwnLobbyHostRunStarted(string scriptName)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost ||
                string.IsNullOrEmpty(scriptName) || !StoryCatalogRuntime.RequiresLobbyHostExecution(scriptName))
                return null;
            SceneStartApprovalGate.NoteHostRunStarted(
                SteamUser.GetSteamID().m_SteamID,
                StoryCatalogRuntime.CopyKeyOf(scriptName),
                true,
                line => CoopMod.Logger.LogInfo(line));
            return scriptName;
        }

        /// <summary>
        /// The host's own copy of a lobby-host scene reached its native completion. Ends the copy in the run ledger.
        /// </summary>
        private static void NoteHostOwnLobbyHostRunEnded(string scriptName)
        {
            if (!string.IsNullOrEmpty(scriptName))
                SceneStartApprovalGate.NoteRunEnded(SteamUser.GetSteamID().m_SteamID, StoryCatalogRuntime.CopyKeyOf(scriptName));
        }

        /// <summary>
        /// d-cov3c: a guest's own start of an open-route lobby-host scene. Its one open-start request goes to the host here,
        /// when the copy starts (plain talk included, with or without a broadcast), so a copy sends one request. Returns the
        /// scene the copy's end releases, or null for any other copy.
        /// </summary>
        private static string BeginOpenStartCopy(string scriptName, out byte[] startTokenNonce)
        {
            startTokenNonce = null;
            if (!Multiplayer.SceneStartSend.IsOpenStartRoute(scriptName))
                return null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || online.IsHost)
                return null;
            Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            if (!Multiplayer.SceneStartSend.TryAnnounceOpenStart(
                scriptName,
                MainGame.me?.player?.unique_id ?? 0L,
                position.x,
                position.y,
                position.z,
                GetLocalPlayerZoneId(),
                out startTokenNonce))
                return null;
            return scriptName;
        }

        /// <summary>
        /// Decision 116 (note GG, slice s-body3a): a guest's start of a reviewed object graph (body_spawn on body_spawn_o) asks the
        /// host for that object's write token. The graph runs at once on the guest; its reviewed writes wait for the host's answer.
        /// Nothing is sent on the host, outside a guest session, or for any other script or object.
        /// </summary>
        private static byte[] BeginObjectGraphAnnounce(string scriptName, WorldGameObject wgo)
        {
            if (wgo == null || !SceneObjectGraphs.IsStart(scriptName, wgo.obj_id))
                return null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || online.IsHost)
                return null;
            Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            return Multiplayer.SceneStartSend.TryAnnounceObjectGraph(
                wgo.unique_id,
                position.x,
                position.y,
                position.z,
                GetLocalPlayerZoneId(),
                out byte[] startTokenNonce) ? startTokenNonce : null;
        }

        /// <summary>
        /// Broadcast a FlowScript trigger AND a walk-to-me request so the remote player visibly walks
        /// over to the local digger instead of being teleported / left out of frame.
        /// </summary>
        private static LocalSyncedCutscene BroadcastSyncAndWalk(
            string scriptName,
            WorldGameObject seedActor = null)
        {
            var p2p = SteamP2PManager.Instance;
            if (p2p == null) return null;
            NoteHostLobbyHostRunStarted(scriptName);

            NpcVisualSync.Instance?.BeginLocalCutsceneActorSession(
                seedActor,
                $"FlowScript {scriptName}");

            Vector3 cutscenePos = Vector3.zero;
            byte facing = 0;
            string zoneId = "";
            bool hasOrigin = false;

            // Pull local player's position + facing so the remote can decide whether to join now
            // or defer until they enter the same area. The same values drive CutsceneWalkTo.
            try
            {
                var localPlayer = MainGame.me?.player;
                var character = MainGame.me?.player_char;
                if (localPlayer != null && character != null)
                {
                    cutscenePos = localPlayer.transform.position;
                    facing = (byte)character.anim_direction;
                    zoneId = GetLocalPlayerZoneId();
                    hasOrigin = true;
                }
                else
                {
                    CoopMod.Logger.LogWarning("[CutsceneSync] Could not capture local player pos/facing for scoped CutsceneSync");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Failed to capture scope for script '{scriptName}': {ex.Message}");
            }

            // One number per run: the finish of this run names it, so a late finish cannot end a later run.
            uint runId = CutsceneRunNumbers.Next(ref localCutsceneRunCounter);
            p2p.SendCutsceneSync(scriptName, cutscenePos, facing, zoneId, runId, lateJoin: false);

            if (hasOrigin)
            {
                p2p.SendCutsceneWalkTo(cutscenePos, facing);
            }

            PruneLocalSyncedCutscenes();
            return BeginPresentationShadow(RegisterLocalSyncedCutsceneEngine(
                scriptName,
                cutscenePos,
                zoneId,
                Time.realtimeSinceStartup,
                runId,
                TryCaptureLocalCompletionActor()));
        }

        #region FlowScript Intercept — GS.RunFlowScript

        /// <summary>
        /// Intercept global FlowScript execution.
        /// When GS.RunFlowScript is called inside a syncable context (craft completion or
        /// WGO zero HP), broadcast the script name to the remote player.
        ///
        /// This catches:
        /// - "g:name" end_scripts (after the "g:" prefix is stripped by the caller)
        /// - "name:event" end_scripts (the RunFlowScript(name) call; event is fired separately)
        /// - "g:name" script_after_hp_0 entries
        /// </summary>
        [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript))]
        [HarmonyPrefix]
        public static bool RunFlowScript_Prefix(
            string uscript_name,
            ref CustomFlowScript.OnFinishedDelegate on_finished,
            ref CustomFlowScript __result,
            out object __state)
        {
            __state = null;
            if (HostAuthorityInteractionSync.IsApplyingZeroHpMutation)
            {
                __result = null;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Suppressed host-side zero-HP presentation FlowScript \"{uscript_name}\"; " +
                    "the triggering player owns its presentation");
                return false;
            }

            if (GameTimeSync.Instance?
                    .TryConsumeSynchronizedFirstSleepStorySuppression(
                        uscript_name) == true)
            {
                __result = null;
                CoopMod.Logger.LogInfo(
                    "[CutsceneSync] Suppressed duplicate Yorick FlowScript " +
                    "during synchronized non-host wake");
                return false;
            }

            var onlineCoop = OnlineCoopManager.Instance;
            if (StoryCatalogRuntime.RequiresLobbyHostExecution(uscript_name) &&
                onlineCoop?.IsOnlineCoopEnabled == true &&
                !onlineCoop.IsHost)
            {
                // Decisions 89-92: the one approved call (the held start, under its one-use token) runs here.
                if (!Multiplayer.SceneStartSend.TryConsumeToken(uscript_name))
                {
                    // Flow_RunScript always invokes its immediate Out port after this
                    // call. Returning null suppresses only the child cutscene; the
                    // surrounding sleep graph can still finish normally on the client.
                    __result = null;

                    // A guest asks the host first (scene.start:v1). The child is held and runs only on an
                    // accepted answer, with the same On finished. Any other outcome drops it, as before.
                    HoldLobbyHostStartForGuest(uscript_name, on_finished);
                    return false;
                }

                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Running approved lobby-host FlowScript \"{uscript_name}\" under its one-use token");
            }

            if (processingRemoteDepth > 0)
            {
                StoryCatalogRuntime.ObserveFlowScriptStarted(
                    uscript_name,
                    "global",
                    remote: true);
                return true;
            }

            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return true;

            if (string.IsNullOrEmpty(uscript_name)) return true;

            StoryCatalogRuntime.ObserveFlowScriptStarted(
                uscript_name,
                "global",
                remote: false);

            // A player can enter the same zone shortly after the initiator. Once a
            // live session exists, do not start a second local copy of that script;
            // the player joins the initiator at the current cutscene position.
            if (remoteCutsceneSession != null &&
                string.Equals(
                    remoteCutsceneSession.ScriptName,
                    uscript_name,
                    System.StringComparison.OrdinalIgnoreCase) &&
                TryClaimExactRemoteDuplicateSuppression(
                    remoteCutsceneSession,
                    uscript_name))
            {
                __result = null;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Suppressed duplicate local FlowScript \"{uscript_name}\" while observing its remote live session");
                TryJoinRemoteCutsceneSession("matching local trigger", true);
                return false;
            }

            // Recorded before either branch, so the non-syncable run is in the ledger too (decision CG).
            string hostOwnLobbyScene = NoteHostOwnLobbyHostRunStarted(uscript_name);
            if (syncableContextDepth <= 0)
            {
                // Most story cutscenes begin from zone/global scripts rather than a
                // craft callback. Record the script now and promote it only if it
                // actually disables the player with cinematic bars. This detects
                // cutscenes generically without broadcasting every utility script.
                var lifetime = CreateNativeFlowScriptLifetime();
                lifetime.HostLedgerScene = hostOwnLobbyScene;
                lifetime.OpenStartScene = BeginOpenStartCopy(uscript_name, out lifetime.OpenStartTokenNonce);
                __state = lifetime;
                RecordPotentialCinematic(uscript_name, nativeLifetime: lifetime);
                return true;
            }

            recentPotentialCinematic = null;
            CoopMod.Logger.LogInfo($"[CutsceneSync] Local GS.RunFlowScript(\"{uscript_name}\") in sync context — broadcasting to remote");
            BeginGerryDigUpCutsceneIfNeeded(uscript_name, "local GS.RunFlowScript");
            var syncedLifetime = CreateNativeFlowScriptLifetime();
            syncedLifetime.HostLedgerScene = hostOwnLobbyScene;
            syncedLifetime.OpenStartScene = BeginOpenStartCopy(uscript_name, out syncedLifetime.OpenStartTokenNonce);
            __state = syncedLifetime;
            var localCutscene = BroadcastSyncAndWalk(uscript_name);
            EnsureOwnedSyncContextDialogue(uscript_name, localCutscene);
            BindPromotedNativeFlow(syncedLifetime, localCutscene);
            WrapCutsceneFinishedCallback(localCutscene, ref on_finished);
            return true;
        }

        #endregion

        #region FlowScript Intercept — WorldGameObject.AttachFlowScript

        /// <summary>
        /// Intercept WGO-attached FlowScript execution.
        /// When AttachFlowScript is called inside a syncable context, broadcast the script name.
        /// The triggering peer retains script ownership while nearby peers attach to the live
        /// presentation and receive its synchronized dialogue and actor state.
        ///
        /// Skips SmartExpressions (names starting with ':') — those are not FlowScripts.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.AttachFlowScript))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool AttachFlowScript_Prefix(
            WorldGameObject __instance,
            string flowscript_name,
            ref CustomFlowScript.OnFinishedDelegate on_finished,
            ref CustomFlowScript __result,
            out object __state)
        {
            __state = null;
            if (HostAuthorityInteractionSync.IsApplyingZeroHpMutation)
            {
                __result = null;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Suppressed host-side zero-HP presentation FlowScript \"{flowscript_name}\"; " +
                    "the triggering player owns its presentation");
                return false;
            }

            if (processingRemoteDepth > 0)
            {
                StoryCatalogRuntime.ObserveFlowScriptStarted(
                    flowscript_name,
                    "wgo-attached",
                    remote: true);
                return true;
            }
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return true;

            if (string.IsNullOrEmpty(flowscript_name)) return true;

            // Skip SmartExpressions (not FlowScripts)
            if (flowscript_name[0] == ':') return true;

            StoryCatalogRuntime.ObserveFlowScriptStarted(
                flowscript_name,
                "wgo-attached",
                remote: false);
            byte[] objectGraphStartNonce = BeginObjectGraphAnnounce(flowscript_name, __instance);

            if (syncableContextDepth <= 0)
            {
                var lifetime = CreateNativeFlowScriptLifetime();
                lifetime.OpenStartScene = BeginOpenStartCopy(flowscript_name, out lifetime.OpenStartTokenNonce);
                lifetime.ObjectGraphUniqueId = objectGraphStartNonce == null ? 0L : __instance.unique_id;
                lifetime.ObjectGraphStartTokenNonce = objectGraphStartNonce;
                __state = lifetime;
                RecordPotentialCinematic(flowscript_name, __instance, lifetime);
                return true;
            }

            recentPotentialCinematic = null;
            CoopMod.Logger.LogInfo($"[CutsceneSync] Local WGO.AttachFlowScript(\"{flowscript_name}\") in sync context — broadcasting to remote");
            BeginGerryDigUpCutsceneIfNeeded(flowscript_name, "local AttachFlowScript");
            var syncedLifetime = CreateNativeFlowScriptLifetime();
            syncedLifetime.OpenStartScene = BeginOpenStartCopy(flowscript_name, out syncedLifetime.OpenStartTokenNonce);
            syncedLifetime.ObjectGraphUniqueId = objectGraphStartNonce == null ? 0L : __instance.unique_id;
            syncedLifetime.ObjectGraphStartTokenNonce = objectGraphStartNonce;
            __state = syncedLifetime;
            var localCutscene = BroadcastSyncAndWalk(
                flowscript_name,
                __instance);
            EnsureOwnedSyncContextDialogue(flowscript_name, localCutscene);
            BindPromotedNativeFlow(syncedLifetime, localCutscene);
            WrapCutsceneFinishedCallback(localCutscene, ref on_finished);
            return true;
        }

        #endregion

        #region Existing FlowScript Event Intercepts

        /// <summary>
        /// WGO interaction events run on an already-attached FlowScript and therefore
        /// never pass through RunFlowScript or AttachFlowScript. Record their owning
        /// script and event so the actual letterbox transition can promote them.
        /// </summary>
        [HarmonyPatch(
            typeof(WorldGameObject),
            nameof(WorldGameObject.FireEvent),
            new System.Type[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        public static void WorldGameObjectFireEvent_Prefix(
            WorldGameObject __instance,
            string event_id,
            float delay,
            FlowCanvas.FlowScriptController ____fsc)
        {
            RecordWgoEventPotential(__instance, event_id);
            AnnounceFireEventOpenStart(__instance, event_id, delay, ____fsc);
        }

        [HarmonyPatch(
            typeof(WorldGameObject),
            nameof(WorldGameObject.FireEvent),
            new System.Type[]
            {
                typeof(string),
                typeof(float),
                typeof(string)
            })]
        [HarmonyPrefix]
        public static void WorldGameObjectFireEventWithParam_Prefix(
            WorldGameObject __instance,
            string event_id,
            float delay,
            FlowCanvas.FlowScriptController ____fsc)
        {
            RecordWgoEventPotential(__instance, event_id);
            AnnounceFireEventOpenStart(__instance, event_id, delay, ____fsc);
        }

        /// <summary>
        /// Note GC (decision 93): a guest's own FireEvent start of a mixed scene's open trigger announces its copy once, as an
        /// attached-graph start does. It runs only when the native call sends the event to the attached graph now: a queued
        /// (delayed) event, a removed object or one that is inactive starts nothing yet. Remote-applied events and the host's
        /// own events announce nothing. The event is never held.
        /// </summary>
        private static void AnnounceFireEventOpenStart(
            WorldGameObject wgo,
            string eventId,
            float delay,
            FlowCanvas.FlowScriptController controller)
        {
            if (wgo == null || string.IsNullOrEmpty(eventId) || wgo.is_removed || controller == null ||
                Mathf.Abs(delay) > 1E-05f || !wgo.gameObject.activeInHierarchy ||
                processingRemoteDepth > 0 || HostAuthorityInteractionSync.IsApplyingZeroHpMutation ||
                SyncBehaviour.GlobalRemoteApplyActive)
                return;
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled || onlineCoop.IsHost)
                return;
            string scriptName = wgo.obj_def?.attached_script;
            if (string.IsNullOrEmpty(scriptName))
                scriptName = wgo.obj_id;
            if (string.IsNullOrEmpty(scriptName))
                scriptName = wgo.custom_tag;
            if (string.IsNullOrEmpty(scriptName))
                return;
            Vector3 position = MainGame.me?.player?.transform?.position ?? Vector3.zero;
            Multiplayer.SceneStartSend.TryAnnounceFireEventOpenStart(
                scriptName + ":" + eventId,
                MainGame.me?.player?.unique_id ?? 0L,
                position.x,
                position.y,
                position.z,
                GetLocalPlayerZoneId());
        }

        /// <summary>
        /// Global scripts can stay alive and receive a later named event. That event
        /// is the real cutscene entry point, not the earlier script creation.
        /// </summary>
        [HarmonyPatch(
            typeof(CustomFlowScript),
            nameof(CustomFlowScript.FireEvent),
            new System.Type[] { typeof(string) })]
        [HarmonyPrefix]
        public static void CustomFlowScriptFireEvent_Prefix(
            CustomFlowScript __instance,
            string event_id)
        {
            RecordCustomFlowEventPotential(__instance, event_id);
        }

        [HarmonyPatch(
            typeof(CustomFlowScript),
            nameof(CustomFlowScript.FireEvent),
            new System.Type[] { typeof(string), typeof(string) })]
        [HarmonyPrefix]
        public static void CustomFlowScriptFireEventWithParam_Prefix(
            CustomFlowScript __instance,
            string event_id)
        {
            RecordCustomFlowEventPotential(__instance, event_id);
        }

        [HarmonyPatch(
            typeof(FlowScriptEngine),
            nameof(FlowScriptEngine.SendEvent))]
        [HarmonyPrefix]
        public static void GlobalFlowEvent_Prefix(string event_name)
        {
            if (!string.IsNullOrEmpty(event_name))
            {
                RecordPotentialCinematic(
                    $"global-event:{event_name}");
            }
        }

        private static void RecordWgoEventPotential(
            WorldGameObject wgo,
            string eventId)
        {
            if (wgo == null || string.IsNullOrEmpty(eventId))
                return;

            string scriptName = wgo.obj_def?.attached_script;
            if (string.IsNullOrEmpty(scriptName))
                scriptName = wgo.obj_id;
            if (string.IsNullOrEmpty(scriptName))
                scriptName = wgo.custom_tag;
            if (string.IsNullOrEmpty(scriptName))
                return;

            RecordPotentialCinematic(
                $"{scriptName}:{eventId}",
                wgo);
        }

        private static void RecordCustomFlowEventPotential(
            CustomFlowScript flowScript,
            string eventId)
        {
            if (flowScript == null ||
                string.IsNullOrEmpty(flowScript.script_name) ||
                string.IsNullOrEmpty(eventId))
            {
                return;
            }

            WorldGameObject origin =
                flowScript.GetComponentInParent<WorldGameObject>();
            RecordPotentialCinematic(
                $"{flowScript.script_name}:{eventId}",
                origin);
        }

        private static void RecordPotentialCinematic(
            string scriptName,
            WorldGameObject originActor = null,
            NativeFlowScriptLifetime nativeLifetime = null)
        {
            if (processingRemoteDepth > 0 ||
                HostAuthorityInteractionSync.IsApplyingZeroHpMutation ||
                SyncBehaviour.GlobalRemoteApplyActive ||
                string.IsNullOrEmpty(scriptName))
            {
                return;
            }

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            // Nested helpers in the accepted answer callback cannot overwrite
            // its exact branch with a generic interaction/event label.
            if (DialogueBranchSyncPatches.IsExecutingChoice(
                    recentPotentialCinematic?.DialogueBranch?.Choice))
            {
                return;
            }

            recentPotentialCinematic = new PotentialCinematic
            {
                ScriptName = scriptName,
                StartedAt = Time.realtimeSinceStartup,
                OriginActor = originActor,
                NativeLifetime = nativeLifetime
            };
        }

        internal static bool CanObserveSelectedDialogueBranch() =>
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true &&
            processingRemoteDepth == 0 && !SyncBehaviour.GlobalRemoteApplyActive &&
            !HostAuthorityInteractionSync.IsApplyingZeroHpMutation &&
            remoteCutsceneSession == null &&
            !NpcInteractionSyncPatches.HasRemoteNpcDialoguePresentation();

        internal static void RecordSelectedDialogueBranch(
            DialogueBranchCandidate branch, CustomFlowScript source)
        {
            if (branch == null || source == null || !CanObserveSelectedDialogueBranch())
                return;
            recentPotentialCinematic = new PotentialCinematic
            {
                ScriptName = branch.ScriptName,
                StartedAt = Time.realtimeSinceStartup,
                OriginActor = source.GetComponentInParent<WorldGameObject>(),
                DialogueBranch = branch
            };
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Accepted dialogue branch \"{branch.ScriptName}\" " +
                $"(owner={branch.Actor.SteamId}, menu={branch.Choice.MenuGeneration}); " +
                "waiting for native cinematic transition");
        }

        internal static void InvalidateSelectedDialogueBranch()
        {
            if (recentPotentialCinematic?.DialogueBranch == null)
                return;
            recentPotentialCinematic.DialogueBranch.Choice.Cancel();
            recentPotentialCinematic = null;
        }

        #endregion

        #region Cutscene Completion Tracking

        // Ownership: CutsceneSyncPatches owns network cutscene propagation/completion.
        // This observer runs after the game restores player control and before generic
        // local cinematic cleanup, so synced cutscenes are closed under the network owner.
        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyPrefix]
        public static void SetPlayerEnable_Prefix(
            out CinematicPresentationCallState __state)
        {
            __state = EnterCinematicPresentationCall();
        }

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Normal)]
        public static void SetPlayerEnable_Postfix(
            bool player_enabled,
            bool affect_cinematic,
            CinematicPresentationCallState __state)
        {
            ExitCinematicPresentationCall(__state);

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                !player_enabled)
                return;

            recentPotentialCinematic = null;
            CompleteLocalSyncedCutscenes("player control restored");
            EndGerryDigUpCutsceneIfActive("player control restored");
        }

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyFinalizer]
        public static System.Exception SetPlayerEnable_Finalizer(
            System.Exception __exception,
            CinematicPresentationCallState __state)
        {
            ExitCinematicPresentationCall(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(GS), nameof(GS.AffectCinematic))]
        [HarmonyPrefix]
        public static void AffectCinematic_Prefix(
            out CinematicPresentationCallState __state)
        {
            __state = EnterCinematicPresentationCall();
        }

        [HarmonyPatch(typeof(GS), nameof(GS.AffectCinematic))]
        [HarmonyPostfix]
        public static void AffectCinematic_Postfix(
            bool show,
            CinematicPresentationCallState __state)
        {
            ExitCinematicPresentationCall(__state);

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                show)
            {
                return;
            }

            recentPotentialCinematic = null;
            CompleteLocalSyncedCutscenes("cinematic presentation restored");
        }

        [HarmonyPatch(typeof(GS), nameof(GS.AffectCinematic))]
        [HarmonyFinalizer]
        public static System.Exception AffectCinematic_Finalizer(
            System.Exception __exception,
            CinematicPresentationCallState __state)
        {
            ExitCinematicPresentationCall(__state);
            return __exception;
        }

        private static CinematicPresentationCallState
            EnterCinematicPresentationCall()
        {
            var state = new CinematicPresentationCallState
            {
                PreviousDepth = cinematicPresentationCallDepth
            };
            if (cinematicPresentationCallDepth < int.MaxValue)
                cinematicPresentationCallDepth++;
            return state;
        }

        private static void ExitCinematicPresentationCall(
            CinematicPresentationCallState state)
        {
            if (state == null || state.Restored)
                return;

            state.Restored = true;
            cinematicPresentationCallDepth = state.PreviousDepth < 0
                ? 0
                : state.PreviousDepth;
        }

        /// <summary>
        /// All vanilla letterbox paths converge here: SetPlayerEnable,
        /// AffectCinematic, and the direct Camera Letterbox flow node.
        /// </summary>
        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.TweenLetterbox))]
        [HarmonyPrefix]
        public static void TweenLetterbox_Prefix(bool show)
        {
            // A letterbox this machine applies for a received command is nobody's local cinematic.
            if (PresentationNativeScreenSink.IsApplyingPresentationCommand)
                return;

            // Every other tween is this player's own: it takes the screen from an applied presentation.
            PresentationNativeScreenSink.NoteLocalLetterboxWrite();
            if (show)
                PromotePotentialCinematicIfNeeded();
        }

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.TweenLetterbox))]
        [HarmonyPostfix]
        public static void TweenLetterbox_Postfix(bool show)
        {
            // An applied command emits no frame and completes no local cutscene.
            if (PresentationNativeScreenSink.IsApplyingPresentationCommand)
                return;

            EmitPresentationShadowLetterbox(show);
            if (show || cinematicPresentationCallDepth > 0)
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            recentPotentialCinematic = null;
            CompleteLocalSyncedCutscenes("direct letterbox restored");
        }

        private static void PromotePotentialCinematicIfNeeded()
        {
            PotentialCinematic candidate = recentPotentialCinematic;
            recentPotentialCinematic = null;
            if (candidate == null ||
                !CanPromoteNativeFlow(candidate.NativeLifetime) ||
                remoteCutsceneSession != null ||
                NpcInteractionSyncPatches.HasRemoteNpcDialoguePresentation())
            {
                if (candidate != null)
                    NoteUnsharedCinematic(candidate.ScriptName,
                        remoteCutsceneSession != null
                            ? "another player's scene \"" + remoteCutsceneSession.ScriptName + "\" is open here"
                            : NpcInteractionSyncPatches.HasRemoteNpcDialoguePresentation()
                                ? "another player's NPC talk is shown here"
                                : "its script is no longer the running one");
                return;
            }

            bool interactionStillActive =
                NpcInteractionSyncPatches.HasLocalNpcVisualAuthority() ||
                DialogueSync.Instance?.IsInSyncedDialogue == true;
            if (candidate.DialogueBranch != null
                ? !DialogueBranchSyncPatches.IsCurrentCandidate(
                    candidate.DialogueBranch, CINEMATIC_CANDIDATE_TTL)
                : !interactionStillActive &&
                    Time.realtimeSinceStartup - candidate.StartedAt >
                        CINEMATIC_CANDIDATE_TTL)
            {
                NoteUnsharedCinematic(candidate.ScriptName, "it started too long before the bars");
                return;
            }

            PruneLocalSyncedCutscenes();
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                if (!localSyncedCutscenes[i].CompletionSent)
                {
                    NoteUnsharedCinematic(candidate.ScriptName,
                        "scene \"" + localSyncedCutscenes[i].ScriptName + "\" is still running here");
                    return;
                }
            }

            TryRunNativeFlowPromotion(
                candidate.NativeLifetime,
                () =>
                {
                    CoopMod.Logger.LogInfo(
                        $"[CutsceneSync] Flow/event \"{candidate.ScriptName}\" entered cinematic mode — broadcasting generic live session");
                    // Player-bound cutscenes belong to the player who triggered them. The
                    // catalog marks reciprocal global mirrors that require a deterministic
                    // lobby-host owner so both peers cannot claim the first player line.
                    EnsureSharedCutsceneDialogueOwner(
                        StoryCatalogRuntime.RequiresLobbyHostDialogueOwner(candidate.ScriptName)
                            ? CSteamID.Nil
                            : SteamUser.GetSteamID());
                    var promoted = BroadcastSyncAndWalk(
                        candidate.ScriptName,
                        candidate.OriginActor);
                    if (promoted != null)
                    {
                        BindPromotedNativeFlow(
                            candidate.NativeLifetime,
                            promoted);
                        if (candidate.PendingCameraState != null)
                        {
                            SteamP2PManager.Instance?.SendCutsceneCamera(
                                candidate.PendingCameraState);
                            EmitPresentationShadowCamera(candidate.PendingCameraState);
                        }
                    }
                });
        }

        // One line per refused letterbox, so a live log shows why nearby players did not get a scene.
        private static void NoteUnsharedCinematic(string scriptName, string reason) =>
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Flow/event \"{scriptName}\" showed cinematic bars but was not shared: {reason}");

        // A scene started from an interaction (the Gerry dig-up) is run by this
        // player and watched live by the others. Like a cutscene detected from
        // its letterbox, its lines belong to this player's shared dialogue, so a
        // participant's click is forwarded here and steps the line for everyone.
        // The session ends with the scene (EndOwnedCutsceneDialogue).
        private static void EnsureOwnedSyncContextDialogue(
            string scriptName,
            LocalSyncedCutscene localCutscene)
        {
            if (localCutscene == null)
                return;
            EnsureSharedCutsceneDialogueOwner(
                StoryCatalogRuntime.RequiresLobbyHostDialogueOwner(scriptName)
                    ? CSteamID.Nil
                    : SteamUser.GetSteamID());
        }

        private static void EnsureSharedCutsceneDialogueOwner(
            CSteamID preferredOwner = default(CSteamID))
        {
            CSteamID owner = preferredOwner;
            if (owner == CSteamID.Nil)
                owner = SteamLobbyManager.Instance?.GetLobbyOwner() ?? CSteamID.Nil;
            if (owner == CSteamID.Nil)
                owner = SteamUser.GetSteamID();

            DialogueSync.Instance?.EnsureCutsceneDialogueOwner(owner);
        }

        /// <summary>
        /// This machine is running its own local copy of a mirrored story
        /// cutscene (local_mirror_required). The copy shows its own lines and is
        /// stepped by the dialogue owner's advances, so it is the only source of
        /// lines while it runs.
        /// </summary>
        internal static bool IsRunningLocalMirrorCopy() =>
            remoteCutsceneSession?.MirrorsLocalExecution == true ||
            HasActiveMirroredLocalCutscene();

        internal static bool ShouldSuppressAmbientSpeechRelay()
        {
            // The new-game intro and reciprocal global cutscenes execute the same
            // FlowScript locally on both machines. Relaying their WorldGameObject.Say
            // calls creates a second bubble whose click advances the script twice.
            return GameLoadSync.Instance?.IsInIntroPhase == true ||
                   remoteCutsceneSession?.MirrorsLocalExecution == true ||
                   HasActiveMirroredLocalCutscene();
        }

        internal static void MarkRemoteFirstBurialCutsceneHandoff(
            string questId)
        {
            if (!string.Equals(
                    questId,
                    FIRST_BURIAL_FOLLOWUP_QUEST,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            suppressDisabledInteractionUntil =
                Time.realtimeSinceStartup +
                FIRST_BURIAL_CUTSCENE_HANDOFF_SECONDS;
        }

        internal static bool ShouldSuppressTransientDisabledInteraction()
        {
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return false;

            PruneLocalSyncedCutscenes();
            return Time.realtimeSinceStartup <=
                       suppressDisabledInteractionUntil ||
                   HasActiveLocalCutscenePresentation() ||
                   remoteCutsceneSession != null ||
                   pendingRemoteCutscene != null;
        }

        #endregion

        #region Gerry Dig-Up Movement Pacing

        [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.GoTo), new System.Type[]
        {
            typeof(Vector2),
            typeof(bool),
            typeof(GJCommons.VoidDelegate),
            typeof(GJCommons.VoidDelegate),
            typeof(bool),
            typeof(MovementComponent.GoToMethod),
            typeof(string),
            typeof(System.Nullable<uint>),
            typeof(bool),
            typeof(GDPoint)
        })]
        [HarmonyPostfix]
        public static void MovementGoTo_Postfix(MovementComponent __instance, bool from_script)
        {
            if (!from_script || !IsGerryDigUpCutsceneActive())
            {
                return;
            }

            var player = MainGame.me?.player;
            if (__instance?.wgo == null || player == null || __instance.wgo != player)
            {
                return;
            }

            ClampGerryDigUpPlayerMovementSpeed(__instance, "GoTo");
        }

        [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.SetSpeed))]
        [HarmonyPrefix]
        public static void MovementSetSpeed_Prefix(MovementComponent __instance, ref float speed)
        {
            if (!IsGerryDigUpCutsceneActive())
            {
                return;
            }

            var player = MainGame.me?.player;
            if (__instance?.wgo == null || player == null || __instance.wgo != player)
            {
                return;
            }

            if (speed <= 0f || Mathf.Abs(speed - GERRY_DIG_UP_PLAYER_WALK_SPEED) <= 0.01f)
            {
                return;
            }

            CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry scripted player SetSpeed clamped: {speed:F2} -> {GERRY_DIG_UP_PLAYER_WALK_SPEED:F2}");
            speed = GERRY_DIG_UP_PLAYER_WALK_SPEED;
        }

        [HarmonyPatch(typeof(MovementComponent), "UpdateMovement", new System.Type[] { typeof(Vector2), typeof(float) })]
        [HarmonyPrefix]
        public static void MovementUpdateMovement_Prefix(MovementComponent __instance)
        {
            if (!IsGerryDigUpCutsceneActive())
            {
                return;
            }

            ClampGerryDigUpPlayerMovementSpeed(__instance, "UpdateMovement", false);
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.ShowMessage), new System.Type[]
        {
            typeof(long),
            typeof(string),
            typeof(Transform),
            typeof(GJCommons.VoidDelegate),
            typeof(bool),
            typeof(bool),
            typeof(SpeechBubbleGUI.SpeechBubbleType),
            typeof(bool),
            typeof(SmartSpeechEngine.VoiceID)
        })]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool SpeechBubbleGUI_ShowMessage_CatchUpPrefix(string txt, GJCommons.VoidDelegate on_disappeared)
        {
            if (!TryPeekDeferredCatchUpOp(DeferredDialogueOpType.Advance, out _))
            {
                return true;
            }

            if (!TryEnterDeferredCatchUpActor(
                    "deferred dialogue advance callback",
                    out CharacterActorScope actorScope))
            {
                AbortDeferredCutsceneCatchUp(
                    "dialogue advance actor binding rejected");
                return false;
            }

            using (actorScope)
            {
            string scriptName = deferredCatchUpScriptName;
            DequeueDeferredCatchUpOp();
            suppressedDeferredCatchUpDialogueCaptures++;
            CoopMod.Logger.LogInfo($"[CutsceneSync] Suppressed missed deferred dialogue \"{txt}\" while catching up \"{scriptName}\"");

            try
            {
                on_disappeared?.Invoke();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Error advancing suppressed deferred dialogue \"{txt}\": {ex.Message}");
            }

            return false;
            }
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.ShowAnswers), new System.Type[]
        {
            typeof(List<AnswerVisualData>),
            typeof(Transform),
            typeof(MultiAnswerGUI.MultiAnswerResult),
            typeof(bool),
            typeof(GJCommons.VoidDelegate),
            typeof(WorldGameObject)
        })]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool MultiAnswerGUI_ShowAnswers_CatchUpPrefix(List<AnswerVisualData> answers, MultiAnswerGUI.MultiAnswerResult on_chosen, GJCommons.VoidDelegate on_disappeared)
        {
            if (!TryPeekDeferredCatchUpOp(DeferredDialogueOpType.Choice, out DeferredDialogueOp op))
            {
                return true;
            }

            if (!TryValidateActorIdentity(
                    deferredCatchUpActor,
                    deferredCatchUpSenderID,
                    "deferred dialogue menu owner callback",
                    out CharacterHandleFailure ownerFailure))
            {
                LogActorBindingRejection(
                    "deferred dialogue menu owner callback",
                    ownerFailure);
                AbortDeferredCutsceneCatchUp(
                    "dialogue menu owner binding rejected");
                return false;
            }

            CSteamID chooserID = op?.ChoiceActor == null
                ? CSteamID.Nil
                : new CSteamID(op.ChoiceActor.SteamId);
            if (!TryEnterActorBinding(
                    op?.ChoiceActor,
                    chooserID,
                    "deferred dialogue chooser callback",
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure chooserFailure))
            {
                LogActorBindingRejection(
                    "deferred dialogue chooser callback",
                    chooserFailure);
                AbortDeferredCutsceneCatchUp(
                    "dialogue chooser binding rejected");
                return false;
            }

            using (actorScope)
            {
            string answerId = ResolveCatchUpChoiceAnswer(answers, op);
            if (string.IsNullOrEmpty(answerId))
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Could not resolve deferred catch-up choice {op.ChoiceIndex} for \"{deferredCatchUpScriptName}\"");
                AbortDeferredCutsceneCatchUp(
                    "buffered dialogue choice no longer resolves");
                return false;
            }
            if (!deferredCatchUpConsumedMenuGenerations.Add(
                    new DeferredMenuLifetime(
                        op.MenuOwnerSteamId,
                        op.MenuGeneration)))
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Rejected a replayed deferred menu " +
                    $"generation {op.MenuGeneration} while catching up " +
                    $"\"{deferredCatchUpScriptName}\"");
                AbortDeferredCutsceneCatchUp(
                    "buffered dialogue menu generation was replayed");
                return false;
            }

            string scriptName = deferredCatchUpScriptName;
            DequeueDeferredCatchUpOp();
            CoopMod.Logger.LogInfo($"[CutsceneSync] Applied missed deferred choice {op.ChoiceIndex} ({answerId}) while catching up \"{scriptName}\"");

            try
            {
                on_chosen?.Invoke(answerId);
                on_disappeared?.Invoke();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Error applying deferred catch-up choice {op.ChoiceIndex}: {ex.Message}");
            }

            return false;
            }
        }

        #endregion

        #region Cutscene Camera Sync

        public static void CameraFlyTo_Prefix(Transform target, float duration)
        {
            if (target == null)
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            WorldGameObject targetWgo =
                target.GetComponentInParent<WorldGameObject>();
            var state = new CutsceneCameraState
            {
                FlyBack = false,
                TargetUniqueId = targetWgo?.unique_id ?? 0L,
                TargetCustomTag = targetWgo?.custom_tag ?? "",
                TargetObjId = targetWgo?.obj_id ?? "",
                TargetName = target.name ?? "",
                TargetRelativePath = GetRelativeTransformPath(
                    targetWgo?.transform,
                    target),
                TargetPosition = target.position,
                Duration = duration
            };
            if (ShouldBroadcastLocalCameraCommand())
            {
                SteamP2PManager.Instance?.SendCutsceneCamera(state);
                EmitPresentationShadowCamera(state);
            }
            else if (recentPotentialCinematic != null &&
                     remoteCutsceneSession == null)
            {
                // zombie_in_mortuary is the one vanilla graph that moves the
                // camera before enabling its letterbox. Retain that first target
                // until the letterbox promotes the pending live session.
                recentPotentialCinematic.PendingCameraState = state;
            }
        }

        public static void CameraFlyBack_Prefix(float duration)
        {
            if (!ShouldBroadcastLocalCameraCommand())
            {
                if (recentPotentialCinematic != null)
                    recentPotentialCinematic.PendingCameraState = null;
                return;
            }

            SteamP2PManager.Instance?.SendCutsceneCamera(
                new CutsceneCameraState
                {
                    FlyBack = true,
                    Duration = duration
                });
            EmitPresentationShadowCameraBack(duration);
        }

        private static bool ShouldBroadcastLocalCameraCommand()
        {
            if (remoteCutsceneSession?.IsParticipating == true)
            {
                return false;
            }

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return false;

            PruneLocalSyncedCutscenes();
            return HasActiveLocalCutscenePresentation();
        }

        private static void OnCutsceneCameraReceived(
            CSteamID senderID,
            CutsceneCameraState state)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            if (!IsValidRemoteCameraState(state) ||
                onlineCoop == null ||
                !onlineCoop.IsOnlineCoopEnabled ||
                !onlineCoop.IsRemotePlayer(senderID))
            {
                return;
            }

            RemoteCutsceneSession session = remoteCutsceneSession;
            if (session == null || session.SenderID != senderID)
            {
                CoopMod.Logger.LogInfo(
                    "[CutsceneSync] Ignoring camera command without a matching " +
                    "live remote cutscene");
                return;
            }

            if (!TryEnterRemoteCutsceneActor(
                    session,
                    "remote camera callback",
                    out CharacterActorScope actorScope))
            {
                if (HasDifferentCurrentActor(session.Actor))
                    return;
                TerminateRemoteCutsceneSession(
                    session,
                    "remote camera actor binding expired",
                    true);
                return;
            }

            using (actorScope)
            {
            session.CameraState = state;
            if (session.IsParticipating &&
                !session.MirrorsLocalExecution)
            {
                ApplyRemoteCutsceneCamera(session, state);
            }
            }
        }

        private static string GetRelativeTransformPath(
            Transform root,
            Transform target)
        {
            if (root == null || target == null || root == target)
                return "";

            var names = new List<string>();
            Transform current = target;
            while (current != null && current != root)
            {
                names.Add(current.name);
                current = current.parent;
            }

            if (current != root)
                return "";

            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        #endregion

        #region Receive Handler

        /// <summary>
        /// Called when the remote player's craft/WGO action triggered a FlowScript.
        /// Opens a live observation session. The local player may attach immediately or
        /// later, always at the triggering player's current position and cutscene state.
        /// </summary>
        private static void OnCutsceneSyncReceived(CSteamID senderID, string scriptName, Vector3 originWorldPos, byte facing, string originZoneId, uint runId, bool lateJoin)
        {
            if (string.IsNullOrEmpty(scriptName) || senderID == CSteamID.Nil)
                return;

            RemoteCutscenePresentationHooks hooks =
                CreateRemoteCutscenePresentationHooks();
            RetainedCutsceneReceiveOutcome outcome =
                ReceiveRemoteCutscenePresentation(
                    senderID,
                    scriptName,
                    originWorldPos,
                    facing,
                    originZoneId,
                    runId,
                    lateJoin,
                    requireProximity: true,
                    Time.realtimeSinceStartup,
                    hooks,
                    out RemoteCutsceneSession incoming);
            if (outcome == RetainedCutsceneReceiveOutcome.Duplicate &&
                incoming != null)
            {
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Remote peer {senderID} re-sent active FlowScript " +
                    $"\"{scriptName}\" — keeping its exact retained session");
                return;
            }
            if (outcome != RetainedCutsceneReceiveOutcome.Accepted ||
                incoming?.Actor == null)
            {
                if (outcome == RetainedCutsceneReceiveOutcome.StaleAdmission)
                {
                    LogActorBindingRejection(
                        "remote cutscene trigger from stale admission",
                        CharacterHandleFailure.NotAdmitted);
                }
                return;
            }
            if (ReferenceEquals(remoteCutsceneSession, incoming))
            {
                string senderName = SteamFriends.GetFriendPersonaName(senderID);
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Remote player '{senderName}' started live FlowScript " +
                    $"\"{scriptName}\" — local player may join in progress");
            }
        }

        private static void PrepareRemoteCutsceneActivation(
            RemoteCutsceneSession session)
        {
            if (session == null || !session.NeedsActivation ||
                !IsSelectedRemoteCutsceneCurrent(session))
            {
                return;
            }

            if (StoryCatalogRuntime.TryGetParticipantFacing(
                    session.ScriptName,
                    out Direction participantFacing))
            {
                session.Facing = (byte)participantFacing;
            }
        }

        private static void ApplyRemoteCutsceneActivationEffects(
            RemoteCutsceneSession session)
        {
            if (session == null ||
                !IsSelectedRemoteCutsceneCurrent(session) ||
                session.NeedsActivation || !session.HasScope)
            {
                return;
            }

            if (IsGerryDigUpScript(session.ScriptName))
            {
                TryAuthorizeAndApplyGerryCampaignSideEffects(
                    session,
                    CreateRemoteCutscenePresentationHooks());
            }
        }

        internal static ObservedControlLease LockLocalPlayerForCutscene()
        {
            return AcquireObservedControlLease(true, "observed cutscene");
        }

        internal static ObservedControlLease
            LockLocalPlayerForObservedDialogue()
        {
            return AcquireObservedControlLease(false, "observed dialogue");
        }

        internal static void UnlockLocalPlayerAfterCutscene()
        {
            if (!TryCaptureCurrentControlActor(
                    out CharacterActorContext actor,
                    out CharacterHandleFailure failure))
            {
                LogControlOwnershipRejection(
                    "unlock without an exact actor binding: " + failure);
                return;
            }

            UnlockLocalPlayerAfterCutscene(actor);
        }

        internal static void UnlockLocalPlayerAfterCutscene(
            CharacterActorContext actor)
        {
            if (actor == null)
            {
                LogControlOwnershipRejection(
                    "unlock without an actor owner");
                return;
            }

            // Actor identity is not an acquisition identity. Even one matching
            // actor may own several overlapping presentation lanes, so this
            // compatibility entry point must never guess which token to release.
            if (HasObservedControlLease(actor))
                LogControlOwnershipRejection(
                    "actor-only unlock requires the exact acquisition lease");
        }

        private static ObservedControlLease AcquireObservedControlLease(
            bool showLetterbox,
            string reason,
            bool applyLock = true)
        {
            if (!TryCaptureCurrentControlActor(
                    out CharacterActorContext actor,
                    out CharacterHandleFailure failure))
            {
                LogControlOwnershipRejection(
                    "lock without an exact actor binding: " + failure);
                return null;
            }

            if (!TryCaptureRemoteCutsceneWorld(
                    out object worldNamespace,
                    out ulong worldGeneration))
            {
                LogControlOwnershipRejection(
                    "lock without an exact world binding");
                return null;
            }

            CharacterActorContext localActor =
                TryCaptureLocalCompletionActor();
            BaseCharacterComponent localControlTarget =
                MainGame.me?.player_char;
            if (localActor == null || localControlTarget == null)
            {
                LogControlOwnershipRejection(
                    "lock without an exact local restore target");
                return null;
            }

            var lease = new ObservedControlLease(actor, showLetterbox);
            lease.LocalActor = localActor;
            lease.LocalControlTarget = localControlTarget;
            lease.WorldNamespace = worldNamespace;
            lease.WorldGeneration = worldGeneration;
            if (!TryRegisterObservedControlLease(lease))
            {
                LogControlOwnershipRejection(
                    "control-owner capacity reached or duplicate lease");
                return null;
            }

            bool anyLetterbox = false;
            for (int i = 0; i < observedControlLeases.Count; i++)
                anyLetterbox |=
                    observedControlLeases[i].RequiresLetterbox;
            if (applyLock)
                KeepLocalPlayerLocked(
                    lease.LocalControlTarget as BaseCharacterComponent,
                    anyLetterbox,
                    lease.WorldNamespace,
                    lease.WorldGeneration);
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Locked local player for {reason} " +
                $"(owners={observedControlLeases.Count}, " +
                $"letterbox={anyLetterbox})");
            return lease;
        }

        internal static bool ReleaseObservedControlLease(
            ObservedControlLease lease,
            LocalSyncedCutscene exactRetiringEngine = null)
        {
            return ReleaseObservedControlLeaseWithPolicy(
                lease,
                CreateObservedControlLeaseReleaseHooks(),
                exactRetiringEngine);
        }

        private static ObservedControlLeaseReleaseHooks
            CreateObservedControlLeaseReleaseHooks()
        {
            return new ObservedControlLeaseReleaseHooks
            {
                IsLocalActorCurrent = actor =>
                {
                    CharacterActorContext currentActor =
                        TryCaptureLocalCompletionActor();
                    return currentActor != null && actor != null &&
                           currentActor.IsSameCurrentAdmissionAs(actor);
                },
                IsLocalControlTargetCurrent = target =>
                    target != null &&
                    object.ReferenceEquals(
                        MainGame.me?.player_char,
                        target),
                IsWorldCurrent = IsRemoteCutsceneWorldCurrent,
                HasIndependentLocalNpcVisualAuthority =
                    NpcInteractionSyncPatches
                        .HasLocalNpcVisualAuthority,
                GetVisibleLocalDialogueWidgets =
                    OnlineDialoguePatches
                        .GetVisibleLocalDialogueWidgets,
                KeepLocalPlayerLocked = (lease, showLetterbox) =>
                {
                    if (CanApplyObservedControlLeaseNativeEffect(
                            lease,
                            CreateObservedControlLeaseReleaseHooks(),
                            requireNoSuccessorCustody: false))
                    {
                        KeepLocalPlayerLocked(
                            lease.LocalControlTarget as
                                BaseCharacterComponent,
                            showLetterbox,
                            lease.WorldNamespace,
                            lease.WorldGeneration);
                    }
                },
                RestoreLocalPlayerControls = (lease, exactRetiringEngine) =>
                    RestoreLocalPlayerControls(
                        lease,
                        exactRetiringEngine),
                OnNoLeases = () =>
                {
                    // Catalogued tutorial/session repairs deferred while any
                    // observed lane owned local controls can now be retried.
                    deferredQuestRepairPending = true;
                },
                OnRestoreDeferred = NoteDeferredControlRestore,
                ReportFailure = exception =>
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Native control restoration failed: " +
                        exception.Message)
            };
        }

        private static bool TryCaptureCurrentControlActor(
            out CharacterActorContext actor,
            out CharacterHandleFailure failure)
        {
            actor = null;
            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle handle,
                    out failure))
            {
                return false;
            }

            return SteamIdCharacterResolver.TryCaptureActorContext(
                handle,
                out actor,
                out failure);
        }

        // Every observed lease controls this machine's local player, while its
        // owner identifies the remote actor whose lane acquired it.
        private static bool HasObservedControlLease(
            CharacterActorContext actor)
        {
            if (actor == null)
                return false;
            for (int i = 0; i < observedControlLeases.Count; i++)
            {
                if (IsSameActorBinding(
                        observedControlLeases[i].OwnerActor,
                        actor))
                {
                    return true;
                }
            }
            return false;
        }

        private static void KeepLocalPlayerLocked(
            BaseCharacterComponent expectedTarget,
            bool showLetterbox,
            object worldNamespace,
            ulong worldGeneration)
        {
            if (expectedTarget == null ||
                !object.ReferenceEquals(
                    MainGame.me?.player_char,
                    expectedTarget) ||
                !IsRemoteCutsceneWorldCurrent(
                    worldNamespace,
                    worldGeneration))
            {
                return;
            }

            try
            {
                if (object.ReferenceEquals(
                        MainGame.me?.player_char,
                        expectedTarget) &&
                    IsRemoteCutsceneWorldCurrent(
                        worldNamespace,
                        worldGeneration))
                {
                    expectedTarget.control_enabled = false;
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Failed to retain local control lock: " +
                    ex.Message);
            }

            try
            {
                if (object.ReferenceEquals(
                        MainGame.me?.player_char,
                        expectedTarget) &&
                    IsRemoteCutsceneWorldCurrent(
                        worldNamespace,
                        worldGeneration))
                {
                    GS.SetPlayerEnable(false, showLetterbox);
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Failed to retain observed presentation: " +
                    ex.Message);
            }
        }

        private static void RestoreLocalPlayerControls(
            ObservedControlLease lease,
            LocalSyncedCutscene exactRetiringEngine)
        {
            BaseCharacterComponent expectedTarget =
                lease?.LocalControlTarget as BaseCharacterComponent;
            if (expectedTarget == null)
                return;

            ObservedControlLeaseReleaseHooks hooks =
                CreateObservedControlLeaseReleaseHooks();
            ApplyObservedControlRestoreEffects(
                lease,
                hooks,
                exactRetiringEngine,
                new ObservedControlRestoreEffects
                {
                    StopMovement = () => expectedTarget.StopMovement(),
                    ClearPath = () => expectedTarget.astar?.Clear(),
                    RestoreCharacterControl = () =>
                    {
                        expectedTarget.player_controlled_by_script = false;
                        expectedTarget.can_be_locally_controlled = true;
                        expectedTarget.control_enabled = true;
                    },
                    EnableLocalPlayer = () => GS.SetPlayerEnable(true, true)
                });
        }

        private static void ReleaseAllObservedControlLeases(string reason)
        {
            deferredQuestRepairPending = false;
            if (observedControlLeases.Count == 0)
                return;

            ReleaseAllObservedControlLeasesWithPolicy(
                CreateObservedControlLeaseReleaseHooks(),
                scheduleNoLeaseRepair: false);
            CoopMod.Logger.LogInfo(
                "[CutsceneSync] Released all observed control owners (" +
                reason + ")");
        }

        private static void LogControlOwnershipRejection(string reason)
        {
            if (controlOwnershipDiagnosticCount >=
                MAX_CONTROL_OWNERSHIP_DIAGNOSTICS)
            {
                return;
            }

            controlOwnershipDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                "[CutsceneSync] Rejected control-owner transition: " +
                reason +
                (controlOwnershipDiagnosticCount ==
                    MAX_CONTROL_OWNERSHIP_DIAGNOSTICS
                    ? " (further control-owner diagnostics suppressed)"
                    : string.Empty));
        }

        private static void ApplyCataloguedParticipantFacing(
            string scriptName,
            string reason)
        {
            if (!StoryCatalogRuntime.TryGetParticipantFacing(
                    scriptName,
                    out Direction facing))
            {
                return;
            }

            try
            {
                BaseCharacterComponent player = MainGame.me?.player_char;
                if (player == null)
                    return;

                player.StopMovement();
                player.LookAt(facing);
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Applied catalogued participant facing " +
                    $"{facing} for \"{scriptName}\" ({reason})");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneSync] Failed to apply participant facing for " +
                    $"\"{scriptName}\": {ex.Message}");
            }
        }

        private static void OnCutsceneCompleteReceived(CSteamID senderID, string scriptName, Vector3 originWorldPos, string originZoneId, uint runId)
        {
            SceneStartApprovalGate.NoteRunEnded(senderID.m_SteamID, StoryCatalogRuntime.CopyKeyOf(scriptName));
            if (string.IsNullOrEmpty(scriptName) || senderID == CSteamID.Nil ||
                CompleteRemoteCutscenePresentation(
                    senderID,
                    scriptName,
                    originWorldPos,
                    originZoneId,
                    runId,
                    CreateRemoteCutscenePresentationHooks()) ==
                    RemoteCutsceneCompletionAttempt.Stale)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneSync] Ignoring completion of run {runId} for FlowScript \"{scriptName}\" without its exact retained remote session");
            }
        }

        private static void ApplyRemoteCutsceneCompletionEffects(
            RemoteCutsceneSession session,
            RetainedCutsceneSessionRecord completed)
        {
            string scriptName = session.ScriptName;
            CutscenePersonalGrantMutationFence mutationFence =
                QuestSideEffectSync.CaptureCutsceneMutationFence();
            StoryGrantCutsceneFence grantCapture =
                StoryGrantLedger.CaptureCutsceneCompletion(scriptName);
            bool appliedOriginalYorickState =
                CutscenePersonalGrantMutationFence.RunIfCurrent(mutationFence,
                    QuestSideEffectSync.CaptureCutsceneMutationFence(), () =>
                        ApplyRemoteYorickCompletionState(scriptName,
                            () => mutationFence.Matches(
                                QuestSideEffectSync.CaptureCutsceneMutationFence())));
            if (!appliedOriginalYorickState)
                return;
            QuestSideEffectSync.ApplyRemoteCutscenePersonalItemGrants(
                scriptName, grantCapture, mutationFence);
            if (!mutationFence.Matches(
                    QuestSideEffectSync.CaptureCutsceneMutationFence()))
                return;

            if (IsGerryDigUpScript(scriptName))
            {
                bool bellRang = TakeGerryDonkeyBellRang(session);
                var gerryState = CreateGerryState(session);
                if (gerryState.CampaignSideEffectsAuthorized)
                {
                    gerryArrivalBellAlreadyRang = bellRang;
                    try
                    {
                        ApplyGerryDigUpFinalWorldState(
                            gerryState,
                            "live remote cutscene completed");
                    }
                    finally
                    {
                        gerryArrivalBellAlreadyRang = false;
                    }
                }
            }

        }

        private static void DrainPendingRemoteCutsceneCompletions()
        {
            DrainRemoteCutscenePresentations(
                CreateRemoteCutscenePresentationHooks());
        }

        private static void ApplyRemoteYorickCompletionState(
            string scriptName, System.Func<bool> isCurrent)
        {
            if (isCurrent == null || !isCurrent() || !string.Equals(
                    scriptName,
                    YORICK_FIRST_SLEEP_SCRIPT,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                out SteamIdCharacterHandle _, out WorldGameObject player,
                out CharacterHandleFailure _);
            if (!isCurrent()) return;
            if (player != null)
            {
                player.SetParam(YORICK_PENDING_PLAYER_PARAM, 0f);
                if (!isCurrent()) return;
                PlayerParitySync.Instance?.NotifyLocalCampaignMutation();
                if (!isCurrent()) return;
            }

            if (!isCurrent()) return;
            WorldGameObject talkingSkull = null;
            try
            {
                talkingSkull = WorldMap.GetWorldGameObjectByCustomTag(
                    TALKING_SKULL_TAG,
                    false);
            }
            catch { }
            if (!isCurrent()) return;
            talkingSkull?.SetParam(GERRY_RIVER_PENDING_PARAM, 1f);
            if (!isCurrent()) return;

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop?.IsHost == true)
            {
                PlayerParitySync.Instance?.SendLocalSnapshot(force: true);
                if (!isCurrent()) return;
                WGOStateSync.Instance?.SendLocalSnapshot(force: false);
                if (!isCurrent()) return;
            }

            CoopMod.Logger.LogInfo(
                "[CutsceneSync] Applied canonical Yorick completion state " +
                "before allocating observer rewards");
        }

        private static RemoteFlowScriptStartResult RunRemoteFlowScript(
            string scriptName,
            LocalSyncedCutscene localCutscene,
            NativeFlowScriptLifetime lifetime,
            CustomFlowScript.OnFinishedDelegate completionCallback)
        {
            if (string.IsNullOrEmpty(scriptName) || localCutscene == null ||
                lifetime == null || completionCallback == null ||
                !ReferenceEquals(lifetime.Promoted, localCutscene) ||
                !IsNativeFlowLifetimeCurrent(lifetime))
            {
                return new RemoteFlowScriptStartResult(
                    RemoteFlowStartDisposition.NotStarted,
                    null);
            }

            int previousProcessingDepth = processingRemoteDepth;
            if (processingRemoteDepth < int.MaxValue)
                processingRemoteDepth++;
            try
            {
                BeginGerryDigUpCutsceneIfNeeded(scriptName, "remote replay");
                CustomFlowScript flowScript = GS.RunFlowScript(
                    scriptName,
                    completionCallback);
                if (flowScript != null)
                {
                    ObserverReplayMarks.RegisterReplay(flowScript, "remote cutscene mirror");
                    CoopMod.Logger.LogInfo($"[CutsceneSync] ✓ FlowScript \"{scriptName}\" started successfully");
                    return new RemoteFlowScriptStartResult(
                        RemoteFlowStartDisposition.Started,
                        flowScript);
                }

                EndGerryDigUpCutsceneIfActive("remote replay failed");
                CoopMod.Logger.LogWarning($"[CutsceneSync] FlowScript \"{scriptName}\" returned null (asset not found?)");
                return new RemoteFlowScriptStartResult(
                    RemoteFlowStartDisposition.NotStarted,
                    null);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[CutsceneSync] Error running remote FlowScript \"{scriptName}\": {ex}");
                // GS may throw after registering game-owned callbacks. Without a
                // stop primitive we cannot prove the script did not start, so its
                // personal-mutation guard must remain active until its completion
                // callback proves otherwise.
                return new RemoteFlowScriptStartResult(
                    RemoteFlowStartDisposition.Indeterminate,
                    null);
            }
            finally
            {
                processingRemoteDepth = previousProcessingDepth;
            }
        }

        private static SyncableContextState EnterSyncableContext()
        {
            int previousDepth = syncableContextDepth;
            if (syncableContextDepth < int.MaxValue)
                syncableContextDepth++;
            return new SyncableContextState(previousDepth);
        }

        private static void ExitSyncableContext(SyncableContextState state)
        {
            if (!state.Entered)
                return;
            syncableContextDepth = state.PreviousDepth < 0
                ? 0
                : state.PreviousDepth;
        }

        public static void TickRemoteCutsceneSession()
        {
            observerCameraLeaseOwner.Tick();
            TickSceneTeleportFollowPoint();
            TickDeferredControlRestore();
            // Drain outside the sender's synchronous actor scope: global quest
            // tails must never inherit a completed remote presentation's actor.
            if (deferredQuestRepairPending &&
                !HasCurrentLocalObservedControlLease(
                    CreateObservedControlLeaseReleaseHooks()) &&
                !CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle _, out CharacterHandleFailure repairScopeFailure) &&
                repairScopeFailure == CharacterHandleFailure.MissingActorContext)
            {
                deferredQuestRepairPending = false;
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
                {
                    QuestSideEffectSync.ReconcileCurrentQuestEffects();
                    QuestSideEffectSync.ReconcileSucceededQuestEffects();
                }
            }
            DrainPendingMirroredEngineCompletions();
            DrainPendingLocalCompletionCallbacks();
            DrainPendingRemoteCutsceneCompletions();
            PruneCompletedDeferredCutscenes();
            PruneLocalSyncedCutscenes();
            TickPendingLocalSyncedCutsceneCompletions();
            TickPresentationShadow();

            if (retainedRemoteCutsceneReceiver != null)
            {
                ExpireRemoteCutscenePresentations(
                    Time.realtimeSinceStartup,
                    REMOTE_CUTSCENE_SESSION_TIMEOUT,
                    CreateRemoteCutscenePresentationHooks());
            }

            if (remoteNpcVisualTail != null)
            {
                bool tailTimedOut =
                    Time.realtimeSinceStartup - remoteNpcVisualTail.StartedAt >=
                        LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS;
                bool tailActorLive =
                    IsRemoteNpcVisualTailCurrent(
                        remoteNpcVisualTail,
                        Time.realtimeSinceStartup,
                        LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS);
                if (tailTimedOut || !tailActorLive)
                {
                    CoopMod.Logger.LogInfo(
                        tailTimedOut
                            ? "[CutsceneSync] Remote NPC visual tail expired"
                            : "[CutsceneSync] Remote NPC visual tail actor left or changed admission");
                    remoteNpcVisualTail = null;
                }
            }

            if (pendingRemoteCutscene != null)
            {
                bool pendingTimedOut =
                    Time.realtimeSinceStartup - pendingRemoteCutscene.ReceivedAt >=
                        DEFERRED_CUTSCENE_TIMEOUT;
                bool pendingActorLive = TryValidateActorBinding(
                    pendingRemoteCutscene.Actor,
                    pendingRemoteCutscene.SenderID,
                    "pending remote cutscene",
                    out CharacterHandleFailure _);
                if (pendingTimedOut || !pendingActorLive)
                {
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Dropped pending remote cutscene after timeout or actor lifecycle change");
                    pendingRemoteCutscene = null;
                }
            }

            if (deferredCatchUpActor != null &&
                !TryValidateActorBinding(
                    deferredCatchUpActor,
                    deferredCatchUpSenderID,
                    "deferred cutscene catch-up",
                    out CharacterHandleFailure _))
            {
                AbortDeferredCutsceneCatchUp(
                    "actor left or admission expired");
            }

            var session = remoteCutsceneSession;
            if (session == null)
            {
                TryPromoteEligibleRemoteCutscene(
                    CreateRemoteCutscenePresentationHooks());
                session = remoteCutsceneSession;
            }
            if (session == null)
            {
                return;
            }

            if (Time.realtimeSinceStartup - session.StartedAt >=
                    REMOTE_CUTSCENE_SESSION_TIMEOUT)
            {
                TerminateRemoteCutsceneSession(
                    session,
                    "remote cutscene session timeout",
                    true);
                return;
            }

            if (!IsSelectedRemoteCutsceneCurrent(session))
            {
                return;
            }

            if (!session.IsParticipating)
            {
                // A player who connected while the scene ran keeps the wider
                // scope: where they load in is not their choice.
                joiningRunningScene = !session.LateJoin;
                try
                {
                    TryJoinRemoteCutsceneSession("live proximity update", true);
                }
                finally
                {
                    joiningRunningScene = false;
                }
            }
            else
            {
                TickRemoteCutsceneCameraRetry(session);
            }
        }

        /// <summary>
        /// Whether this sender owns a cutscene state that may direct a walk of the local character: the
        /// selected remote session, the pending deferred one, or a retained session the local presentation
        /// has not selected yet. Each is created only from that sender's own accepted CutsceneSync, which
        /// the reliable lane delivers before its CutsceneWalkTo, so a walk after its sync is not refused.
        /// </summary>
        internal static bool HasRemoteCutsceneWalkOwner(CSteamID senderID)
        {
            if (senderID == CSteamID.Nil)
                return false;
            RemoteCutsceneSession session = remoteCutsceneSession;
            if (session != null && session.SenderID == senderID)
                return true;
            PendingRemoteCutscene pending = pendingRemoteCutscene;
            if (pending != null && pending.SenderID == senderID)
                return true;
            return TryGetRetainedRemoteCutscene(senderID, out _);
        }

        /// <summary>
        /// Whether this sender's own deferred cutscene has already completed at this origin in the current
        /// world generation. It asks the same question, with the same arguments, as the completed branch of
        /// ShouldDeferSelectedCutsceneWalk: the walk frame carries no script name, so none is matched.
        /// </summary>
        internal static bool HasCompletedCutsceneWalkOwner(CSteamID senderID, Vector3 originWorldPos)
        {
            if (senderID == CSteamID.Nil)
                return false;
            CharacterActorContext actor = null;
            TryCaptureRemoteActor(senderID, "completed cutscene walk authority", out actor);
            return actor != null &&
                WasDeferredCutsceneCompleted(senderID, actor, null, originWorldPos, "", 0U);
        }

        public static bool ShouldDeferCutsceneWalk(CSteamID senderID, Vector3 originWorldPos, byte facing)
        {
            bool deferSelectedIngress = false;
            bool consumedUnselectedIngress =
                TryBeginRemoteCutsceneWalkIngress(
                    senderID,
                    () => deferSelectedIngress =
                        ShouldDeferSelectedCutsceneWalk(
                            senderID,
                            originWorldPos,
                            facing));
            return consumedUnselectedIngress || deferSelectedIngress;
        }

        private static bool ShouldDeferSelectedCutsceneWalk(
            CSteamID senderID,
            Vector3 originWorldPos,
            byte facing)
        {
            var session = remoteCutsceneSession;
            if (session != null && session.SenderID == senderID)
            {
                if (!TryEnterRemoteCutsceneActor(
                        session,
                        "remote cutscene walk callback",
                        out CharacterActorScope actorScope))
                {
                    if (HasDifferentCurrentActor(session.Actor))
                        return true;
                    TerminateRemoteCutsceneSession(
                        session,
                        "remote cutscene walk actor binding expired",
                        true);
                    return true;
                }

                using (actorScope)
                {
                session.Facing = facing;
                if (!session.IsParticipating)
                {
                    CoopMod.Logger.LogInfo($"[CutsceneSync] Ignoring trigger-position CutsceneWalkTo for live FlowScript \"{session.ScriptName}\" until the players meet");
                    return true;
                }

                if (session.JoinWalkStarted)
                {
                    CoopMod.Logger.LogInfo($"[CutsceneSync] Ignoring stale trigger-position CutsceneWalkTo for live FlowScript \"{session.ScriptName}\"; join already targets the remote player's current position");
                    return true;
                }
                }
            }

            var pending = pendingRemoteCutscene;
            if (pending != null && pending.SenderID == senderID)
            {
                if (!TryEnterActorBinding(
                        pending.Actor,
                        senderID,
                        "pending cutscene walk callback",
                        out CharacterActorScope actorScope,
                        out CharacterHandleFailure failure))
                {
                    LogActorBindingRejection(
                        "pending cutscene walk callback",
                        failure);
                    pendingRemoteCutscene = null;
                    return true;
                }

                using (actorScope)
                {
                pending.OriginWorldPos = originWorldPos;
                pending.Facing = facing;
                CoopMod.Logger.LogInfo($"[CutsceneSync] Deferring CutsceneWalkTo for pending FlowScript \"{pending.ScriptName}\"");
                return true;
                }
            }

            CharacterActorContext completedActor = null;
            TryCaptureRemoteActor(
                senderID,
                "completed cutscene walk lookup",
                out completedActor);
            if (completedActor != null &&
                WasDeferredCutsceneCompleted(
                    senderID,
                    completedActor,
                    null,
                    originWorldPos,
                    "",
                    0U))
            {
                // Cutscene already completed — but the player still needs to walk to
                // the cutscene position so they're in the right place for follow-up
                // interactions (e.g. the donkey after Gerry). Don't defer the walk.
                CoopMod.Logger.LogInfo("[CutsceneSync] Cutscene already completed — allowing walk to cutscene position");
                return false;
            }

            if (!ShouldActivateScopedCutscene(originWorldPos, "", out string reason))
            {
                CoopMod.Logger.LogInfo($"[CutsceneSync] Ignoring out-of-scope CutsceneWalkTo ({reason})");
                return true;
            }

            return false;
        }

        public static bool TryBufferRemoteDialogueAdvance(
            CSteamID senderID,
            CharacterActorContext actor)
        {
            if (!TryEnterActorBinding(
                    actor,
                    senderID,
                    "buffer remote cutscene dialogue advance",
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure failure))
            {
                LogActorBindingRejection(
                    "buffer remote cutscene dialogue advance",
                    failure);
                return false;
            }

            using (actorScope)
            {
            if (IsDeferredCutsceneCatchUpActive(senderID, actor))
            {
                if (deferredCatchUpDialogueOps.Count >=
                    MAX_DEFERRED_DIALOGUE_OPS)
                {
                    LogActorBindingRejection(
                        "deferred cutscene dialogue queue full",
                        CharacterHandleFailure.InvalidHandle);
                    return true;
                }
                deferredCatchUpDialogueOps.Enqueue(
                    DeferredDialogueOp.CreateAdvance());
                CoopMod.Logger.LogInfo($"[CutsceneSync] Queued live dialogue advance while catching up deferred FlowScript \"{deferredCatchUpScriptName}\" (ops={deferredCatchUpDialogueOps.Count})");
                return true;
            }

            var pending = pendingRemoteCutscene;
            if (pending == null ||
                pending.SenderID != senderID ||
                !IsSameActorBinding(pending.Actor, actor))
            {
                return false;
            }

            if (pending.BufferedDialogueOps.Count >=
                MAX_DEFERRED_DIALOGUE_OPS)
            {
                LogActorBindingRejection(
                    "pending cutscene dialogue queue full",
                    CharacterHandleFailure.InvalidHandle);
                return true;
            }

            pending.BufferedDialogueOps.Add(
                DeferredDialogueOp.CreateAdvance());
            CoopMod.Logger.LogInfo($"[CutsceneSync] Buffered dialogue advance for deferred FlowScript \"{pending.ScriptName}\" (ops={pending.BufferedDialogueOps.Count})");
            return true;
            }
        }

        public static bool TryBufferRemoteDialogueChoice(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            CharacterActorContext menuOwnerActor,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            IList<string> menuAnswerIds)
        {
            if (menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                LogActorBindingRejection(
                    "buffer remote cutscene dialogue choice without a " +
                    "generated menu grant",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            if (!DeferredDialogueOp.TryCreateChoice(
                    menuOwnerSteamId,
                    menuOwnerActor,
                    menuGeneration,
                    choiceIndex,
                    choiceText,
                    actor,
                    menuAnswerIds,
                    out DeferredDialogueOp choiceOp))
            {
                LogActorBindingRejection(
                    "buffer remote cutscene dialogue choice without an " +
                    "exact immutable menu snapshot",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            if (!TryEnterActorBinding(
                    actor,
                    senderID,
                    "buffer remote cutscene dialogue choice",
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure failure))
            {
                LogActorBindingRejection(
                    "buffer remote cutscene dialogue choice",
                    failure);
                return false;
            }

            using (actorScope)
            {
            if (!TryValidateActorIdentity(
                    menuOwnerActor,
                    new CSteamID(menuOwnerSteamId),
                    "deferred menu owner",
                    out CharacterHandleFailure ownerFailure))
            {
                LogActorBindingRejection(
                    "buffer remote cutscene dialogue choice menu owner",
                    ownerFailure);
                return false;
            }

            CSteamID menuOwner = new CSteamID(menuOwnerSteamId);
            if (IsDeferredCutsceneCatchUpActive(
                    menuOwner,
                    menuOwnerActor))
            {
                if (deferredCatchUpDialogueOps.Count >=
                    MAX_DEFERRED_DIALOGUE_OPS)
                {
                    LogActorBindingRejection(
                        "deferred cutscene dialogue queue full",
                        CharacterHandleFailure.InvalidHandle);
                    return true;
                }
                deferredCatchUpDialogueOps.Enqueue(choiceOp);
                CoopMod.Logger.LogInfo($"[CutsceneSync] Queued live choice {choiceIndex} while catching up deferred FlowScript \"{deferredCatchUpScriptName}\" (ops={deferredCatchUpDialogueOps.Count})");
                return true;
            }

            var pending = pendingRemoteCutscene;
            if (pending == null ||
                pending.SenderID != menuOwner ||
                !IsSameActorBinding(pending.Actor, menuOwnerActor))
            {
                return false;
            }

            if (pending.BufferedDialogueOps.Count >=
                MAX_DEFERRED_DIALOGUE_OPS)
            {
                LogActorBindingRejection(
                    "pending cutscene dialogue queue full",
                    CharacterHandleFailure.InvalidHandle);
                return true;
            }

            pending.BufferedDialogueOps.Add(choiceOp);
            CoopMod.Logger.LogInfo($"[CutsceneSync] Buffered dialogue choice {choiceIndex} for deferred FlowScript \"{pending.ScriptName}\" (ops={pending.BufferedDialogueOps.Count})");
            return true;
            }
        }

        public static bool TryEndDeferredRemoteCutscene(CSteamID senderID)
        {
            var pending = pendingRemoteCutscene;
            if (pending == null || pending.SenderID != senderID)
            {
                return false;
            }

            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle currentHandle,
                    out CharacterHandleFailure currentFailure))
            {
                LogActorBindingRejection(
                    "deferred remote cutscene end",
                    currentFailure);
                return false;
            }
            if (!SteamIdCharacterResolver.TryCaptureActorContext(
                    currentHandle,
                    out CharacterActorContext currentActor,
                    out currentFailure))
            {
                LogActorBindingRejection(
                    "deferred remote cutscene end",
                    currentFailure);
                return false;
            }
            if (!IsSameActorBinding(pending.Actor, currentActor))
            {
                LogActorBindingRejection(
                    "deferred remote cutscene end",
                    CharacterHandleFailure.AdmissionChanged);
                return false;
            }
            if (!TryEnterActorBinding(
                    pending.Actor,
                    senderID,
                    "deferred remote cutscene end",
                    out CharacterActorScope actorScope,
                    out currentFailure))
            {
                LogActorBindingRejection(
                    "deferred remote cutscene end",
                    currentFailure);
                return false;
            }

            using (actorScope)
            {
            if (IsGerryDigUpScript(pending.ScriptName))
            {
                MarkGerryDeferredCutsceneCompleted(pending, "ended dialogue on remote");
                return true;
            }

            MarkDeferredCutsceneCompleted(pending, "ended dialogue on remote");
            return true;
            }
        }

        private static void WrapCutsceneFinishedCallback(LocalSyncedCutscene localCutscene, ref CustomFlowScript.OnFinishedDelegate onFinished)
        {
            WrapLocalFlowScriptFinishedCallback(
                localCutscene,
                ref onFinished,
                CreateRemoteCutscenePresentationHooks());
        }

        private static CharacterActorContext
            TryCaptureLocalCompletionActor()
        {
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    localHandle,
                    out CharacterActorContext localActor,
                    out CharacterHandleFailure _))
            {
                return null;
            }

            return localActor;
        }

        private static void InvokeOrDeferLocalCompletionCallback(
            LocalSyncedCutscene localCutscene,
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName)
        {
            if (callback == null)
                return;

            if (!QueueOrInvokeLocalCompletionCallback(
                    localCutscene,
                    callback,
                    scriptName ?? localCutscene.ScriptName,
                    CreateRemoteCutscenePresentationHooks()))
            {
                RequestPostScopeCompletionDrain();
            }
        }

        private static bool TryInvokeLocalCompletionCallback(
            CharacterActorContext localActor,
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName,
            bool catchException,
            out CharacterHandleFailure failure,
            out bool retryAfterAmbientScope)
        {
            failure = CharacterHandleFailure.None;
            retryAfterAmbientScope = false;
            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle current,
                    out CharacterHandleFailure currentFailure))
            {
                if (localActor == null)
                {
                    failure = CharacterHandleFailure.MissingActorContext;
                    return false;
                }
                if (current.SteamId != localActor.SteamId)
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    retryAfterAmbientScope = true;
                    return false;
                }
                if (!localActor.TryEnter(
                        out CharacterActorScope nestedLocalScope,
                        out failure))
                {
                    retryAfterAmbientScope =
                        failure ==
                            CharacterHandleFailure.ActorContextMismatch;
                    return false;
                }

                using (nestedLocalScope)
                    return InvokeLocalCompletionCallback(
                        callback,
                        scriptName,
                        catchException);
            }

            if (localActor == null)
            {
                failure = currentFailure == CharacterHandleFailure.None
                    ? CharacterHandleFailure.MissingActorContext
                    : currentFailure;
                return false;
            }
            if (localActor.TryEnter(
                    out CharacterActorScope localScope,
                    out failure))
            {
                using (localScope)
                    return InvokeLocalCompletionCallback(
                        callback,
                        scriptName,
                        catchException);
            }

            return false;
        }

        private static bool InvokeLocalCompletionCallback(
            CustomFlowScript.OnFinishedDelegate callback,
            string scriptName,
            bool catchException)
        {
            if (!catchException)
            {
                callback(scriptName);
                return true;
            }

            try
            {
                callback(scriptName);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CutsceneSync] Deferred local completion callback threw: " +
                    ex.Message);
            }
            return true;
        }

        private static void DrainPendingLocalCompletionCallbacks()
        {
            DrainPendingLocalFlowScriptCompletionCallbacks(
                CreateRemoteCutscenePresentationHooks());
            if (HasPendingLocalCompletionCallbacks())
                RequestPostScopeCompletionDrain();
        }

        private static bool HasPendingLocalCompletionCallbackExpired(
            LocalSyncedCutscene local)
        {
            if (local == null ||
                local.PendingLocalCompletionCallback == null)
            {
                return false;
            }

            return local.PendingLocalCompletionAttempts >=
                       MAX_LOCAL_COMPLETION_CALLBACK_RETRIES ||
                   (local.PendingLocalCompletionStartedAt > 0f &&
                    Time.realtimeSinceStartup -
                        local.PendingLocalCompletionStartedAt >=
                        LOCAL_COMPLETION_CALLBACK_RETRY_SECONDS);
        }

        private static void DropPendingLocalCompletionCallback(
            LocalSyncedCutscene local,
            string reason)
        {
            if (local == null ||
                local.PendingLocalCompletionCallback == null)
            {
                return;
            }

            local.PendingLocalCompletionCallback = null;
            local.PendingLocalCompletionScriptName = null;
            local.PendingLocalCompletionIsPresentationOnly = false;
            local.PendingLocalCompletionAttempts = 0;
            local.PendingLocalCompletionStartedAt = 0f;
            local.PendingLocalCompletionTerminalDrop = false;
            LogActorBindingRejection(
                "stale local completion callback dropped",
                CharacterHandleFailure.AdmissionChanged);
            try
            {
                CleanupObservedPresentation(
                    local.RemoteActor,
                    reason,
                    false);
            }
            catch (System.Exception)
            {
                LogActorBindingRejection(
                    "actor-neutral local completion cleanup",
                    CharacterHandleFailure.ActorContextStackCorrupted);
            }
            if (local.CompletionSent && !local.VisualTailActive &&
                !local.RemoteExecutionProtectionActive)
            {
                localSyncedCutscenes.Remove(local);
            }
        }

        private static void DrainPendingMirroredEngineCompletions()
        {
            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure _))
            {
                RequestPostScopeCompletionDrain();
                return;
            }

            LocalSyncedCutscene[] snapshot =
                localSyncedCutscenes.ToArray();
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                LocalSyncedCutscene local = snapshot[i];
                if (local.PendingRemoteEngineCompletion &&
                    !local.RemoteExecutionFinished)
                {
                    RetryPendingMirroredFlowScriptCompletion(
                        local,
                        CreateRemoteCutscenePresentationHooks());
                }
            }
        }

        private static bool HasPendingLocalCompletionCallbacks()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                if (localSyncedCutscenes[i]
                        .PendingLocalCompletionCallback != null)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasPendingPostScopeEngineCompletion()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (local.PendingRemoteEngineCompletion &&
                    !local.RemoteExecutionFinished)
                {
                    return true;
                }
            }
            return false;
        }

        private static void RequestPostScopeCompletionDrain()
        {
            if (!HasPendingLocalCompletionCallbacks() &&
                !HasPendingPostScopeEngineCompletion())
            {
                postScopeCompletionDrainRequested = false;
                return;
            }

            postScopeCompletionDrainRequested = true;
            bool hasAmbientActor = CharacterActorScope.TryGetCurrent(
                out SteamIdCharacterHandle _,
                out CharacterHandleFailure _);
            if (!hasAmbientActor && !servicingPostScopeCompletionDrain)
                ServicePostScopeCompletionDrain();

            if (postScopeCompletionDrainRequested &&
                !postScopeCompletionDrainCoroutineRunning &&
                CoopMod.Instance != null)
            {
                postScopeCompletionDrainCoroutineRunning = true;
                CoopMod.Instance.StartCoroutine(
                    DrainCompletionsAfterActorScope());
            }
        }

        private static void ServicePostScopeCompletionDrain()
        {
            if (!postScopeCompletionDrainRequested ||
                servicingPostScopeCompletionDrain ||
                CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure _))
            {
                return;
            }

            servicingPostScopeCompletionDrain = true;
            postScopeCompletionDrainRequested = false;
            try
            {
                DrainPendingMirroredEngineCompletions();
                DrainPendingLocalCompletionCallbacks();
            }
            finally
            {
                servicingPostScopeCompletionDrain = false;
            }

            postScopeCompletionDrainRequested =
                HasPendingLocalCompletionCallbacks() ||
                HasPendingPostScopeEngineCompletion();
        }

        private static IEnumerator DrainCompletionsAfterActorScope()
        {
            // Every remote actor scope in the network/cutscene callbacks is
            // synchronous. The next Unity continuation therefore runs after that
            // callback's using/finally has disposed its outermost actor frame.
            while (postScopeCompletionDrainRequested)
            {
                yield return null;
                ServicePostScopeCompletionDrain();
            }
            postScopeCompletionDrainCoroutineRunning = false;
        }

        [HarmonyPatch(typeof(OnlineCoopManager), "Update")]
        [HarmonyPostfix]
        private static void OnlineCoopManager_Update_CompletionDrainPostfix()
        {
            // Disable can turn off normal cutscene ticking inside a remote actor
            // callback. This postfix is outside OnlineCoopManager.Update's call
            // stack and services the retained one-shot callbacks only when no
            // actor is ambient.
            ServicePostScopeCompletionDrain();
        }

        private static MirroredFlowScriptCompletionDisposition
            OnMirroredFlowScriptEngineFinished(
            LocalSyncedCutscene localCutscene,
            string scriptName,
            CustomFlowScript.OnFinishedDelegate originalCallback = null)
        {
            MirroredFlowScriptCompletionDisposition disposition =
                DispatchPromotedNativeFlowFinished(
                    localCutscene,
                    scriptName,
                    CreateRemoteCutscenePresentationHooks(),
                    originalCallback);
            if (disposition ==
                MirroredFlowScriptCompletionDisposition.DeferredForActorScope)
            {
                RequestPostScopeCompletionDrain();
            }
            return disposition;
        }

        private static void ReleaseMirroredExecutionProtection(
            LocalSyncedCutscene localCutscene,
            string scriptName,
            bool actorBoundCompletion = true)
        {
            if (localCutscene == null ||
                !localCutscene.RemoteExecutionProtectionActive)
            {
                return;
            }

            localCutscene.RemoteExecutionProtectionActive = false;
            ReleaseObservedControlLease(
                localCutscene.RemoteExecutionControlLease);
            localCutscene.RemoteExecutionControlLease = null;
            if (localCutscene.CompletionSent &&
                !localCutscene.VisualTailActive)
            {
                localSyncedCutscenes.Remove(localCutscene);
            }
            CoopMod.Logger.LogInfo(
                actorBoundCompletion
                    ? "[CutsceneSync] Remote-presentation protection ended " +
                      $"after FlowScript \"{scriptName}\" engine completion"
                    : "[CutsceneSync] Remote-presentation protection ended " +
                      $"after fail-closed teardown of \"{scriptName}\"");
        }

        private static void CompleteLocalSyncedCutscenes(string reason)
        {
            PruneLocalSyncedCutscenes();

            for (int i = localSyncedCutscenes.Count - 1; i >= 0; i--)
            {
                CompleteLocalSyncedCutscene(localSyncedCutscenes[i], reason);
            }
        }

        private static void CompleteLocalSyncedCutscene(LocalSyncedCutscene localCutscene, string reason)
        {
            if (localCutscene == null || localCutscene.CompletionSent)
            {
                return;
            }

            if (localCutscene.MirrorsRemoteExecution)
            {
                if (!localCutscene.SuppressCompletionBroadcast)
                {
                    DispatchLocalPresentationRestored(
                        localCutscene,
                        reason,
                        CreateRemoteCutscenePresentationHooks());
                    return;
                }

                if (!TryEnterActorBinding(
                        localCutscene.RemoteActor,
                        localCutscene.RemoteActor == null
                            ? CSteamID.Nil
                            : new CSteamID(localCutscene.RemoteActor.SteamId),
                        "mirrored FlowScript completion callback",
                        out CharacterActorScope actorScope,
                        out CharacterHandleFailure failure))
                {
                    if (failure == CharacterHandleFailure.ActorContextMismatch)
                        return;

                    AbortMirroredLocalCutscene(
                        localCutscene,
                        "remote actor left or admission expired",
                        true);
                    return;
                }

                using (actorScope)
                    CompleteLocalSyncedCutsceneBound(localCutscene, reason);
                return;
            }

            CompleteLocalSyncedCutsceneBound(localCutscene, reason);
        }

        private static void CompleteLocalSyncedCutsceneBound(
            LocalSyncedCutscene localCutscene,
            string reason)
        {

            bool actorStillMoving =
                !localCutscene.MirrorsRemoteExecution &&
                NpcVisualSync.Instance?.AreLocalCutsceneActorsMoving() == true;
            if (actorStillMoving)
            {
                if (localCutscene.CompletionRequestedAt <= 0f)
                {
                    localCutscene.CompletionRequestedAt =
                        Time.realtimeSinceStartup;
                    localCutscene.CompletionReason = reason ?? "completion requested";
                    localCutscene.CompletionSettledAt = 0f;
                    localCutscene.VisualTailActive = true;
                    CompleteLocalSyncedCutscenePresentation(
                        localCutscene,
                        localCutscene.CompletionReason);
                    CoopMod.Logger.LogInfo(
                        $"[CutsceneSync] FlowScript \"{localCutscene.ScriptName}\" " +
                        "restored player control while an enrolled NPC is still moving; " +
                        "presentation completed and the actor will continue in a visual-only tail");
                    EndOwnedCutsceneDialogue(localCutscene);
                }
                return;
            }

            FinalizeLocalSyncedCutscene(localCutscene, reason);
            EndOwnedCutsceneDialogue(localCutscene);
        }

        // The cutscene this machine runs as owner finished: its shared dialogue
        // ends with it (DialogueSync keeps NPC-opened sessions to their own end).
        private static void EndOwnedCutsceneDialogue(
            LocalSyncedCutscene finished)
        {
            if (finished == null || finished.MirrorsRemoteExecution)
                return;
            DialogueSync.Instance?.EndOwnedCutsceneDialogue(finished.ScriptName);
        }

        private static void CompleteLocalSyncedCutscenePresentation(
            LocalSyncedCutscene localCutscene,
            string reason)
        {
            if (localCutscene == null || localCutscene.CompletionSent)
                return;

            if (!localCutscene.SuppressCompletionBroadcast)
            {
                DispatchLocalPresentationRestored(
                    localCutscene,
                    reason,
                    CreateRemoteCutscenePresentationHooks());
                return;
            }

            localCutscene.CompletionSent = true;
            if (localCutscene.MirrorsRemoteExecution &&
                !localCutscene.MirroredCompletionNotified)
            {
                localCutscene.MirroredCompletionNotified = true;
                NotifyMirroredCutsceneDialogueCompletion(localCutscene);
            }

            string ownership = localCutscene.SuppressCompletionBroadcast
                ? "mirrored remote"
                : "local synced";
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] {ownership} FlowScript " +
                $"\"{localCutscene.ScriptName}\" presentation completed ({reason})");
        }

        private static void TickPendingLocalSyncedCutsceneCompletions()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = localSyncedCutscenes.Count - 1; i >= 0; i--)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.VisualTailActive ||
                    local.CompletionRequestedAt <= 0f)
                {
                    continue;
                }

                float waitingFor = now - local.CompletionRequestedAt;
                bool moving =
                    NpcVisualSync.Instance?.AreLocalCutsceneActorsMoving() == true;
                if (moving &&
                    waitingFor < LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS)
                {
                    local.CompletionSettledAt = 0f;
                    continue;
                }

                if (!moving &&
                    waitingFor < LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS)
                {
                    if (local.CompletionSettledAt <= 0f)
                    {
                        local.CompletionSettledAt = now;
                        continue;
                    }
                    if (now - local.CompletionSettledAt <
                        LOCAL_ACTOR_COMPLETION_SETTLE_SECONDS)
                    {
                        continue;
                    }
                }

                string completionReason =
                    waitingFor >= LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS
                        ? "actor settle timeout"
                        : "enrolled actors settled";
                local.VisualTailActive = false;
                if (local.PendingLocalCompletionCallback == null &&
                    !local.RemoteExecutionProtectionActive)
                    localSyncedCutscenes.Remove(local);
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] FlowScript \"{local.ScriptName}\" " +
                    $"NPC visual tail ended ({completionReason})");
            }
        }

        private static void FinalizeLocalSyncedCutscene(
            LocalSyncedCutscene localCutscene,
            string reason)
        {
            FinalizeLocalSyncedCutscene(
                localCutscene,
                reason,
                CreateRemoteCutscenePresentationHooks());
        }

        private static void MarkDeferredCutsceneCompleted(PendingRemoteCutscene pending, string reason)
        {
            if (pending == null)
            {
                return;
            }

            int bufferedOps = pending.BufferedDialogueOps.Count;
            RememberCompletedDeferredCutscene(
                pending.SenderID,
                pending.Actor,
                pending.ScriptName,
                pending.OriginWorldPos,
                pending.OriginZoneId,
                pending.RunId);

            if (pendingRemoteCutscene == pending)
            {
                pendingRemoteCutscene = null;
            }

            CoopMod.Logger.LogInfo($"[CutsceneSync] Remote FlowScript \"{pending.ScriptName}\" {reason} while deferred — skipping replay and dropping {bufferedOps} buffered dialogue ops");
        }

        private static void MarkGerryDeferredCutsceneCompleted(PendingRemoteCutscene pending, string reason)
        {
            if (pending == null)
            {
                return;
            }

            pending.RemoteCompleted = true;
            ApplyGerryDigUpFinalWorldState(pending, reason);
            RememberCompletedDeferredCutscene(
                pending.SenderID,
                pending.Actor,
                pending.ScriptName,
                pending.OriginWorldPos,
                pending.OriginZoneId,
                pending.RunId);

            if (pendingRemoteCutscene == pending)
            {
                pendingRemoteCutscene = null;
            }

            CoopMod.Logger.LogInfo($"[CutsceneSync] Remote Gerry FlowScript {reason} while deferred — progression already synced, not replaying completed cinematic, dropped bufferedOps={pending.BufferedDialogueOps.Count}");
        }

        private static void RememberCompletedDeferredCutscene(
            CSteamID senderID,
            CharacterActorContext actor,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            object worldNamespace = null,
            ulong worldGeneration = 0UL)
        {
            if (actor == null || actor.SteamId != senderID.m_SteamID)
            {
                LogActorBindingRejection(
                    "completed cutscene record",
                    CharacterHandleFailure.InvalidHandle);
                return;
            }

            if (worldNamespace == null || worldGeneration == 0UL)
            {
                if (!TryCaptureRemoteCutsceneWorld(
                        out worldNamespace,
                        out worldGeneration))
                {
                    return;
                }
            }
            else if (!IsRemoteCutsceneWorldCurrent(
                         worldNamespace,
                         worldGeneration))
            {
                return;
            }

            CompletedDeferredMemory().Remember(
                senderID.m_SteamID,
                actor,
                worldNamespace,
                worldGeneration,
                scriptName,
                originWorldPos,
                originZoneId,
                runId,
                Time.realtimeSinceStartup);
        }

        // A run number of zero asks about any run of the cutscene (the walk frames carry none).
        private static bool WasDeferredCutsceneCompleted(
            CSteamID senderID,
            CharacterActorContext actor,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId)
        {
            if (actor == null || actor.SteamId != senderID.m_SteamID)
                return false;

            return CompletedDeferredMemory().WasCompleted(
                senderID.m_SteamID,
                actor,
                scriptName,
                originWorldPos,
                originZoneId,
                runId,
                Time.realtimeSinceStartup);
        }

        private static void PruneCompletedDeferredCutscenes()
        {
            retainedCompletedDeferredCutscenes?.Prune(Time.realtimeSinceStartup);
        }

        private static void PruneLocalSyncedCutscenes()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = localSyncedCutscenes.Count - 1; i >= 0; i--)
            {
                var localCutscene = localSyncedCutscenes[i];
                if (localCutscene.PendingRemoteEngineCompletion &&
                    (localCutscene.PendingRemoteEngineTerminalCleanup ||
                     HasPendingRemoteEngineCompletionExpired(localCutscene)) &&
                    !CharacterActorScope.TryGetCurrent(
                        out SteamIdCharacterHandle _,
                        out CharacterHandleFailure _))
                {
                    RetryPendingMirroredFlowScriptCompletion(
                        localCutscene,
                        CreateRemoteCutscenePresentationHooks());
                    if (!localSyncedCutscenes.Contains(localCutscene))
                        continue;
                }
                if ((localCutscene.RemoteExecutionProtectionActive &&
                     localCutscene.CompletionSent) ||
                    localCutscene.PendingRemoteEngineCompletion ||
                    localCutscene.PendingLocalCompletionCallback != null)
                {
                    // An engine that has not called back remains un-stoppable and
                    // protected. A called-back engine follows the bounded terminal
                    // path above instead of pinning this record forever.
                    continue;
                }
                if (localCutscene.MirrorsRemoteExecution &&
                    !localCutscene.CompletionSent &&
                    !TryValidateActorBinding(
                        localCutscene.RemoteActor,
                        localCutscene.RemoteActor == null
                            ? CSteamID.Nil
                            : new CSteamID(localCutscene.RemoteActor.SteamId),
                        "mirrored FlowScript lifecycle",
                        out CharacterHandleFailure actorFailure))
                {
                    if (actorFailure ==
                        CharacterHandleFailure.ActorContextMismatch)
                    {
                        continue;
                    }

                    if (remoteCutsceneSession != null &&
                        IsSameActorBinding(
                            remoteCutsceneSession.Actor,
                            localCutscene.RemoteActor))
                    {
                        TerminateRemoteCutsceneSession(
                            remoteCutsceneSession,
                            "mirrored FlowScript actor left or changed admission",
                            true);
                        return;
                    }

                    AbortMirroredLocalCutscene(
                        localCutscene,
                        "remote actor left or admission expired",
                        true);
                    continue;
                }

                bool timedOut =
                    now - localCutscene.StartedAt >
                        LOCAL_SYNCED_CUTSCENE_TTL;
                if (timedOut &&
                    localCutscene.MirrorsRemoteExecution &&
                    !localCutscene.CompletionSent)
                {
                    if (remoteCutsceneSession != null &&
                        IsSameActorBinding(
                            remoteCutsceneSession.Actor,
                            localCutscene.RemoteActor))
                    {
                        TerminateRemoteCutsceneSession(
                            remoteCutsceneSession,
                            "mirrored FlowScript timeout",
                            true);
                        return;
                    }

                    AbortMirroredLocalCutscene(
                        localCutscene,
                        "mirrored FlowScript timeout",
                        true);
                    continue;
                }
                if ((localCutscene.CompletionSent &&
                     !localCutscene.VisualTailActive &&
                     localCutscene.PendingLocalCompletionCallback == null) ||
                    (timedOut &&
                     !localCutscene.RemoteExecutionProtectionActive))
                {
                    localSyncedCutscenes.RemoveAt(i);
                }
            }
        }

        private static bool HasActiveMirroredLocalCutsceneWithoutPruning()
        {
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (local.MirrorsRemoteExecution &&
                    (!local.CompletionSent ||
                     local.RemoteExecutionProtectionActive))
                    return true;
            }

            return false;
        }

        private static bool HasActiveLocalSyncedCutscene(
            string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName))
                return false;

            PruneLocalSyncedCutscenes();
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.CompletionSent &&
                    string.Equals(
                        local.ScriptName,
                        scriptName,
                        System.StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void CaptureMirroredCutsceneDialogueLifetime(
            LocalSyncedCutscene local,
            RemoteCutsceneSession session)
        {
            if (local == null || session == null ||
                local.MirroredDialogueLifetime != null)
            {
                return;
            }

            RetainedDialogueRecord origin =
                DialogueSync.Instance?.CaptureSelectedRetainedBubbleOwner(
                    session.Actor);
            // A null capture is still final: never let completion retarget a
            // dialogue record that began after this engine.
            local.MirroredDialogueLifetime =
                new MirroredCutsceneDialogueLifetime(origin);
        }

        private static void NotifyMirroredCutsceneDialogueCompletion(
            LocalSyncedCutscene local)
        {
            if (local?.MirroredDialogueLifetime == null)
                return;

            local.MirroredDialogueLifetime.NotifyCompletion(
                exactRecord =>
                {
                    if (exactRecord is RetainedDialogueRecord retained)
                    {
                        DialogueSync.Instance?
                            .NotifyMirroredLocalCutsceneFinished(
                                local.RemoteActor,
                                retained);
                    }
                });
        }

        internal static bool HasActiveMirroredLocalCutscene()
        {
            PruneLocalSyncedCutscenes();
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (local.MirrorsRemoteExecution &&
                    (!local.CompletionSent ||
                     local.RemoteExecutionProtectionActive))
                    return true;
            }

            return false;
        }

        internal static bool IsAuthoritativeNpcAnimationWindowActive()
        {
            PruneLocalSyncedCutscenes();
            if (isGerryDigUpCutsceneActive)
                return true;

            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                if ((!localSyncedCutscenes[i].CompletionSent ||
                     localSyncedCutscenes[i].VisualTailActive) &&
                    !localSyncedCutscenes[i].MirrorsRemoteExecution)
                    return true;
            }

            return false;
        }

        internal static bool IsNpcNetworkPuppetWindowActive()
        {
            RemoteCutsceneSession session = remoteCutsceneSession;
            bool activeSession =
                session != null &&
                !session.MirrorsLocalExecution &&
                IsRemoteCutsceneSessionLiveForVisuals(session);
            return activeSession || IsRemoteNpcVisualTailActive();
        }

        internal static bool HasRemoteNpcVisualAuthority()
        {
            RemoteCutsceneSession session = remoteCutsceneSession;
            bool activeSession =
                session != null &&
                !session.MirrorsLocalExecution &&
                IsRemoteCutsceneSessionLiveForVisuals(session);
            return activeSession || IsRemoteNpcVisualTailActive();
        }

        internal static bool HasLocalNpcVisualAuthority()
        {
            PruneLocalSyncedCutscenes();
            if (isGerryDigUpCutsceneActive)
                return true;

            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if ((!local.CompletionSent || local.VisualTailActive) &&
                    !local.MirrorsRemoteExecution)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRemoteNpcVisualTailActive()
        {
            return remoteNpcVisualTail != null &&
                   Time.realtimeSinceStartup - remoteNpcVisualTail.StartedAt <
                       LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS &&
                   remoteNpcVisualTail.Actor != null &&
                   remoteNpcVisualTail.Actor.SteamId ==
                       remoteNpcVisualTail.SenderID.m_SteamID &&
                   IsRemoteCutsceneActorCurrent(remoteNpcVisualTail.Actor) &&
                   IsRemoteCutsceneWorldCurrent(
                       remoteNpcVisualTail.WorldNamespace,
                       remoteNpcVisualTail.WorldGeneration);
        }

        private static bool IsRemoteCutsceneSessionLiveForVisuals(
            RemoteCutsceneSession session)
        {
            return session != null &&
                   Time.realtimeSinceStartup - session.StartedAt <=
                       REMOTE_CUTSCENE_SESSION_TIMEOUT &&
                   IsSelectedRemoteCutsceneCurrent(session);
        }

        internal static void NotifyRemoteNpcVisualEpochEnded(
            CSteamID senderID)
        {
            if (remoteNpcVisualTail == null ||
                remoteNpcVisualTail.SenderID != senderID)
            {
                return;
            }

            remoteNpcVisualTail = null;
            CoopMod.Logger.LogInfo(
                "[CutsceneSync] Remote NPC visual tail completed");
        }

        internal static bool IsLocalCutsceneNpcActor(WorldGameObject wgo)
        {
            return isGerryDigUpCutsceneActive &&
                   wgo != null &&
                   (string.Equals(
                        wgo.obj_id,
                        GERRY_WGO_ID,
                        System.StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        wgo.obj_id,
                        DONKEY_WGO_ID,
                        System.StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryCaptureAndEnterRemoteActor(
            CSteamID senderID,
            string boundary,
            out CharacterActorContext actor,
            out CharacterActorScope scope)
        {
            scope = null;
            if (!TryCaptureRemoteActor(senderID, boundary, out actor))
                return false;

            if (!TryEnterActorBinding(
                    actor,
                    senderID,
                    boundary,
                    out scope,
                    out CharacterHandleFailure failure))
            {
                LogActorBindingRejection(boundary, failure);
                actor = null;
                return false;
            }

            return true;
        }

        private static bool TryCaptureRemoteActor(
            CSteamID senderID,
            string boundary,
            out CharacterActorContext actor)
        {
            actor = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (senderID == CSteamID.Nil ||
                online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                LogActorBindingRejection(
                    boundary,
                    CharacterHandleFailure.NotAdmitted);
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolve(
                    senderID,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out actor,
                    out failure))
            {
                LogActorBindingRejection(boundary, failure);
                actor = null;
                return false;
            }

            return true;
        }

        private static bool TryEnterRemoteCutsceneActor(
            RemoteCutsceneSession session,
            string boundary,
            out CharacterActorScope scope)
        {
            return TryEnterActorBinding(
                session?.Actor,
                session?.SenderID ?? CSteamID.Nil,
                boundary,
                out scope,
                out CharacterHandleFailure failure) ||
                LogAndRejectActorBinding(boundary, failure);
        }

        private static bool TryEnterDeferredCatchUpActor(
            string boundary,
            out CharacterActorScope scope)
        {
            return TryEnterActorBinding(
                deferredCatchUpActor,
                deferredCatchUpSenderID,
                boundary,
                out scope,
                out CharacterHandleFailure failure) ||
                LogAndRejectActorBinding(boundary, failure);
        }

        private static bool TryValidateActorBinding(
            CharacterActorContext actor,
            CSteamID senderID,
            string boundary,
            out CharacterHandleFailure failure)
        {
            if (!TryEnterActorBinding(
                    actor,
                    senderID,
                    boundary,
                    out CharacterActorScope scope,
                    out failure))
            {
                if (failure !=
                    CharacterHandleFailure.ActorContextMismatch)
                {
                    LogActorBindingRejection(boundary, failure);
                }
                return false;
            }

            scope.Dispose();
            return true;
        }

        private static bool TryValidateActorIdentity(
            CharacterActorContext actor,
            CSteamID senderID,
            string boundary,
            out CharacterHandleFailure failure)
        {
            if (actor == null || senderID == CSteamID.Nil ||
                actor.SteamId != senderID.m_SteamID)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                failure = CharacterHandleFailure.NotAdmitted;
                return false;
            }

            if (!actor.TryResume(
                    out SteamIdCharacterHandle handle,
                    out failure) ||
                handle == null || handle.SteamId != senderID.m_SteamID)
            {
                if (failure == CharacterHandleFailure.None)
                    failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool TryEnterActorBinding(
            CharacterActorContext actor,
            CSteamID senderID,
            string boundary,
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (actor == null ||
                senderID == CSteamID.Nil ||
                actor.SteamId != senderID.m_SteamID)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                failure = CharacterHandleFailure.NotAdmitted;
                return false;
            }

            return actor.TryEnter(out scope, out failure);
        }

        private static bool LogAndRejectActorBinding(
            string boundary,
            CharacterHandleFailure failure)
        {
            LogActorBindingRejection(boundary, failure);
            return false;
        }

        private static void LogActorBindingRejection(
            string boundary,
            CharacterHandleFailure failure)
        {
            if (actorBindingDiagnosticCount >=
                MAX_ACTOR_BINDING_DIAGNOSTICS)
            {
                return;
            }

            actorBindingDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                $"[CutsceneSync] Rejected {boundary}: actor binding {failure}" +
                (actorBindingDiagnosticCount ==
                    MAX_ACTOR_BINDING_DIAGNOSTICS
                    ? " (further actor-binding diagnostics suppressed)"
                    : string.Empty));
        }

        private static bool IsSameActorBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return left != null &&
                   right != null &&
                   left.SteamId == right.SteamId &&
                   left.SessionGeneration == right.SessionGeneration &&
                   left.AdmissionGeneration == right.AdmissionGeneration;
        }

        private static bool HasDifferentCurrentActor(
            CharacterActorContext expected)
        {
            return expected != null &&
                   CharacterActorScope.TryGetCurrent(
                       out SteamIdCharacterHandle current,
                       out CharacterHandleFailure _) &&
                   current.SteamId != expected.SteamId;
        }

        private static void TerminateRemoteCutsceneSession(
            RemoteCutsceneSession session,
            string reason,
            bool restoreControls)
        {
            TerminateExactPresentationSafely(
                session,
                reason,
                restoreControls,
                CreateRemoteCutscenePresentationHooks());
        }

        private static RemoteCutscenePresentationHooks
            CreateRemoteCutscenePresentationHooks()
        {
            return new RemoteCutscenePresentationHooks
            {
                GetVisibleLocalDialogueWidgets =
                    OnlineDialoguePatches
                        .GetVisibleLocalDialogueWidgets,
                HasIndependentLocalNpcVisualAuthority =
                    NpcInteractionSyncPatches
                        .HasLocalNpcVisualAuthority,
                PrepareActivation = PrepareRemoteCutsceneActivation,
                ApplyActivationEffects =
                    ApplyRemoteCutsceneActivationEffects,
                IsGerryCampaignSession = session =>
                    IsGerryDigUpScript(session?.ScriptName),
                TryAuthorizeGerryCampaignSideEffects =
                    (RemoteCutsceneSession session,
                        out string rejectionCode) =>
                        TryAuthorizeGerryCampaignSideEffects(
                            session?.SenderID ?? CSteamID.Nil,
                            session?.Actor,
                            out rejectionCode),
                ApplyGerryCampaignSideEffects = session =>
                    ApplyGerryDigUpProgression(
                        CreateLiveGerryState(session),
                        "live remote cutscene session"),
                LogGerryCampaignSideEffectRejection =
                    LogGerrySideEffectRejection,
                EnsureSharedDialogueOwner = session =>
                    EnsureSharedCutsceneDialogueOwner(
                        StoryCatalogRuntime
                            .RequiresLobbyHostDialogueOwner(
                                session?.ScriptName)
                            ? CSteamID.Nil
                            : session?.SenderID ?? CSteamID.Nil),
                EnsureObservedDialogueOwner = session =>
                {
                    if (session != null && session.SenderID != CSteamID.Nil)
                        DialogueSync.Instance?.EnsureCutsceneDialogueOwner(
                            session.SenderID);
                },
                ReleaseObservedDialogue = (actor, exactRecord) =>
                {
                    if (exactRecord is RetainedDialogueRecord retained)
                        DialogueSync.Instance?
                            .NotifyMirroredLocalCutsceneFinished(actor, retained);
                },
                CaptureDialogueOrigin = actor =>
                    DialogueSync.Instance?
                        .CaptureSelectedRetainedBubbleOwner(actor),
                AcquireControlLease =
                    (actor, reason, showLetterbox) =>
                    {
                        if (actor == null ||
                            !CharacterActorScope.TryGetCurrent(
                                out SteamIdCharacterHandle currentHandle,
                                out CharacterHandleFailure _) ||
                            !SteamIdCharacterResolver
                                .TryCaptureActorContext(
                                    currentHandle,
                                    out CharacterActorContext currentActor,
                                    out CharacterHandleFailure _) ||
                            !currentActor.IsSameCurrentAdmissionAs(actor))
                        {
                            return null;
                        }

                        bool mirrorLease = string.Equals(
                            reason,
                            "mirrored remote FlowScript",
                            System.StringComparison.Ordinal);
                        return AcquireObservedControlLease(
                            showLetterbox,
                            reason,
                            !mirrorLease);
                    },
                ReleaseControlLease = (lease, exactRetiringEngine) =>
                {
                    ReleaseObservedControlLease(
                        lease,
                        exactRetiringEngine);
                },
                GetControlLeaseReleaseHooks =
                    CreateObservedControlLeaseReleaseHooks,
                RunFlowScript = RunRemoteFlowScript,
                GetRemotePlayerPosition = session =>
                {
                    var remote =
                        OnlineCoopManager.Instance?.GetRemotePlayer(
                            session?.SenderID ?? CSteamID.Nil);
                    return remote?.transform == null
                        ? (Vector3?)null
                        : remote.transform.position;
                },
                GetFreshMirrorLocalPosition = () =>
                {
                    var localPlayer = MainGame.me?.player;
                    return localPlayer?.transform == null
                        ? (Vector3?)null
                        : localPlayer.transform.position;
                },
                GetFreshMirrorLocalZoneId = GetLocalPlayerZoneId,
                IsLocalCompletionActorCurrent = actor =>
                {
                    if (actor == null ||
                        !SteamIdCharacterResolver.TryResolveLocal(
                            out SteamIdCharacterHandle localHandle,
                            out CharacterHandleFailure _) ||
                        !SteamIdCharacterResolver.TryCaptureActorContext(
                            localHandle,
                            out CharacterActorContext currentActor,
                            out CharacterHandleFailure _))
                    {
                        return false;
                    }

                    return currentActor.IsSameCurrentAdmissionAs(actor);
                },
                AreLocalCutsceneActorsMoving = () =>
                    NpcVisualSync.Instance?.AreLocalCutsceneActorsMoving() == true,
                IsWithinParticipationScope = position =>
                    ShouldActivateScopedCutscene(
                        position,
                        string.Empty,
                        out string _) &&
                    (!joiningRunningScene ||
                     IsWithinLiveJoinDistance(position)),
                BeginObservedMovement = session =>
                    OnlineCoopManager.Instance?
                        .BeginObservedCutsceneFollow(
                            session.SenderID,
                            session.Actor),
                StartObservedJoinWalk =
                    (movement, session, position, facing) =>
                        OnlineCoopManager.Instance != null &&
                        OnlineCoopManager.Instance.StartLiveCutsceneJoinWalk(
                            movement,
                            session.SenderID,
                            position,
                            facing),
                ApplyRemoteCamera = session =>
                {
                    if (session?.CameraState != null)
                    {
                        ApplyRemoteCutsceneCamera(
                            session,
                            session.CameraState);
                    }
                },
                EndObservedMovement = (movement, reason) =>
                    OnlineCoopManager.Instance?
                        .EndObservedCutsceneFollow(movement, reason),
                RestoreRemoteCamera = RestoreRemoteCutsceneCamera,
                NotifyDialogueOriginFinished =
                    NotifyMirroredCutsceneDialogueCompletion,
                ApplyParticipantFacing = session =>
                    ApplyCataloguedParticipantFacing(
                        session.ScriptName,
                        "remote cutscene presentation completed"),
                ApplyLocalCompletionFacing = local =>
                    ApplyCataloguedParticipantFacing(
                        local.ScriptName,
                        "authoritative cutscene completed"),
                EnsureLocalPersonalItemGrantAllocation =
                    QuestSideEffectSync
                        .EnsureLocalCutscenePersonalItemGrantAllocation,
                SendLocalCutsceneComplete = local =>
                {
                    SceneStartApprovalGate.NoteRunEnded(
                        SteamUser.GetSteamID().m_SteamID,
                        StoryCatalogRuntime.CopyKeyOf(local.ScriptName));
                    SteamP2PManager.Instance?.SendCutsceneComplete(
                        local.ScriptName,
                        local.OriginWorldPos,
                        local.OriginZoneId,
                        local.RunId);
                },
                LogLocalCompletion = message =>
                    CoopMod.Logger.LogInfo(message),
                RequestPostScopeCompletionDrain =
                    RequestPostScopeCompletionDrain,
                RequiresLocalFlowScriptMirror =
                    StoryCatalogRuntime.RequiresLocalFlowScriptMirror,
                RememberCompletedPresentation = (session, completed) =>
                    RememberCompletedDeferredCutscene(
                        session.SenderID,
                        session.Actor,
                        session.ScriptName,
                        session.OriginWorldPos,
                        session.OriginZoneId,
                        session.RunId,
                        completed.WorldNamespace,
                        completed.WorldGeneration),
                ApplyCompletionEffects =
                    ApplyRemoteCutsceneCompletionEffects,
                ReportFailure = exception =>
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Remote presentation cleanup failed: " +
                        exception.Message)
            };
        }

        private static void AbortMirroredLocalCutscene(
            LocalSyncedCutscene localCutscene,
            string reason,
            bool restoreControls)
        {
            if (localCutscene == null)
                return;

            bool newlyAborted = AbortMirroredLocalCutsceneWithPolicy(
                localCutscene,
                restoreControls,
                CreateRemoteCutscenePresentationHooks(),
                () => CleanupObservedPresentation(
                    localCutscene.RemoteActor,
                    reason,
                    false));

            if (newlyAborted)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneSync] Aborted mirrored FlowScript \"{localCutscene.ScriptName}\" ({reason})" +
                    (localCutscene.RemoteExecutionProtectionActive
                        ? "; engine protection retained"
                        : string.Empty));
            }
        }

        private static void CleanupObservedPresentation(
            CharacterActorContext actor,
            string reason,
            bool restoreControls,
            ObservedMovementPresentation movementPresentation = null,
            RemoteCutsceneSession cameraSession = null)
        {
            if (cameraSession != null)
                RestoreRemoteCutsceneCamera(cameraSession, reason);
            if (movementPresentation != null)
            {
                try
                {
                    OnlineCoopManager.Instance?
                        .EndObservedCutsceneFollow(
                            movementPresentation,
                            reason);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Failed to end owned observed movement/follow: " +
                        ex.Message);
                }
            }

            if (restoreControls)
                UnlockLocalPlayerAfterCutscene(actor);
        }

        private static bool TryJoinRemoteCutsceneSession(
            string reason,
            bool requireProximity)
        {
            RemoteCutsceneSession session = remoteCutsceneSession;
            return session != null &&
                   TryActivateSelectedRemoteCutscene(
                       session,
                       reason,
                       requireProximity,
                       CreateRemoteCutscenePresentationHooks());
        }

        /// <summary>
        /// The player running the remote scene this player has joined, while
        /// that scene is still live.
        /// </summary>
        internal static bool TryGetJoinedSceneRunner(out CSteamID runner)
        {
            RemoteCutsceneSession session = remoteCutsceneSession;
            if (session != null && session.IsParticipating &&
                session.SenderID != CSteamID.Nil &&
                IsRemoteCutsceneSessionLiveForVisuals(session))
            {
                runner = session.SenderID;
                return true;
            }
            runner = CSteamID.Nil;
            return false;
        }

        internal static bool ShouldKeepLocalPlayerLocked(CSteamID senderID)
        {
            return remoteCutsceneSession != null &&
                   remoteCutsceneSession.SenderID == senderID &&
                   remoteCutsceneSession.IsParticipating &&
                   IsRemoteCutsceneSessionLiveForVisuals(
                       remoteCutsceneSession);
        }

        internal static bool IsCutsceneSessionActive(string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName))
                return false;

            PruneLocalSyncedCutscenes();
            for (int i = 0; i < localSyncedCutscenes.Count; i++)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.CompletionSent &&
                    string.Equals(
                        local.ScriptName,
                        scriptName,
                        System.StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return remoteCutsceneSession != null &&
                string.Equals(
                    remoteCutsceneSession.ScriptName,
                    scriptName,
                    System.StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasLiveRemoteCutsceneSession(CSteamID senderID)
        {
            return remoteCutsceneSession != null &&
                   remoteCutsceneSession.SenderID == senderID &&
                   IsRemoteCutsceneSessionLiveForVisuals(
                       remoteCutsceneSession);
        }

        /// <summary>
        /// Whether another player's story scene is live on this game right now: its script, and any reward it hands
        /// out, runs in that player's game, while this game only watches.
        /// </summary>
        internal static bool HasAnyLiveRemoteCutsceneSession() =>
            remoteCutsceneSession != null && IsRemoteCutsceneSessionLiveForVisuals(remoteCutsceneSession);

        internal static bool IsAwaitingLocalParticipation()
        {
            return remoteCutsceneSession != null &&
                   !remoteCutsceneSession.IsParticipating &&
                   IsRemoteCutsceneSessionLiveForVisuals(
                       remoteCutsceneSession);
        }

        private static bool IsMatchingRemoteCutscene(RemoteCutsceneSession cutscene, CSteamID senderID, string scriptName)
        {
            return IsMatchingRemoteCutscene(
                cutscene,
                senderID,
                null,
                scriptName);
        }

        private static bool TryClaimExactRemoteDuplicateSuppression(
            RemoteCutsceneSession session,
            string scriptName)
        {
            if (session == null || !session.IsParticipating ||
                session.MirrorsLocalExecution ||
                !string.Equals(
                    session.ScriptName,
                    scriptName,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!TryValidateActorBinding(
                    session.Actor,
                    session.SenderID,
                    "duplicate local FlowScript suppression",
                    out CharacterHandleFailure failure))
            {
                // A cross-actor nested call belongs to that other active actor;
                // it must not tear down or inherit this session. A genuinely stale
                // admission can be closed before the local script proceeds.
                if (failure !=
                    CharacterHandleFailure.ActorContextMismatch)
                {
                    TerminateRemoteCutsceneSession(
                        session,
                        "duplicate suppression admission expired",
                        true);
                }
                return false;
            }

            WorldGameObject localPlayer = MainGame.me?.player;
            if (localPlayer == null ||
                session.OriginWorldPos == Vector3.zero ||
                string.IsNullOrEmpty(session.OriginZoneId))
            {
                return false;
            }

            string localZone = GetLocalPlayerZoneId();
            return !string.IsNullOrEmpty(localZone) &&
                   string.Equals(
                       localZone,
                       session.OriginZoneId,
                       System.StringComparison.OrdinalIgnoreCase) &&
                   Distance2D(
                       localPlayer.transform.position,
                       session.OriginWorldPos) <=
                       CUTSCENE_ORIGIN_MATCH_TOLERANCE;
        }

        private static bool IsMatchingRemoteCutscene(
            RemoteCutsceneSession cutscene,
            CSteamID senderID,
            CharacterActorContext actor,
            string scriptName)
        {
            return cutscene != null &&
                   cutscene.SenderID == senderID &&
                   (actor == null ||
                    IsSameActorBinding(cutscene.Actor, actor)) &&
                   string.Equals(cutscene.ScriptName, scriptName, System.StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLobbyHostSender(CSteamID senderID)
        {
            CSteamID owner =
                SteamLobbyManager.Instance?.GetLobbyOwner() ?? CSteamID.Nil;
            return owner != CSteamID.Nil && senderID == owner;
        }

        private static PendingRemoteCutscene CreateLiveGerryState(RemoteCutsceneSession session)
        {
            PendingRemoteCutscene state = CreateGerryState(session);
            if (state != null) state.LeavesPlayerTaskToHostEvent = true;
            return state;
        }

        private static PendingRemoteCutscene CreateGerryState(RemoteCutsceneSession session)
        {
            return new PendingRemoteCutscene
            {
                SenderID = session.SenderID,
                Actor = session.Actor,
                ScriptName = session.ScriptName,
                OriginWorldPos = session.OriginWorldPos,
                Facing = session.Facing,
                OriginZoneId = session.OriginZoneId,
                RunId = session.RunId,
                WorldNamespace = session.WorldNamespace,
                WorldGeneration = session.WorldGeneration,
                ReceivedAt = session.StartedAt,
                CampaignSideEffectsAuthorized =
                    session.CampaignSideEffectsAuthorized
            };
        }

        private static IEnumerator FastForwardBufferedDialogue(
            List<DeferredDialogueOp> bufferedOps,
            string scriptName,
            CharacterActorContext actor)
        {
            // Let the FlowScript create its first bubble/choice before applying queued inputs.
            yield return null;

            for (int i = 0; i < bufferedOps.Count; i++)
            {
                var op = bufferedOps[i];
                float deadline = Time.realtimeSinceStartup + DEFERRED_FAST_FORWARD_STEP_TIMEOUT;
                while (!HasActiveDialogueUI() && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                }

                if (op.Type == DeferredDialogueOpType.Choice)
                {
                    DialogueSync.Instance?.ApplyRemoteDialogueChoiceNow(
                        op.ChoiceIndex,
                        op.ChoiceText,
                        op.MenuOwnerSteamId,
                        op.MenuGeneration,
                        op.ChoiceActor);
                }
                else
                {
                    DialogueSync.Instance?.ApplyRemoteDialogueAdvanceNow(actor);
                }

                // Process next op immediately — no artificial delay.
                // The while loop above already waits for the dialogue UI to appear.
                yield return null;
            }

            CoopMod.Logger.LogInfo($"[CutsceneSync] Fast-forwarded {bufferedOps.Count} deferred dialogue ops for \"{scriptName}\"");
        }

        private static bool HasActiveDialogueUI()
        {
            if (SpeechBubbleGUI.all != null && SpeechBubbleGUI.all.Count > 0)
            {
                return true;
            }

            var multiAnswer = GUIElements.me?.multi_answer;
            return multiAnswer != null && multiAnswer.gameObject.activeInHierarchy;
        }

        public static bool ConsumeDeferredCatchUpDialogueCaptureSuppression()
        {
            if (suppressedDeferredCatchUpDialogueCaptures <= 0)
            {
                return false;
            }

            suppressedDeferredCatchUpDialogueCaptures--;
            return true;
        }

        private static void BeginDeferredCutsceneCatchUp(
            List<DeferredDialogueOp> bufferedOps,
            string scriptName,
            CSteamID senderID,
            CharacterActorContext actor)
        {
            deferredCatchUpDialogueOps.Clear();
            deferredCatchUpConsumedMenuGenerations.Clear();
            if (bufferedOps == null ||
                bufferedOps.Count == 0 ||
                actor == null ||
                actor.SteamId != senderID.m_SteamID)
            {
                EndDeferredCutsceneCatchUp("no buffered ops");
                return;
            }

            for (int i = 0;
                 i < bufferedOps.Count &&
                 i < MAX_DEFERRED_DIALOGUE_OPS;
                 i++)
            {
                DeferredDialogueOp op = bufferedOps[i];
                if (op == null ||
                    (op.Type == DeferredDialogueOpType.Choice &&
                     (op.MenuOwnerSteamId != senderID.m_SteamID ||
                      !IsSameActorBinding(op.MenuOwnerActor, actor) ||
                      !TryValidateActorIdentity(
                          op.ChoiceActor,
                          op.ChoiceActor == null
                              ? CSteamID.Nil
                              : new CSteamID(op.ChoiceActor.SteamId),
                          "buffered deferred choice actor",
                          out CharacterHandleFailure _))))
                {
                    EndDeferredCutsceneCatchUp(
                        "buffered menu owner or chooser binding mismatch");
                    return;
                }
                deferredCatchUpDialogueOps.Enqueue(op);
            }

            deferredCatchUpScriptName = scriptName ?? "";
            deferredCatchUpSenderID = senderID;
            deferredCatchUpActor = actor;
            CoopMod.Logger.LogInfo($"[CutsceneSync] Catching up deferred FlowScript \"{deferredCatchUpScriptName}\" from {deferredCatchUpDialogueOps.Count} buffered dialogue ops");
        }

        private static void EndDeferredCutsceneCatchUp(string reason)
        {
            if (deferredCatchUpSenderID == CSteamID.Nil &&
                deferredCatchUpActor == null &&
                deferredCatchUpDialogueOps.Count == 0)
            {
                return;
            }

            int remaining = deferredCatchUpDialogueOps.Count;
            string scriptName = deferredCatchUpScriptName;
            deferredCatchUpDialogueOps.Clear();
            deferredCatchUpConsumedMenuGenerations.Clear();
            deferredCatchUpSenderID = CSteamID.Nil;
            deferredCatchUpActor = null;
            deferredCatchUpScriptName = "";
            suppressedDeferredCatchUpDialogueCaptures = 0;
            CoopMod.Logger.LogInfo($"[CutsceneSync] Deferred FlowScript catch-up ended ({reason}), script=\"{scriptName}\", remainingOps={remaining}");
        }

        private static void AbortDeferredCutsceneCatchUp(string reason)
        {
            CharacterActorContext actor = deferredCatchUpActor;
            string scriptName = deferredCatchUpScriptName;
            EndDeferredCutsceneCatchUp(reason);

            RemoteCutsceneSession session = remoteCutsceneSession;
            if (session != null &&
                IsSameActorBinding(session.Actor, actor) &&
                (string.IsNullOrEmpty(scriptName) ||
                 string.Equals(
                     session.ScriptName,
                     scriptName,
                     System.StringComparison.OrdinalIgnoreCase)))
            {
                TerminateRemoteCutsceneSession(session, reason, true);
                return;
            }

            for (int i = localSyncedCutscenes.Count - 1; i >= 0; i--)
            {
                LocalSyncedCutscene local = localSyncedCutscenes[i];
                if (!local.MirrorsRemoteExecution ||
                    (local.CompletionSent &&
                     !local.RemoteExecutionProtectionActive) ||
                    !IsSameActorBinding(local.RemoteActor, actor) ||
                    (!string.IsNullOrEmpty(scriptName) &&
                     !string.Equals(
                         local.ScriptName,
                         scriptName,
                         System.StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                AbortMirroredLocalCutscene(local, reason, true);
                return;
            }

            // No owning session or mirrored execution remains from which an
            // exact control token can be recovered. Tear down presentation only;
            // never guess at an actor-matching lease owned by another lane.
            CleanupObservedPresentation(actor, reason, false);
            CoopMod.Logger.LogWarning(
                "[CutsceneSync] Closed orphaned deferred catch-up presentation " +
                "without releasing an unowned control lease");
        }

        private static void CleanupDeferredCutsceneCatchUpIfIdle(string reason)
        {
            if (deferredCatchUpSenderID != CSteamID.Nil && deferredCatchUpDialogueOps.Count == 0)
            {
                EndDeferredCutsceneCatchUp(reason);
            }
        }

        private static bool IsDeferredCutsceneCatchUpActive(
            CSteamID senderID,
            CharacterActorContext actor)
        {
            return deferredCatchUpSenderID != CSteamID.Nil &&
                   deferredCatchUpSenderID == senderID &&
                   IsSameActorBinding(deferredCatchUpActor, actor);
        }

        private static bool TryPeekDeferredCatchUpOp(DeferredDialogueOpType expectedType, out DeferredDialogueOp op)
        {
            op = null;
            if (deferredCatchUpSenderID == CSteamID.Nil || deferredCatchUpDialogueOps.Count == 0)
            {
                CleanupDeferredCutsceneCatchUpIfIdle("caught up");
                return false;
            }

            op = deferredCatchUpDialogueOps.Peek();
            return op.Type == expectedType;
        }

        private static DeferredDialogueOp DequeueDeferredCatchUpOp()
        {
            DeferredDialogueOp op = deferredCatchUpDialogueOps.Dequeue();
            CleanupDeferredCutsceneCatchUpIfIdle("caught up");
            return op;
        }

        private static string ResolveCatchUpChoiceAnswer(List<AnswerVisualData> answers, DeferredDialogueOp op)
        {
            if (op == null ||
                op.MenuOwnerSteamId == 0UL ||
                op.MenuOwnerSteamId !=
                    deferredCatchUpSenderID.m_SteamID ||
                !IsSameActorBinding(
                    op.MenuOwnerActor,
                    deferredCatchUpActor) ||
                op.ChoiceActor == null ||
                op.MenuGeneration == 0UL ||
                op.MenuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                return null;
            }

            if (answers == null || op.ChoiceIndex < 0 ||
                op.ChoiceIndex >= op.MenuAnswerIdCount ||
                op.MenuAnswerIdCount == 0 ||
                op.MenuAnswerIdCount > 64 ||
                string.IsNullOrEmpty(op.ChoiceText))
            {
                return null;
            }

            var save = MainGame.me?.save;
            if (save == null)
            {
                return null;
            }

            int visibleIndex = 0;
            for (int i = 0;
                 i < answers.Count && visibleIndex <= 64;
                 i++)
            {
                AnswerVisualData answer = answers[i];
                if (answer == null || string.IsNullOrEmpty(answer.id))
                {
                    continue;
                }

                bool isLockedPhrase =
                    answer.id[0] == '@' &&
                    (save.unlocked_phrases == null ||
                     !save.unlocked_phrases.Contains(answer.id));
                bool isBlacklisted =
                    save.black_list_of_phrases != null &&
                    save.black_list_of_phrases.Contains(answer.id);
                if (isLockedPhrase || isBlacklisted)
                {
                    continue;
                }

                if (visibleIndex >= op.MenuAnswerIdCount ||
                    !string.Equals(
                        answer.id,
                        op.GetMenuAnswerId(visibleIndex),
                        System.StringComparison.Ordinal))
                {
                    return null;
                }

                visibleIndex++;
            }

            if (visibleIndex != op.MenuAnswerIdCount)
                return null;

            string selectedAnswer =
                op.GetMenuAnswerId(op.ChoiceIndex);
            return string.Equals(
                selectedAnswer,
                op.ChoiceText,
                System.StringComparison.Ordinal)
                ? selectedAnswer
                : null;
        }

        private static bool IsWithinLiveJoinDistance(Vector3 runnerPosition)
        {
            var localPlayer = MainGame.me?.player;
            return localPlayer != null &&
                Distance2D(localPlayer.transform.position, runnerPosition) <=
                    LIVE_JOIN_DISTANCE;
        }

        private static bool ShouldActivateScopedCutscene(Vector3 originWorldPos, string originZoneId, out string reason)
        {
            reason = "";

            // If a caller used the legacy overload and provided no useful scope, keep the old behavior.
            if (originWorldPos == Vector3.zero && string.IsNullOrEmpty(originZoneId))
            {
                reason = "no scope metadata";
                return true;
            }

            var localPlayer = MainGame.me?.player;
            if (localPlayer == null)
            {
                reason = "local player unavailable";
                return false;
            }

            string localZoneId = GetLocalPlayerZoneId();
            if (!string.IsNullOrEmpty(originZoneId) &&
                !string.Equals(localZoneId, originZoneId, System.StringComparison.OrdinalIgnoreCase))
            {
                reason = $"zone mismatch local='{localZoneId}' origin='{originZoneId}'";
                return false;
            }

            float distance = Distance2D(localPlayer.transform.position, originWorldPos);
            if (distance > CUTSCENE_ACTIVATION_DISTANCE)
            {
                reason = $"distance {distance:F1} > {CUTSCENE_ACTIVATION_DISTANCE:F1}";
                return false;
            }

            reason = $"in scope distance={distance:F1}, zone='{localZoneId}'";
            return true;
        }

        private static void BeginGerryDigUpCutsceneIfNeeded(string scriptName, string reason)
        {
            if (!IsGerryDigUpScript(scriptName))
            {
                return;
            }

            isGerryDigUpCutsceneActive = true;
            gerryDigUpCutsceneStartedAt = Time.realtimeSinceStartup;
            StoreGerryDigUpPlayerSpeedIfNeeded();
            ClampGerryDigUpPlayerMovementSpeed(MainGame.me?.player_char, "cutscene start");
            CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry dig-up movement pacing active ({reason})");
        }

        private static void EndGerryDigUpCutsceneIfActive(string reason)
        {
            if (!isGerryDigUpCutsceneActive)
            {
                return;
            }

            isGerryDigUpCutsceneActive = false;
            gerryDigUpCutsceneStartedAt = 0f;
            RestoreGerryDigUpPlayerSpeedIfNeeded(reason);
            CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry dig-up movement pacing ended ({reason})");
        }

        private static void StoreGerryDigUpPlayerSpeedIfNeeded()
        {
            if (hasGerryDigUpPreCutscenePlayerSpeed)
            {
                return;
            }

            var player = MainGame.me?.player;
            gerryDigUpPreCutscenePlayerSpeed = player?.data?.GetParam("speed", LazyConsts.PLAYER_SPEED) ?? LazyConsts.PLAYER_SPEED;
            hasGerryDigUpPreCutscenePlayerSpeed = true;
        }

        private static void RestoreGerryDigUpPlayerSpeedIfNeeded(string reason)
        {
            if (!hasGerryDigUpPreCutscenePlayerSpeed)
            {
                return;
            }

            float speedToRestore = gerryDigUpPreCutscenePlayerSpeed > 0f ? gerryDigUpPreCutscenePlayerSpeed : LazyConsts.PLAYER_SPEED;
            hasGerryDigUpPreCutscenePlayerSpeed = false;
            gerryDigUpPreCutscenePlayerSpeed = LazyConsts.PLAYER_SPEED;

            try
            {
                var playerChar = MainGame.me?.player_char;
                if (playerChar != null)
                {
                    playerChar.SetSpeed(speedToRestore);
                    CoopMod.Logger.LogInfo($"[CutsceneSync] Restored player speed after Gerry cutscene ({reason}): {speedToRestore:F2}");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Failed to restore player speed after Gerry cutscene ({reason}): {ex.Message}");
            }
        }

        private static bool IsGerryDigUpCutsceneActive()
        {
            if (!isGerryDigUpCutsceneActive)
            {
                return false;
            }

            if (Time.realtimeSinceStartup - gerryDigUpCutsceneStartedAt > GERRY_DIG_UP_CUTSCENE_SPEED_TIMEOUT)
            {
                EndGerryDigUpCutsceneIfActive("timeout");
                return false;
            }

            return true;
        }

        private static bool IsGerryDigUpScript(string scriptName)
        {
            return string.Equals(scriptName, GERRY_DIG_UP_SCRIPT, System.StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryAuthorizeGerryCampaignSideEffects(
            CSteamID senderID,
            CharacterActorContext actor,
            out string rejectionCode)
        {
            rejectionCode = "invalid_sender";
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID || online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID) || lobby == null ||
                !lobby.IsInLobby)
            {
                return false;
            }

            if (online.IsHost)
            {
                return HostAuthorityInteractionSync
                    .TryConsumeCommittedGravedSkullSideEffectEvidence(
                        senderID,
                        actor,
                        out rejectionCode);
            }

            CSteamID currentHost = lobby.GetLobbyOwner();
            if (currentHost == CSteamID.Nil || currentHost != senderID)
            {
                rejectionCode = "sender_not_current_host";
                return false;
            }

            rejectionCode = null;
            return true;
        }

        private static void LogGerrySideEffectRejection(
            string rejectionCode)
        {
            if (gerrySideEffectDiagnosticCount >=
                MAX_GERRY_SIDE_EFFECT_DIAGNOSTICS)
            {
                return;
            }

            gerrySideEffectDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                "[CutsceneSync] Kept remote Gerry presentation but rejected " +
                "campaign/world side effects (" +
                (rejectionCode ?? "unauthorized") + ")" +
                (gerrySideEffectDiagnosticCount ==
                    MAX_GERRY_SIDE_EFFECT_DIAGNOSTICS
                    ? " (further Gerry authorization diagnostics suppressed)"
                    : string.Empty));
        }

        private static bool IsLocalPlayerMovement(MovementComponent movement)
        {
            var player = MainGame.me?.player;
            return movement?.wgo != null && player != null && movement.wgo == player;
        }

        /// <summary>
        /// The local player's personal parameters may be written only under its live
        /// personal authority in a co-op session. Offline and pre-spawn play has no
        /// co-op context, so that resolution is allowed as before.
        /// </summary>
        private static bool IsLocalPlayerPersonalWriteAllowed(WorldGameObject player) =>
            GraveyardKeeperCoop.Multiplayer.Characters.LivePersonalMutationAuthority.IsLocalPlayerPersonalWriteAllowed(player);

        private static void ClampGerryDigUpPlayerMovementSpeed(MovementComponent movement, string source, bool logWhenChanged = true)
        {
            if (!IsLocalPlayerMovement(movement))
            {
                return;
            }

            var data = movement.wgo.data;
            if (data == null)
            {
                return;
            }

            // Fail closed: movement speed is personal state, written only under the
            // local player's live personal authority in co-op.
            if (!IsLocalPlayerPersonalWriteAllowed(movement.wgo))
            {
                return;
            }

            float currentSpeed = data.GetParam("speed", LazyConsts.PLAYER_SPEED);
            if (currentSpeed <= 0f || Mathf.Abs(currentSpeed - GERRY_DIG_UP_PLAYER_WALK_SPEED) <= 0.01f)
            {
                return;
            }

            data.SetParam("speed", GERRY_DIG_UP_PLAYER_WALK_SPEED);
            if (logWhenChanged)
            {
                CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry scripted player {source} speed clamped: {currentSpeed:F2} -> {GERRY_DIG_UP_PLAYER_WALK_SPEED:F2}");
            }
        }

        private static void ApplyGerryDigUpProgression(PendingRemoteCutscene pending, string reason)
        {
            if (pending == null || !pending.CampaignSideEffectsAuthorized ||
                pending.ProgressionApplied)
            {
                return;
            }

            PendingRemoteCutscene previousWriteGuard = gerryWriteGuard;
            gerryWriteGuard = pending;
            try
            {
                // Each group below can run native callbacks (a spawn, a quest or
                // known-NPC write, a redraw). Authorization is final, so no evidence
                // is asked for again, but the authorizing actor and world generation
                // must still be current before every group. A refusal stops the chain
                // and leaves ProgressionApplied unset; a later call is rechecked the
                // same way, so a stale world never gets the writes.
                if (!IsGerryWriteCurrent(pending, "Gerry placement")) return;
                EnsureGerryVisible(pending.OriginWorldPos);
                if (!IsGerryWriteCurrent(pending, "quest and known-NPC writes")) return;
                MarkQuestSucceededWithoutScripts(GERRY_DIG_QUEST_ID);
                MainGame.me?.save?.known_npcs?.GetOrCreateNPC(GERRY_NPC_ID);
                // A player watching the scene live gets this task from the host's task event when the scene
                // completes it, with the game's "task complete" popup. Set here first, that event was a repeat
                // and showed nothing. The scene's end (ApplyGerryDigUpFinalWorldState) still sets it if missed.
                if (!pending.LeavesPlayerTaskToHostEvent)
                    MainGame.me?.save?.known_npcs?.GetOrCreateNPC("player")?.SetQuestState(GERRY_PLAYER_TASK_ID, KnownNPC.TaskState.State.Complete);
                GUIElements.me?.relation?.npc_tasks?.Redraw();
                GUIElements.me?.quest_list?.Redraw();
                pending.ProgressionApplied = true;
                CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry dig-up progression synced without cinematic ({reason})");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Failed to sync Gerry dig-up progression ({reason}): {ex.Message}");
            }
            finally
            {
                gerryWriteGuard = previousWriteGuard;
            }
        }

        private static void ApplyGerryDigUpFinalWorldState(PendingRemoteCutscene pending, string reason)
        {
            if (pending == null || !pending.CampaignSideEffectsAuthorized)
            {
                return;
            }

            ApplyGerryDigUpProgression(pending, reason);
            if (pending.FinalWorldStateApplied)
            {
                return;
            }

            // Set before the first write. It stops a second pass only for a caller
            // that keeps this state object; both live callers build a new state for
            // every call, so there the recheck before each group is what keeps an
            // aborted chain out of a successor world.
            pending.FinalWorldStateApplied = true;
            PendingRemoteCutscene previousWriteGuard = gerryWriteGuard;
            gerryWriteGuard = pending;
            try
            {
                if (!IsGerryWriteCurrent(pending, "Gerry final placement")) return;
                EnsureGerryVisible(ResolveGDPointPosition(GERRY_FINAL_POINT_TAG, GERRY_DIG_UP_FINAL_WORLD_POS), $"post-cutscene final state ({reason})");
                if (!IsGerryWriteCurrent(pending, "donkey placement")) return;
                EnsureDonkeyVisibleForGerryDigUp(reason);
                if (!IsGerryWriteCurrent(pending, "donkey quest")) return;
                ApplyGerryDigUpDonkeyProgression(reason);
                CoopMod.Logger.LogInfo($"[CutsceneSync] Gerry dig-up final world state synced without replay ({reason})");
            }
            finally
            {
                gerryWriteGuard = previousWriteGuard;
            }
        }

        // The authorizing actor admission and native world generation of a Gerry
        // chain are both still current. Stops the chain, with one line, when not.
        private static bool IsGerryWriteCurrent(PendingRemoteCutscene pending, string step)
        {
            if (pending != null &&
                IsGerryWriteCurrent(
                    pending.Actor,
                    pending.WorldNamespace,
                    pending.WorldGeneration))
            {
                return true;
            }

            CoopMod.Logger.LogWarning(
                $"[CutsceneSync] Stopped the Gerry dig-up chain before its {step}: the authorizing actor or world generation is no longer current");
            return false;
        }

        // Recheck for the write helpers, which run only inside a chain that set
        // gerryWriteGuard. Outside one there is nothing authorizing a write.
        private static bool IsGerryWriteGuardCurrent(string step) =>
            IsGerryWriteCurrent(gerryWriteGuard, step);

        private static Vector3 ResolveGDPointPosition(string gdPointTag, Vector3 fallback)
        {
            try
            {
                GDPoint gdPoint = WorldMap.GetGDPointByGDTag(gdPointTag, true, true);
                if (gdPoint != null)
                {
                    return gdPoint.transform.position;
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Failed to resolve GD point '{gdPointTag}': {ex.Message}");
            }

            return fallback;
        }

        private static void EnsureGerryVisible(Vector3 worldPos, string reason = "out-of-scope progression")
        {
            var save = MainGame.me?.save;
            if (save == null || MainGame.me.world_root == null)
            {
                return;
            }

            Vector3 spawnPos = worldPos != Vector3.zero
                ? worldPos
                : (MainGame.me.player != null ? MainGame.me.player.transform.position : Vector3.zero);
            WorldGameObject gerry = WorldMap.GetWorldGameObjectByObjId(GERRY_WGO_ID, true);
            if (gerry == null)
            {
                gerry = WorldMap.SpawnWGO(MainGame.me.world_root, GERRY_WGO_ID, new Vector3?(spawnPos));
                if (!IsGerryWriteGuardCurrent("Gerry registration")) return;
                RefreshScriptedWorldObject(gerry);
                CoopMod.Logger.LogInfo($"[CutsceneSync] Spawned Gerry for {reason} at {spawnPos}");
            }
            else
            {
                gerry.transform.position = spawnPos;
                gerry.gameObject.SetActive(true);
                // Activating the object can run native callbacks, like the spawn above.
                if (!IsGerryWriteGuardCurrent("repositioned Gerry registration")) return;
                RefreshScriptedWorldObject(gerry);
                CoopMod.Logger.LogInfo($"[CutsceneSync] Positioned Gerry for {reason} at {spawnPos}");
            }
        }

        private static void EnsureDonkeyVisibleForGerryDigUp(string reason)
        {
            if (MainGame.me?.save == null || MainGame.me.world_root == null)
            {
                return;
            }

            Vector3 spawnPos = ResolveGDPointPosition(DONKEY_CEMETERY_POINT_TAG, GERRY_DIG_UP_FINAL_WORLD_POS);
            GDPoint cemeteryPoint = null;
            try
            {
                cemeteryPoint = WorldMap.GetGDPointByGDTag(DONKEY_CEMETERY_POINT_TAG, true, true);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Failed to resolve donkey cemetery point: {ex.Message}");
            }

            WorldGameObject donkey = WorldMap.GetWorldGameObjectByCustomTag(DONKEY_CUSTOM_TAG, true);
            if (donkey == null)
            {
                donkey = WorldMap.GetWorldGameObjectByObjId(DONKEY_WGO_ID, true);
            }

            bool spawnedDonkey = donkey == null;
            if (spawnedDonkey)
            {
                donkey = WorldMap.SpawnWGO(MainGame.me.world_root, DONKEY_WGO_ID, new Vector3?(spawnPos));
                CoopMod.Logger.LogInfo($"[CutsceneSync] Spawned donkey for Gerry dig-up final state ({reason}) at {spawnPos}");
            }
            else
            {
                donkey.transform.position = spawnPos;
                donkey.gameObject.SetActive(true);
                CoopMod.Logger.LogInfo($"[CutsceneSync] Positioned donkey for Gerry dig-up final state ({reason}) at {spawnPos}");
            }

            // The spawn and the activation can run native callbacks; stop before
            // writing anything to the donkey they returned, its tag included.
            if (!IsGerryWriteGuardCurrent("donkey registration")) return;

            if (donkey == null)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Could not create/find donkey for Gerry dig-up final state ({reason})");
                return;
            }

            if (spawnedDonkey || string.IsNullOrEmpty(donkey.custom_tag))
            {
                NativeWgoIdResolver.AssignCustomTag(donkey, DONKEY_CUSTOM_TAG);
            }

            RefreshScriptedWorldObject(donkey);
            if (cemeteryPoint != null)
            {
                donkey.OnCameToGDPoint(cemeteryPoint);
            }

            // OnCameToGDPoint can run native callbacks as well; the cart load and
            // the arrival event follow only while the chain is current.
            if (!IsGerryWriteGuardCurrent("donkey cart load")) return;

            LoadDonkeyCartForGerryDigUp(donkey, reason);
            if (!IsGerryWriteGuardCurrent("donkey arrival event")) return;

            // Vanilla skull_spawn_after_dig sends this FlowCanvas event immediately after
            // spawning Donkey at the cemetery. OnCameToGDPoint only updates the GD-point
            // metadata; it does not send the event. The event queues Donkey's one-time
            // "intro" interaction, so omitting it made a remotely triggered Gerry cutscene
            // leave Donkey with only his ordinary post-intro interaction menu.
            FireDonkeyArrivalEvent(donkey, gerryArrivalBellAlreadyRang);
            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Fired Donkey cemetery arrival event for Gerry dig-up final state ({reason})" +
                (gerryArrivalBellAlreadyRang ? "; its bell already rang" : string.Empty));
        }

        // Vanilla skull_spawn_after_dig gives Donkey one item (Flow_CreateItem
        // "fruit:berry" x1, Flow_AddItemToWGO) right before the arrival event:
        // a loaded cart draws the corpse, and Donkey's drop_body clears the
        // inventory when the body is delivered. Without it the remote player's
        // cart arrived empty. Only before anyone met Donkey, and only into an
        // empty cart, so a repeat or a later state never adds a second item.
        private const string DonkeyFirstCartItemId = "fruit:berry";

        private static void LoadDonkeyCartForGerryDigUp(
            WorldGameObject donkey,
            string reason)
        {
            try
            {
                if (!IsGerryWriteGuardCurrent("donkey cart item") ||
                    donkey?.data == null ||
                    (MainGame.me?.player?.GetParam("met_donkey", 0f) ?? 1f) >= 1f ||
                    (donkey.data.inventory != null && donkey.data.inventory.Count > 0))
                {
                    return;
                }

                bool added = donkey.AddToInventory(new Item(DonkeyFirstCartItemId, 1));
                donkey.Redraw(false, false, false);
                CoopMod.Logger.LogInfo(
                    $"[CutsceneSync] Loaded Donkey's cart for Gerry dig-up final state ({reason}): added={added}");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneSync] Could not load Donkey's cart for Gerry dig-up final state ({reason}): {ex.Message}");
            }
        }

        private static void ApplyGerryDigUpDonkeyProgression(string reason)
        {
            SetPlayerParamIfLower(DONKEY_FIRST_QUEST_ID, 1f);
            // The parameter write can run native callbacks; the quest starts only while current.
            if (!IsGerryWriteGuardCurrent("donkey quest start")) return;
            StartQuestIfNeeded(DONKEY_FIRST_QUEST_ID, reason);
            GUIElements.me?.quest_list?.Redraw();
        }

        private static void RefreshScriptedWorldObject(WorldGameObject wgo)
        {
            if (wgo == null)
            {
                return;
            }

            wgo.RefreshPositionCache();
            wgo.round_and_sort?.MarkPositionDirty();
            wgo.round_and_sort?.DoUpdateStuff(true);
            wgo.RecalculateZoneBelonging();
            WGORegistry.Instance?.Register(wgo);
        }

        private static void SetPlayerParamIfLower(string paramName, float value)
        {
            var player = MainGame.me?.player;
            if (player == null || player.GetParam(paramName, 0f) >= value)
            {
                return;
            }

            // Fail closed: the local player's personal parameters need its live authority.
            if (!IsLocalPlayerPersonalWriteAllowed(player))
            {
                return;
            }

            player.SetParam(paramName, value);
        }

        private static void StartQuestIfNeeded(string questId, string reason)
        {
            var quests = MainGame.me?.save?.quests;
            if (quests == null || quests.IsQuestCurrent(questId) || quests.IsQuestSucced(questId))
            {
                return;
            }

            QuestDefinition quest = GameBalance.me?.GetData<QuestDefinition>(questId);
            if (quest == null)
            {
                CoopMod.Logger.LogWarning($"[CutsceneSync] Could not find quest '{questId}' for Gerry dig-up progression ({reason})");
                return;
            }

            // A member's start is requested on the host command route by the native start's prefix, and applied
            // when the host announces it; the host's own start runs here.
            quests.StartQuest(quest);
            CoopMod.Logger.LogInfo($"[CutsceneSync] Quest start for '{questId}' ran or was requested for Gerry dig-up progression ({reason})");
        }

        private static void MarkQuestSucceededWithoutScripts(string questId)
        {
            var quests = MainGame.me?.save?.quests;
            if (quests == null || quests.IsQuestSucced(questId))
            {
                return;
            }

            var currentField = AccessTools.Field(typeof(QuestSystem), "_currnet_quests");
            var succeededField = AccessTools.Field(typeof(QuestSystem), "_succed_quests");
            var currentQuests = currentField?.GetValue(quests) as List<QuestState>;
            var succeededQuests = succeededField?.GetValue(quests) as List<string>;

            if (currentQuests != null)
            {
                for (int i = currentQuests.Count - 1; i >= 0; i--)
                {
                    if (currentQuests[i]?.definition?.id == questId)
                    {
                        currentQuests.RemoveAt(i);
                    }
                }
            }

            if (succeededQuests != null && !succeededQuests.Contains(questId))
            {
                succeededQuests.Add(questId);
            }
        }

        private static string GetLocalPlayerZoneId()
        {
            try
            {
                return MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static float Distance2D(Vector3 a, Vector3 b)
        {
            return Vector2.Distance(new Vector2(a.x, a.y), new Vector2(b.x, b.y));
        }

        #endregion
    }
}
