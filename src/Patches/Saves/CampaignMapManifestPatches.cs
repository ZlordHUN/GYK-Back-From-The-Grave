using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The native map codec does not go through WGOStateSync. Admit its private
    /// lists before publication, and admit the whole install before scene clear.
    /// Native scene mutations are not transactional: a later callback failure
    /// stops continuation, but does not roll back objects already installed.
    /// </summary>
    [HarmonyPatch]
    public static class CampaignMapManifestPatches
    {
        [ThreadStatic] private static MapOperationScope restoring;
        [ThreadStatic] private static int restoreProgressTotal;
        [ThreadStatic] private static int restoreProgressDone;
        [ThreadStatic] private static MapOperationScope installingTechPoints;
        [ThreadStatic] private static MapOperationScope capturing;
        [ThreadStatic] private static MapOperationScope captureOwner;
        [ThreadStatic] private static MapOperationScope decoding;
        [ThreadStatic] private static InFlightWgoRegistration activeWgoRestore;
        [ThreadStatic] private static int nativeMapCaptureCurrentNesting;
        private static readonly FieldInfo SpawnerDelayedListField = typeof(MobSpawner).GetField(
            "_delayed_list", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SpawnerDelayedPendingField = typeof(MobSpawner).GetField(
            "_delayed_mobs_list_deserialize", BindingFlags.Instance | BindingFlags.NonPublic);
        internal static long NativeMapCaptureCurrentCompletedCalls;
        internal static long NativeMapCaptureCurrentElapsedStopwatchTicks;

        // Diagnostics only. The product wires these callbacks at startup; the
        // portable boundary suites leave them null and observe no logging or UI.
        internal static Func<bool> LoadProgressEnabled;
        internal static Action<string> LoadProgressLog;
        internal static Action<string> LoadProgressPhase;
        private static readonly long LoadProgressIntervalTicks = Stopwatch.Frequency * 2;
        private static int loadProgressActive;
        private static long loadProgressStarted;
        private static long loadProgressLastLog;
        private static int loadProgressWgos;
        private static int loadProgressWgoTotal;
        private static readonly long LoadProgressSlowWgoTicks = Stopwatch.Frequency / 10;
        private static WorldGameObject loadProgressPreviousWgo;
        private static long loadProgressPreviousWgoStarted;
        private static Timer loadProgressHeartbeat;

        // True while the online load is creating a new world, whose scene
        // restore is followed by the native initial save.
        internal static Func<bool> LoadPhaseNewWorldInProgress;

        // Named steps publish at once, so the message for a long step is
        // never dropped. Only the per-object counter is rate-limited: a
        // progress update reaches the status text and the lobby at most once
        // per second, so a fast loop cannot flood the Steam lobby. An
        // identical consecutive phase is never repeated.
        private static readonly long LoadProgressPhaseIntervalTicks = Stopwatch.Frequency;
        private static long lastLoadProgressPhasePublishedAt;
        private static string lastPublishedLoadPhase;
        private static string lastProgressAction;

        internal static void InitializeLoadProgress(Func<bool> enabled,
            Action<string> log, Action<string> phase, Func<bool> newWorldInProgress)
        {
            LoadProgressEnabled = enabled;
            LoadProgressLog = log;
            LoadProgressPhase = phase;
            LoadPhaseNewWorldInProgress = newWorldInProgress;
            lastPublishedLoadPhase = null;
            lastProgressAction = null;
            lastLoadProgressPhasePublishedAt = 0;
        }

        private static bool LoadProgressOn()
        {
            try { return LoadProgressEnabled?.Invoke() == true; }
            catch (Exception) { return false; }
        }

        private static void LoadProgress(string message)
        {
            if (!LoadProgressOn()) return;
            try { LoadProgressLog?.Invoke("[LoadProgress] " + message); }
            catch (Exception) { }
        }

        /// <summary>
        /// The same diagnostics sink for the rest of the synchronous
        /// native-save stack (step timers, publication stages, fence counters).
        /// </summary>
        internal static void LogLoadProgress(string message) => LoadProgress(message);

        /// <summary>
        /// Names the host's current loading phase: the host's status text and
        /// the lobby entry the clients poll. The wording must read naturally
        /// after "Host: " and after "&lt;host name&gt; Is ". This is a product
        /// feature and does not depend on diagnostics.
        /// </summary>
        internal static void ReportLoadPhase(string phase)
        {
            try
            {
                if (string.IsNullOrEmpty(phase) || LoadProgressPhase == null ||
                    string.Equals(phase, lastPublishedLoadPhase,
                        StringComparison.Ordinal)) return;
                lastPublishedLoadPhase = phase;
                lastLoadProgressPhasePublishedAt = Stopwatch.GetTimestamp();
                // The first counter update of the next action is published at
                // once, even if it arrives inside the rate-limit interval.
                lastProgressAction = null;
                LoadProgressPhase(phase);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// The progress of one per-object loop of the native map capture, for
        /// example "Checking World Objects (1,250 Of 3,595)". The first update
        /// of an action publishes at once; only further counter changes of the
        /// same action are rate-limited, so a new action is never dropped.
        /// </summary>
        internal static void ReportCaptureProgress(string action, int done, int total)
        {
            if (LoadProgressPhase == null) return;
            if (total < 0) total = 0;
            if (done < 0) done = 0;
            if (done > total) done = total;
            string phase = action + " (" +
                done.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
                " Of " + total.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + ")";
            if (string.Equals(phase, lastPublishedLoadPhase,
                    StringComparison.Ordinal))
            {
                lastProgressAction = action;
                return;
            }
            bool actionChanged = !string.Equals(action, lastProgressAction,
                StringComparison.Ordinal);
            long now = Stopwatch.GetTimestamp();
            if (!actionChanged && lastPublishedLoadPhase != null &&
                now - lastLoadProgressPhasePublishedAt < LoadProgressPhaseIntervalTicks)
                return;
            lastProgressAction = action;
            lastPublishedLoadPhase = phase;
            lastLoadProgressPhasePublishedAt = now;
            try { LoadProgressPhase(phase); }
            catch (Exception) { }
        }

        private static void BeginLoadProgress()
        {
            loadProgressStarted = Stopwatch.GetTimestamp();
            loadProgressLastLog = loadProgressStarted;
            loadProgressWgos = 0;
            loadProgressPreviousWgo = null;
            loadProgressPreviousWgoStarted = 0;
            Volatile.Write(ref loadProgressActive, 1);
            if (!LoadProgressOn()) return;
            LoadProgress("Native SaveSceneToMe started");
            Timer previous = Interlocked.Exchange(ref loadProgressHeartbeat, null);
            previous?.Dispose();
            loadProgressHeartbeat = new Timer(_ => LogLoadHeartbeat(), null, 2000, 2000);
        }

        private static void EndLoadProgress()
        {
            if (Volatile.Read(ref loadProgressActive) != 0 && LoadProgressOn())
                LoadProgress("Native SaveSceneToMe finished: " + loadProgressWgos +
                    " WGOs in " + LoadProgressElapsedMs(loadProgressStarted) + "ms");
            Volatile.Write(ref loadProgressActive, 0);
            loadProgressPreviousWgo = null;
            loadProgressPreviousWgoStarted = 0;
            Timer stopped = Interlocked.Exchange(ref loadProgressHeartbeat, null);
            stopped?.Dispose();
        }

        /// <summary>
        /// Starts the same per-object progress block when the native bootstrap
        /// capture owns the save stack and no outer SaveSceneToMe prefix did.
        /// Returns false when an outer block already owns it.
        /// </summary>
        private static bool BeginLoadProgressIfIdle()
        {
            if (Volatile.Read(ref loadProgressActive) != 0) return false;
            BeginLoadProgress();
            return true;
        }

        private static void LogLoadHeartbeat()
        {
            try
            {
                if (Volatile.Read(ref loadProgressActive) == 0 || !LoadProgressOn()) return;
                LoadProgress("Native SaveSceneToMe still active: serialized=" +
                    Volatile.Read(ref loadProgressWgos) + " elapsed=" +
                    LoadProgressElapsedMs(loadProgressStarted) + "ms");
            }
            catch (Exception) { }
        }

        private static void NoteWgo(WorldGameObject wgo)
        {
            if (Volatile.Read(ref loadProgressActive) == 0) return;
            int count = ++loadProgressWgos;
            long now = Stopwatch.GetTimestamp();
            // The time between two entries is the previous object's complete
            // capture cost, including its native FromWGO body. Name it when it
            // exceeds 100 ms, before the cadence return below.
            if (loadProgressPreviousWgo != null &&
                loadProgressPreviousWgoStarted != 0L &&
                now - loadProgressPreviousWgoStarted >= LoadProgressSlowWgoTicks &&
                LoadProgressOn())
                LoadProgress("Slow WGO " + SafeObjId(loadProgressPreviousWgo) + ": " +
                    (now - loadProgressPreviousWgoStarted) * 1000L /
                        Stopwatch.Frequency + "ms");
            loadProgressPreviousWgo = wgo;
            loadProgressPreviousWgoStarted = now;
            // Same cadence as the log: every 250 objects or every two seconds.
            // The phase is reported on that cadence with diagnostics off too.
            if (now - loadProgressLastLog < LoadProgressIntervalTicks && count % 250 != 0)
                return;
            if (LoadProgressOn())
            {
                loadProgressLastLog = now;
                LoadProgress("Serializing WGO " + count + " obj_id=" + SafeObjId(wgo) +
                    " elapsed=" + LoadProgressElapsedMs(loadProgressStarted) + "ms");
            }
            ReportCaptureProgress("Saving World Objects", count,
                Volatile.Read(ref loadProgressWgoTotal));
        }

        private static string SafeObjId(WorldGameObject wgo)
        {
            try { return wgo == null ? "<null>" : (wgo.obj_id ?? "<empty>"); }
            catch (Exception) { return "<unavailable>"; }
        }

        private static long LoadProgressElapsedMs(long started) =>
            (Stopwatch.GetTimestamp() - started) * 1000L / Stopwatch.Frequency;

        private sealed class ColdInitialTemplateCapture
        {
            internal object OriginScope;
            internal MapOperationScope MapScope;
            internal List<SerializableWGO> Wgos;
            internal List<MobSpawner.SerializableSpawner> Spawners;
            internal List<SerializedTechPointDrop> Drops;
            internal string PreflightError;
        }

        private sealed class InFlightWgoRegistration
        {
            internal MapOperationScope Scope;
            internal CampaignMapRestoreIdentityPlan Plan;
            internal WorldGameObject Target;
            internal InFlightWgoRegistration RestoreCall;
        }

        private sealed class InFlightSpawnerRestore
        {
            internal MapOperationScope Scope;
            internal CampaignMapRestoreIdentityPlan Plan;
            internal MobSpawner Target;
            internal int SourceIndex;
            internal int X;
            internal int Y;
            internal MobSpawner.SerializableSpawner Data;
        }

        public sealed class MapOperationScope
        {
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save = MainGame.me?.save;
            internal readonly UnityEngine.Transform WorldRoot = MainGame.me?.world_root;
            internal readonly World World = MainGame.me?.world;
            private readonly SerializableGameMap ambientSaveMap = MainGame.me?.save?.map;
            private readonly SteamLobbyManager lobby = SteamLobbyManager.Instance;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly ulong generation = SteamIdCharacterResolver.SessionGeneration;
            private readonly bool characterSessionActive = SteamIdCharacterResolver.IsSessionActive;
            private readonly ulong lobbyId;
            private readonly bool inLobby, enabled, requireCurrentMap, captureContinuation;
            private readonly int captureThreadId;
            private readonly NativeCampaignBootstrapCoordinator.NativePayloadOwner
                bootstrapOwner;
            private readonly NativeBootstrapInitialNativeInfoCapture bootstrapMetadata;
            private int captureRetired;
            internal readonly SerializableGameMap Map;
            internal GameSave Save => save;
            internal bool ReadyToRestore;
            internal CampaignMapRestoreIdentityPlan RestoreIdentityPlan;

            internal MapOperationScope(SerializableGameMap map, bool requireCurrentMap = false,
                bool captureContinuation = false,
                NativeCampaignBootstrapCoordinator.NativePayloadOwner ownedBootstrapOwner = null,
                NativeBootstrapInitialNativeInfoCapture ownedBootstrapMetadata = null)
            {
                Map = map;
                this.requireCurrentMap = requireCurrentMap;
                this.captureContinuation = captureContinuation;
                captureThreadId = captureContinuation ? Thread.CurrentThread.ManagedThreadId : 0;
                bootstrapOwner = ownedBootstrapOwner;
                bootstrapMetadata = ownedBootstrapMetadata;
                lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                inLobby = lobby?.IsInLobby == true;
                enabled = online?.IsOnlineCoopEnabled == true;
            }

            internal void SetNativeSaveDiagnosticPhase(int phase) =>
                bootstrapOwner?.SetNativeSaveDiagnosticPhase(phase);

            internal void BeginNativeSaveDiagnosticWork(int phase, int total) =>
                bootstrapOwner?.BeginNativeSaveDiagnosticWork(phase, total);

            internal void SetNativeSaveDiagnosticTotal(int total) =>
                bootstrapOwner?.SetNativeSaveDiagnosticTotal(total);

            internal void ResetNativeSaveDiagnosticCompleted() =>
                bootstrapOwner?.ResetNativeSaveDiagnosticCompleted();

            internal void CompleteNativeSaveDiagnosticWorkItem() =>
                bootstrapOwner?.CompleteNativeSaveDiagnosticWorkItem();

            internal bool IsCurrent()
            {
                return Map != null && generation == SteamIdCharacterResolver.SessionGeneration &&
                    characterSessionActive == SteamIdCharacterResolver.IsSessionActive &&
                    ReferenceEquals(MainGame.me, game) && ReferenceEquals(game?.save, save) &&
                    ReferenceEquals(game?.world_root, WorldRoot) && ReferenceEquals(game?.world, World) &&
                    (!requireCurrentMap || (save != null && ReferenceEquals(save.map, Map))) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    (lobby?.CurrentLobbyID.m_SteamID ?? 0) == lobbyId &&
                    (lobby?.IsInLobby == true) == inLobby &&
                    ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    (online?.IsOnlineCoopEnabled == true) == enabled;
            }

            internal bool IsCaptureCurrent() => IsCaptureCurrent(Map);

            internal bool IsCaptureEnvelopeCurrent(SerializableGameMap target)
            {
                return captureContinuation && Volatile.Read(ref captureRetired) == 0 &&
                    Thread.CurrentThread.ManagedThreadId == captureThreadId &&
                    ReferenceEquals(capturing, this) &&
                    ReferenceEquals(captureOwner, this) &&
                    ReferenceEquals(Map, target) &&
                    ReferenceEquals(save?.map, ambientSaveMap) &&
                    generation == SteamIdCharacterResolver.SessionGeneration &&
                    characterSessionActive == SteamIdCharacterResolver.IsSessionActive &&
                    ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game?.save, save) &&
                    ReferenceEquals(game?.world_root, WorldRoot) &&
                    ReferenceEquals(game?.world, World) &&
                    (bootstrapOwner == null ||
                        bootstrapOwner.IsNativeMapCaptureRuntimeIdentityScopeExactForEnvelope(
                            target, bootstrapMetadata));
            }

            internal bool IsCaptureCurrent(SerializableGameMap target)
            {
                int previousNesting =
                    CampaignMapManifestPatches.nativeMapCaptureCurrentNesting;
                bool countOutermost = previousNesting == 0;
                long started = countOutermost ? Stopwatch.GetTimestamp() : 0;
                CampaignMapManifestPatches.nativeMapCaptureCurrentNesting =
                    previousNesting + 1;
                try
                {
                    bool current = IsCaptureEnvelopeCurrent(target);
                    try
                    {
                        if (current)
                            current = IsCurrent() &&
                                (bootstrapOwner == null ||
                                    bootstrapOwner.IsCurrentForNativeBootstrapMapCapture(
                                        target, bootstrapMetadata));
                    }
                    catch (Exception) { current = false; }
                    current = current && IsCaptureEnvelopeCurrent(target);
                    if (!current) RetireCaptureContinuation();
                    return current;
                }
                finally
                {
                    CampaignMapManifestPatches.nativeMapCaptureCurrentNesting =
                        previousNesting;
                    if (countOutermost)
                    {
                        long elapsed = Stopwatch.GetTimestamp() - started;
                        Interlocked.Increment(ref
                            CampaignMapManifestPatches.NativeMapCaptureCurrentCompletedCalls);
                        Interlocked.Add(ref
                            CampaignMapManifestPatches.NativeMapCaptureCurrentElapsedStopwatchTicks,
                            elapsed);
                    }
                }
            }

            internal bool IsCaptureCurrentForPublication(
                SerializableGameMap target)
            {
                bool current = IsCaptureEnvelopeCurrent(target);
                try
                {
                    if (current)
                        current = IsCurrent() &&
                            (bootstrapOwner == null ||
                                bootstrapOwner.IsCurrentForNativeBootstrapMapCapturePublication(
                                    target, bootstrapMetadata));
                }
                catch (Exception) { current = false; }
                current = current && IsCaptureEnvelopeCurrent(target);
                if (!current) RetireCaptureContinuation();
                return current;
            }

            internal bool IsBootstrapOwnerActiveForNativeEffect(
                SerializableGameMap target) => bootstrapOwner == null ||
                    bootstrapOwner.IsActiveForNativeBootstrapMapCapture(target,
                        bootstrapMetadata);

            internal void RetireCaptureContinuation() => Interlocked.Exchange(ref captureRetired, 1);
        }

        private static InvalidDataException Refused(string operation, string error)
        {
            // Throw rather than return false: RestoreScene's caller must not
            // continue to announce that a refused/partially installed map loaded.
            return new InvalidDataException("Online campaign map refused " + operation + ": " + error);
        }

        private static void RequireShape(SerializableGameMap map)
        {
            if (!CampaignMapStateBoundary.EnsureCoverage(map, out string error))
                throw Refused("native map shape", error);
        }

        private static void RequireNoActiveOperation(string operation)
        {
            if (capturing != null || captureOwner != null || decoding != null || restoring != null || installingTechPoints != null)
            {
                RetireObservedCaptureLane();
                throw Refused(operation, "another native map operation is already active");
            }
        }

        private static void RetireObservedCaptureLane()
        {
            MapOperationScope owner = captureOwner;
            MapOperationScope selected = capturing;
            if (owner != null) owner.RetireCaptureContinuation();
            if (selected != null && !ReferenceEquals(selected, owner))
                selected.RetireCaptureContinuation();
        }

        private static void RetireRetainedCaptureScope(MapOperationScope scope)
        {
            if (scope == null) return;
            scope.RetireCaptureContinuation();
            if (ReferenceEquals(captureOwner, scope))
            {
                MapOperationScope selected = capturing;
                if (selected != null && !ReferenceEquals(selected, scope))
                    selected.RetireCaptureContinuation();
            }
        }

        private static MapOperationScope RequireCaptureLaneOwner(string operation)
        {
            MapOperationScope owner = captureOwner;
            MapOperationScope selected = capturing;
            if (owner == null && selected == null) return null;
            if (owner == null || !ReferenceEquals(selected, owner) || !owner.IsCaptureCurrent())
            {
                RetireObservedCaptureLane();
                throw Refused(operation, "capture admission is obsolete");
            }
            return owner;
        }

        [HarmonyPatch(typeof(SerializableGameMap), "ToBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void NativeEncode_Prefix(SerializableGameMap __instance)
        {
            if (CampaignSaveManifestPatches.IsOnlineBoundary()) RequireShape(__instance);
        }

        [HarmonyPatch(typeof(SerializableGameMap), "ToJSON")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void ToJSON_Prefix(SerializableGameMap __instance) => NativeEncode_Prefix(__instance);

        [HarmonyPatch(typeof(SerializableGameMap), "SaveSceneToMe")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool SaveSceneToMe_Prefix(SerializableGameMap __instance,
            bool at_game_start, out object __state)
        {
            __state = null;
            BeginLoadProgress();
            MapOperationScope activeCapture = capturing;
            activeCapture?.SetNativeSaveDiagnosticPhase(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseSaveSceneToMeGuard);
            activeCapture?.ResetNativeSaveDiagnosticCompleted();
            RequireNoActiveOperation("capture");
            bool coldOffline = at_game_start && !MainGame.game_started &&
                !CampaignSaveManifestPatches.IsOnlineBoundary() &&
                !SteamIdCharacterResolver.IsSessionActive;
            object originScope = NativeBootstrapOriginCustody.BeginInitialTemplateSaveScene(
                __instance, at_game_start, coldOffline);
            if (originScope != null)
            {
                var template = new ColdInitialTemplateCapture
                {
                    OriginScope = originScope,
                    MapScope = new MapOperationScope(__instance, requireCurrentMap: true)
                };
                if (!CampaignMapStateBoundary.TryCaptureInitialTemplateLists(__instance,
                        out template.Wgos, out template.Spawners, out template.Drops,
                        out template.PreflightError))
                    NativeBootstrapOriginCustody.RefuseInitialTemplateNormalization(
                        originScope, template.PreflightError);
                __state = template;
            }

            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            var scope = new MapOperationScope(__instance, captureContinuation: true);
            capturing = captureOwner = scope;
            try { return CaptureMap(__instance, at_game_start, scope); }
            catch
            {
                scope.RetireCaptureContinuation();
                throw;
            }
            finally
            {
                scope.RetireCaptureContinuation();
                if (ReferenceEquals(captureOwner, scope))
                {
                    MapOperationScope selected = capturing;
                    if (selected != null && !ReferenceEquals(selected, scope))
                        selected.RetireCaptureContinuation();
                    if (ReferenceEquals(capturing, selected)) capturing = null;
                    if (ReferenceEquals(captureOwner, scope)) captureOwner = null;
                }
                else if (ReferenceEquals(capturing, scope)) capturing = null;
            }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "SaveSceneToMe")]
        [HarmonyPostfix]
        public static void SaveSceneToMe_Postfix(SerializableGameMap __instance,
            bool at_game_start, object __state, bool __runOriginal)
        {
            EndLoadProgress();
            var template = __state as ColdInitialTemplateCapture;
            if (template == null) return;
            if (!NativeBootstrapOriginCustody.TryCompleteInitialTemplateSaveScene(
                    template.OriginScope, __instance, at_game_start, __runOriginal,
                    out string failure))
            {
                NativeBootstrapOriginCustody.RefuseInitialTemplateNormalization(
                    template.OriginScope, failure);
                return;
            }
            if (!string.IsNullOrEmpty(template.PreflightError) || template.MapScope == null)
            {
                NativeBootstrapOriginCustody.RefuseInitialTemplateNormalization(
                    template.OriginScope, string.IsNullOrEmpty(template.PreflightError)
                        ? "cold initial-template owner scope is unavailable"
                        : template.PreflightError);
                return;
            }

            bool CanPublish() => template.MapScope.IsCurrent() &&
                !MainGame.game_started && !CampaignSaveManifestPatches.IsOnlineBoundary() &&
                !SteamIdCharacterResolver.IsSessionActive &&
                NativeBootstrapOriginCustody.IsCurrentInitialTemplateSaveScene(
                    template.OriginScope, __instance, at_game_start);
            bool normalized = CampaignMapStateBoundary.TryNormalizeColdInitialTemplateWgos(
                __instance, template.Wgos, template.Spawners, template.Drops,
                CanPublish, out failure);
            NativeBootstrapOriginCustody.CompleteInitialTemplateNormalization(
                template.OriginScope, normalized, failure);
        }

        [HarmonyPatch(typeof(SerializableGameMap), "SaveSceneToMe")]
        [HarmonyFinalizer]
        public static Exception SaveSceneToMe_Finalizer(Exception __exception,
            object __state)
        {
            EndLoadProgress();
            if (__exception != null && __state is ColdInitialTemplateCapture template)
                NativeBootstrapOriginCustody.FailInitialTemplateSaveScene(
                    template.OriginScope, __exception);
            return __exception;
        }

        /// <summary>
        /// Runs the ordinary guarded map-capture pipeline against a detached
        /// candidate while the exact native new-game allocator still owns the
        /// authenticated host session and native-save exclusion lease.
        /// </summary>
        internal static void CaptureOwnedNativeBootstrapMap(
            SerializableGameMap candidate,
            NativeCampaignBootstrapCoordinator.NativePayloadOwner owner,
            NativeBootstrapInitialNativeInfoCapture metadata)
        {
            if (candidate == null || owner == null || metadata == null ||
                !owner.IsCurrentForNativeBootstrapMapCapture(candidate, metadata))
            {
                owner?.Refuse("the detached native map candidate was not admitted by the exact payload owner");
                throw Refused("bootstrap map capture", "the exact owner or candidate was unavailable");
            }

            RequireNoActiveOperation("bootstrap map capture");
            if (ReferenceEquals(candidate, metadata.Save?.map))
            {
                owner.Refuse("the bootstrap map candidate aliases the active GameSave.map");
                throw Refused("bootstrap map capture", "the candidate aliases the active campaign map");
            }

            IDisposable runtimeIdentityScope = null;
            owner.SetNativeSaveDiagnosticPhase(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseMapScopeAdmission);
            if (!owner.TryBeginNativeMapCaptureRuntimeIdentityScope(candidate,
                    metadata, out runtimeIdentityScope))
                throw Refused("bootstrap map capture",
                    "the exact H1 runtime identity scope could not be admitted");

            bool beganLoadProgress = BeginLoadProgressIfIdle();
            MapOperationScope scope = null;
            try
            {
                scope = new MapOperationScope(candidate,
                    captureContinuation: true,
                    ownedBootstrapOwner: owner,
                    ownedBootstrapMetadata: metadata);
                capturing = captureOwner = scope;
                RequireCaptureContinuation(scope, candidate,
                    "bootstrap capture admission");
                RequireCaptureEffect(scope, candidate,
                    "bootstrap capture admission");
                // This explicit route deliberately runs the online guarded
                // branch even if an online flag changes during the callback.
                CaptureMap(candidate, false, scope);
                RequireCaptureEffect(scope, candidate,
                    "bootstrap capture return");
                if (!owner.IsActiveForNativeBootstrapMapCapture(candidate,
                        metadata))
                    throw Refused("bootstrap map capture", "the exact owner changed before return");
            }
            catch (Exception exception)
            {
                scope?.RetireCaptureContinuation();
                owner.Refuse("the exact native bootstrap map capture was refused: " +
                    exception.GetType().FullName + ": " + exception.Message);
                throw;
            }
            finally
            {
                if (beganLoadProgress) EndLoadProgress();
                runtimeIdentityScope?.Dispose();
                scope?.RetireCaptureContinuation();
                if (scope != null && ReferenceEquals(captureOwner, scope))
                {
                    MapOperationScope selected = capturing;
                    if (selected != null && !ReferenceEquals(selected, scope))
                        selected.RetireCaptureContinuation();
                    if (ReferenceEquals(capturing, selected)) capturing = null;
                    if (ReferenceEquals(captureOwner, scope)) captureOwner = null;
                }
                else if (scope != null && ReferenceEquals(capturing, scope)) capturing = null;
            }
        }

        private static bool CaptureMap(SerializableGameMap target, bool atGameStart, MapOperationScope scope)
        {
            long preflightStarted = Stopwatch.GetTimestamp();
            LoadProgress("capture preflight started");
            RequireCaptureContinuation(scope, target, "capture");
            RequireShape(target);
            RequireCaptureContinuation(scope, target, "capture");
            if (scope.WorldRoot == null || scope.World == null)
                throw Refused("capture", "native world is unavailable");
            // Inspect every source before native capture can clear a list or
            // enter FromWGO callbacks. The target is never the capture scratch.
            RequireCaptureContinuation(scope, target, "capture preflight");
            scope.BeginNativeSaveDiagnosticWork(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseWgoPreflight, 0);
            WorldGameObject[] wgos = scope.WorldRoot.GetComponentsInChildren<WorldGameObject>(true);
            RequireCaptureContinuation(scope, target, "capture preflight");
            scope.SetNativeSaveDiagnosticTotal(wgos.Length);
            Volatile.Write(ref loadProgressWgoTotal, wgos.Length);
            int preflightIndex = 0;
            ReportCaptureProgress("Checking World Objects", 0, wgos.Length);
            foreach (WorldGameObject wgo in wgos)
            {
                preflightIndex++;
                if (preflightIndex % 250 == 0)
                {
                    if (LoadProgressOn())
                        LoadProgress("capture preflight " + preflightIndex + "/" +
                            wgos.Length + " obj_id=" + SafeObjId(wgo) + " elapsed=" +
                            LoadProgressElapsedMs(preflightStarted) + "ms");
                    ReportCaptureProgress("Checking World Objects", preflightIndex,
                        wgos.Length);
                }
                // Both fences of this object are the full one: it follows the
                // native player/name reads and the object's game-code stages.
                // Inside the source only the checks that follow managed
                // validation of data already read use the capture envelope.
                RequireCaptureContinuation(scope, target, "WGO capture preflight");
                if (wgo.is_player || wgo.name == "Player" || wgo.obj_id == "0")
                {
                    scope.CompleteNativeSaveDiagnosticWorkItem();
                    continue;
                }
                if (!NativeSerializableWgoBoundary.TryValidateCaptureSource(wgo,
                        () => scope.IsCaptureCurrent(target),
                        () => scope.IsCaptureEnvelopeCurrent(target), out string error))
                {
                    scope.RetireCaptureContinuation();
                    throw Refused("WGO capture", error);
                }
                RequireCaptureContinuation(scope, target, "WGO capture preflight");
                scope.CompleteNativeSaveDiagnosticWorkItem();
            }
            RequireCaptureContinuation(scope, target, "simplified WGO capture preflight");
            SimplifiedWGO[] simplifiedWgos = scope.WorldRoot.GetComponentsInChildren<SimplifiedWGO>(true);
            RequireCaptureContinuation(scope, target, "simplified WGO capture preflight");
            foreach (SimplifiedWGO wgo in simplifiedWgos)
            {
                RequireCaptureContinuation(scope, target, "simplified WGO capture preflight");
                if (!CampaignMapStateBoundary.TryValidateWgo(wgo.swgo, out string error))
                {
                    scope.RetireCaptureContinuation();
                    throw Refused("simplified WGO capture", error);
                }
                RequireCaptureContinuation(scope, target, "simplified WGO capture preflight");
            }
            LoadProgress("capture preflight finished: " + wgos.Length +
                " WGOs in " + LoadProgressElapsedMs(preflightStarted) + "ms");
            RequireCaptureEffect(scope, target, "capture candidate allocation");
            var candidate = new SerializableGameMap();
            RequireCaptureContinuation(scope, target, "capture");
            RequireCaptureEffect(scope, target, "native map capture");
            scope.SetNativeSaveDiagnosticPhase(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseSaveSceneToMeGuard);
            scope.ResetNativeSaveDiagnosticCompleted();
            long nativeCaptureStarted = Stopwatch.GetTimestamp();
            LoadProgress("native WGO capture started");
            NativeSaveSceneToMe(candidate, atGameStart);
            LoadProgress("native WGO capture finished in " +
                LoadProgressElapsedMs(nativeCaptureStarted) + "ms");
            RequireCaptureContinuation(scope, target, "capture");
            RequireCaptureEffect(scope, target, "captured map publication");
            scope.SetNativeSaveDiagnosticPhase(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseCandidatePublication);
            long publicationStarted = Stopwatch.GetTimestamp();
            LoadProgress("capture publication started");
            ReportLoadPhase("Publishing The World Checkpoint");
            if (!CampaignMapStateBoundary.TryPublishCandidate(target, candidate,
                    () => scope.IsCaptureCurrent(target),
                    () => scope.IsCaptureCurrentForPublication(target),
                    () => scope.IsCaptureEnvelopeCurrent(target),
                    out string failure))
            {
                scope.RetireCaptureContinuation();
                throw Refused("captured map publication", failure);
            }
            LoadProgress("capture publication finished in " +
                LoadProgressElapsedMs(publicationStarted) + "ms");
            RequireCaptureEffect(scope, target, "captured map publication");
            return false;
        }

        private static bool IsNewWorldInProgress()
        {
            try { return LoadPhaseNewWorldInProgress?.Invoke() == true; }
            catch (Exception) { return false; }
        }

        private static void RequireCaptureContinuation(MapOperationScope scope,
            SerializableGameMap target, string operation)
        {
            if (scope == null || !scope.IsCaptureCurrent(target))
                throw Refused(operation, "capture admission is obsolete");
        }

        private static void RequireCaptureEffect(MapOperationScope scope,
            SerializableGameMap target, string operation)
        {
            RequireCaptureContinuation(scope, target, operation);
            if (!scope.IsBootstrapOwnerActiveForNativeEffect(target))
            {
                scope.RetireCaptureContinuation();
                throw Refused(operation, "the authenticated bootstrap owner changed before a native effect");
            }
            RequireCaptureContinuation(scope, target, operation);
        }

        [HarmonyPatch(typeof(SerializableWGO), "FromWGO")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void FromWGO_Prefix(WorldGameObject wgo)
        {
            NoteWgo(wgo);
            MapOperationScope observedCapture = capturing;
            observedCapture?.SetNativeSaveDiagnosticPhase(
                NativeCampaignBootstrapCoordinator.NativePayloadOwner
                    .NativeSaveDiagnosticPhaseFromWgoGuard);
            MapOperationScope scope = RequireCaptureLaneOwner("native WGO capture");
            if (scope == null) return;
            try
            {
                RequireCaptureContinuation(scope, scope.Map,
                    "native WGO capture");
                // The entry fences above, and the effect fence below, are the
                // full ones. Inside the source only the checks that follow
                // managed validation of data already read use the envelope.
                if (!NativeSerializableWgoBoundary.TryValidateCaptureSource(wgo,
                        scope.IsCaptureCurrent,
                        () => scope.IsCaptureEnvelopeCurrent(scope.Map), out string error))
                {
                    throw Refused("native WGO capture", error);
                }
                RequireCaptureEffect(scope, scope.Map,
                    "native WGO capture");
                scope.CompleteNativeSaveDiagnosticWorkItem();
            }
            catch
            {
                RetireRetainedCaptureScope(scope);
                throw;
            }
        }

        [HarmonyPatch(typeof(MobSpawner), "ToSerializable")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void CaptureSpawner_Prefix()
        {
            MapOperationScope scope = RequireCaptureLaneOwner("native spawner capture");
            if (scope != null)
            {
                try { RequireCaptureEffect(scope, scope.Map,
                    "native spawner capture"); }
                catch
                {
                    RetireRetainedCaptureScope(scope);
                    throw;
                }
            }
        }

        [HarmonyPatch(typeof(SerializedTechPointDrop), "FromTechPointDrop")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void CaptureTechPoint_Prefix() => CaptureSpawner_Prefix();

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", new[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void CaptureInitialHp_Prefix(WorldGameObject __instance, string param_name)
        {
            MapOperationScope scope = RequireCaptureLaneOwner("initial map HP capture");
            if (capturing == null || param_name != "hp_inited") return;
            try
            {
                RequireCaptureContinuation(scope, scope.Map,
                    "initial map HP capture");
                if (!NativeItemStateBoundary.TryValidateForInstall(
                        __instance.data, ItemOwnershipContext.CampaignWorldState, out _))
                {
                    throw Refused("initial map HP capture", "capture admission is obsolete or item is unclassified");
                }
                RequireCaptureEffect(scope, scope.Map,
                    "initial map HP capture");
            }
            catch
            {
                RetireRetainedCaptureScope(scope);
                throw;
            }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "FromBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool FromBinary_Prefix(SerializableGameMap __instance, byte[] data)
        {
            RequireNoActiveOperation("binary decode");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            var scope = new MapOperationScope(__instance);
            decoding = scope;
            try
            {
                RequireShape(__instance);
                var candidate = new SerializableGameMap();
                NativeFromBinary(candidate, data);
                if (!CampaignMapStateBoundary.TryPublishCandidate(__instance, candidate, scope.IsCurrent, out string error))
                    throw Refused("binary decode publication", error);
                return false;
            }
            finally { if (ReferenceEquals(decoding, scope)) decoding = null; }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "FromJSON")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool FromJSON_Prefix(SerializableGameMap __instance, string json)
        {
            RequireNoActiveOperation("JSON decode");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            var scope = new MapOperationScope(__instance);
            decoding = scope;
            try
            {
                RequireShape(__instance);
                var candidate = new SerializableGameMap();
                NativeFromJSON(candidate, json);
                if (!CampaignMapStateBoundary.TryPublishCandidate(__instance, candidate, scope.IsCurrent, out string error))
                    throw Refused("JSON decode publication", error);
                return false;
            }
            finally { if (ReferenceEquals(decoding, scope)) decoding = null; }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "RestoreScene")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void RestoreScene_Prefix(SerializableGameMap __instance, out MapOperationScope __state)
        {
            __state = null;
            ReportLoadPhase("Building The World");
            LoadProgress("scene restore started");
            RequireNoActiveOperation("scene restore");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            var scope = new MapOperationScope(__instance, requireCurrentMap: true);
            if (!scope.IsCurrent()) throw Refused("scene restore", "map is not the current campaign map");
            restoring = __state = scope;
            bool armedImmediateClear = false;
            try
            {
                if (!CampaignMapStateBoundary.TryPrepareForRestore(__instance, out string error, scope.IsCurrent))
                    throw Refused("scene restore before clear", error);
                if (!scope.IsCurrent()) throw Refused("scene restore", "session or save changed during preflight");
                // A lobby/main-menu load can still hold the previous session's
                // registered map. The native clear would destroy those objects
                // at end of frame, so saved IDs could overlap live rows. Use the
                // synchronous clear that already serves in-game loads.
                bool immediateClear = SaveLoadPatches.IsImmediateSceneClearPending;
                if (!immediateClear && HasLiveSceneObjectsForReplacement())
                {
                    SaveLoadPatches.MarkCurrentRestoreNeedsImmediateSceneClear();
                    immediateClear = true;
                    armedImmediateClear = true;
                }
                if (!CampaignMapRestoreIdentityPlan.TryReadNativeIterator(out long nativeIterator) ||
                    !CampaignMapRestoreIdentityPlan.TryCreate(__instance, scope.Save,
                        scope.WorldRoot, WorldMap.objs, nativeIterator,
                        immediateClear, scope.IsCurrent,
                        out CampaignMapRestoreIdentityPlan identityPlan, out error))
                    throw Refused("scene restore identity preflight", error);
                if (!identityPlan.IsPreClearCurrent(out error) || !scope.IsCurrent())
                    throw Refused("scene restore identity preflight", error);
                scope.RestoreIdentityPlan = identityPlan;
                scope.ReadyToRestore = true;
                restoreProgressTotal = identityPlan.SourceRowCount;
                restoreProgressDone = 0;
                if (restoreProgressTotal > 0)
                    ReportCaptureProgress("Restoring World Objects", 0,
                        restoreProgressTotal);
            }
            catch
            {
                if (armedImmediateClear)
                    SaveLoadPatches.CancelPendingImmediateSceneClear();
                // A prefix can fail before Harmony establishes a finalizer
                // state; do not leave a stale install admission behind.
                if (ReferenceEquals(restoring, scope)) restoring = null;
                throw;
            }
        }

        private static bool HasLiveSceneObjectsForReplacement()
        {
            List<WorldGameObject> live = WorldMap.objs;
            if (live == null) return false;
            for (int i = 0; i < live.Count; i++)
            {
                WorldGameObject row = live[i];
                if (row != null && row.GetComponent<PlayerComponent>() == null)
                    return true;
            }
            return false;
        }

        [HarmonyPatch(typeof(SerializableGameMap), "RestoreScene")]
        [HarmonyFinalizer]
        public static Exception RestoreScene_Finalizer(Exception __exception, MapOperationScope __state)
        {
            // The native initial save that follows a new world's scene restore
            // runs inside one blocked frame, so its phase has to be on screen
            // before that frame starts.
            if (__exception == null && IsNewWorldInProgress())
                ReportLoadPhase("Saving The World");
            if (__exception == null && __state?.RestoreIdentityPlan != null &&
                (!__state.RestoreIdentityPlan.IsRestoreCompleteCurrent(out string error) ||
                    !__state.IsCurrent()))
                __exception = Refused("scene restore", string.IsNullOrEmpty(error)
                    ? "native WGO identity rows were incomplete or superseded" : error);
            if (__state != null && ReferenceEquals(restoring, __state)) restoring = null;
            return __exception;
        }

        [HarmonyPatch(typeof(SerializableGameMap), "ClearSceneMap")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void ClearSceneMap_Prefix(SerializableGameMap __instance) => RequireAdmittedRestore(__instance);

        internal static void RequireAdmittedRestore(SerializableGameMap map)
        {
            // An admitted continuation remains guarded even if a callback left
            // the lobby; losing online scope is not permission to resume solo.
            if (restoring == null && !CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            RequireCurrentRestore(map);
            if (!CampaignMapStateBoundary.TryValidate(map, out string error))
                throw Refused("scene mutation", error);
            if (!restoring.RestoreIdentityPlan.IsPreClearCurrent(out error))
                throw Refused("scene identity mutation", error);
        }

        internal static void RequireCurrentRestore(SerializableGameMap map)
        {
            if (restoring == null && !CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (restoring == null || !restoring.ReadyToRestore ||
                !ReferenceEquals(restoring.Map, map) || !restoring.IsCurrent())
                throw Refused("scene mutation", "restore admission is missing or obsolete");
        }

        internal static void RequireFirstClearMutation(SerializableGameMap map)
        {
            if (restoring == null && !CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            RequireCurrentRestore(map);
            if (restoring.RestoreIdentityPlan == null)
                throw Refused("scene clear boundary", "native reservation witness is missing");
            if (!restoring.RestoreIdentityPlan.ValidateBeforeFirstClearMutation(out string error))
                throw Refused("scene clear boundary", error);
        }

        internal static void MarkFirstClearMutationStarted(SerializableGameMap map)
        {
            if (restoring == null || !ReferenceEquals(restoring.Map, map) ||
                restoring.RestoreIdentityPlan == null) return;
            restoring.RestoreIdentityPlan.MarkFirstClearMutationStarted();
        }

        [HarmonyPatch(typeof(WorldGameObject), "RestoreFromSerializedObject")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void RestoreWGO_Prefix(WorldGameObject __instance, ref SerializableWGO o,
            out object __state)
        {
            __state = null;
            MapOperationScope scope = restoring;
            if (scope == null) return;
            RequireCurrentRestore(scope.Map);
            if (!string.IsNullOrEmpty(o.item_data))
                throw Refused("WGO installation", "legacy item data changed after map preparation");
            CampaignMapRestoreIdentityPlan plan = scope.RestoreIdentityPlan;
            if (plan == null)
                throw Refused("WGO installation", "native restore identity association is missing");
            if (!plan.TryRewriteNext(ref o, __instance,
                    out string restoreError))
                throw Refused("WGO installation", string.IsNullOrEmpty(restoreError)
                    ? "native restore identity association is missing" : restoreError);
            if (!CampaignMapStateBoundary.TryValidateWgo(o, out string error))
            {
                plan.EndRestoreCall();
                throw Refused("WGO installation", error);
            }
            if (!ReferenceEquals(restoring, scope) || !scope.IsCurrent() ||
                !ReferenceEquals(scope.RestoreIdentityPlan, plan))
            {
                plan.EndRestoreCall();
                throw Refused("WGO installation", "native restore scope changed during WGO validation");
            }
            var restoreCall = new InFlightWgoRegistration
            { Scope = scope, Plan = plan, Target = __instance };
            activeWgoRestore = restoreCall;
            __state = restoreCall;
            if (restoreProgressTotal > 0)
            {
                restoreProgressDone++;
                if (restoreProgressDone == restoreProgressTotal)
                {
                    ReportLoadPhase("World Objects Restored (" +
                        restoreProgressDone + " Of " + restoreProgressTotal + ")");
                }
                else if ((restoreProgressDone & 31) == 0)
                {
                    ReportCaptureProgress("Restoring World Objects",
                        restoreProgressDone, restoreProgressTotal);
                }
            }
        }

        [HarmonyPatch(typeof(WorldGameObject), "RestoreFromSerializedObject")]
        [HarmonyFinalizer]
        [HarmonyPriority(Priority.Last)]
        public static Exception RestoreWGO_Finalizer(Exception __exception,
            object __state)
        {
            var restoreCall = __state as InFlightWgoRegistration;
            if (restoreCall == null || !ReferenceEquals(activeWgoRestore, restoreCall))
                return __exception;
            restoreProgressTotal = 0;
            restoreProgressDone = 0;
            bool incompleteRegistration =
                restoreCall.Plan?.HasIncompleteRegistration == true;
            bool reservationsCurrent = true;
            string reservationError = string.Empty;
            if (restoreCall.Plan != null)
                reservationsCurrent = restoreCall.Plan.EndRestoreCall(out reservationError);
            bool ownerCurrent = ReferenceEquals(restoring, restoreCall.Scope) &&
                restoreCall.Scope.IsCurrent() &&
                ReferenceEquals(restoreCall.Scope.RestoreIdentityPlan, restoreCall.Plan);
            activeWgoRestore = null;
            if (__exception == null && (incompleteRegistration || !reservationsCurrent || !ownerCurrent))
                __exception = Refused("WGO installation", incompleteRegistration
                    ? "native in-flight registration did not complete"
                    : !reservationsCurrent ? reservationError
                    : "native restore scope changed during WGO installation");
            return __exception;
        }

        [HarmonyPatch(typeof(UniqueID), "GetUniqueID")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool UniqueID_GetUniqueID_Prefix(ref long __result)
        {
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            if (!CampaignMapRestoreIdentityPlan.TryReadNativeIterator(out long current) ||
                !CampaignMapRestoreIdentityPlan.TryPlanNativeIdAllocation(current,
                    out bool useNativeAllocator, out long next))
                throw Refused("native ID allocation", "the positive campaign WGO ID domain is exhausted");
            if (useNativeAllocator) return true;
            // Native SetIterator is an exact assignment. The helper has already
            // moved past the reserved band. Ordinary allocation and native
            // -1/0 recursion remain untouched.
            UniqueID.SetIterator(next);
            __result = next;
            return false;
        }

        internal static void MarkSynchronousSceneClearComplete(SerializableGameMap map)
        {
            if (restoring == null || !ReferenceEquals(restoring.Map, map) ||
                restoring.RestoreIdentityPlan == null) return;
            restoring.RestoreIdentityPlan.MarkSynchronousClearComplete();
        }

        [HarmonyPatch(typeof(MobSpawner), "FromSerializable")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void RestoreSpawner_Prefix(MobSpawner __instance,
            ref MobSpawner.SerializableSpawner data,
            out object __state)
        {
            __state = null;
            if (restoring == null)
            {
                if (CampaignSaveManifestPatches.IsOnlineBoundary())
                    throw Refused("spawner installation", "active native restore scope is missing");
                return;
            }
            MapOperationScope scope = restoring;
            RequireCurrentRestore(scope.Map);
            if (scope.RestoreIdentityPlan == null)
                throw Refused("spawner installation", "native spawner reservation association is missing");
            if (!CampaignMapStateBoundary.TryValidateSpawner(data, out string error))
                throw Refused("spawner installation", error);
            if (!TryGetSpawnerPosition(__instance, out int x, out int y))
                throw Refused("spawner installation", "native spawner receiver position could not be read");
            if (!scope.RestoreIdentityPlan.TryBeginSpawnerInstall(__instance, x, y,
                    ref data, out int sourceIndex, out string identityError))
                throw Refused("spawner installation", identityError);
            __state = new InFlightSpawnerRestore
            { Scope = scope, Plan = scope.RestoreIdentityPlan, Target = __instance,
                SourceIndex = sourceIndex, X = x, Y = y, Data = data };
        }

        [HarmonyPatch(typeof(MobSpawner), "FromSerializable")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        public static void RestoreSpawner_Postfix(MobSpawner __instance,
            MobSpawner.SerializableSpawner data,
            object __state)
        {
            if (__state == null) return;
            var admitted = __state as InFlightSpawnerRestore;
            string error = string.Empty;
            if (admitted == null || !ReferenceEquals(restoring, admitted.Scope) ||
                !admitted.Scope.IsCurrent() || !ReferenceEquals(__instance, admitted.Target) ||
                !admitted.Data.Equals(data) ||
                !TryGetSpawnerPosition(__instance, out int x, out int y) ||
                !admitted.Plan.CompleteSpawnerInstall(__instance, x, y, data,
                    expectedMobs => IsSpawnerTargetCurrent(admitted.Target, admitted.X, admitted.Y,
                            admitted.Data, expectedMobs) && ReferenceEquals(restoring, admitted.Scope) &&
                        ReferenceEquals(admitted.Scope.RestoreIdentityPlan, admitted.Plan) &&
                        admitted.Scope.IsCurrent(), out error))
                throw Refused("spawner installation", string.IsNullOrEmpty(error)
                    ? "native spawner install lost its admitted scope" : error);
        }

        private static bool TryGetSpawnerPosition(MobSpawner target, out int x, out int y)
        {
            x = 0;
            y = 0;
            try
            {
                if (target == null) return false;
                var position = new DungeonGenerator.IntVector2(target.transform.position);
                if (position == null) return false;
                x = position.x;
                y = position.y;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsSpawnerTargetCurrent(MobSpawner target, int x, int y,
            MobSpawner.SerializableSpawner row, long[] expectedMobs)
        {
            try
            {
                List<long> delayedMobs = SpawnerDelayedListField == null
                    ? null : SpawnerDelayedListField.GetValue(target) as List<long>;
                if (!TryGetSpawnerPosition(target, out int currentX, out int currentY) ||
                    currentX != x || currentY != y || SpawnerDelayedListField == null ||
                    SpawnerDelayedListField.FieldType != typeof(List<long>) ||
                    SpawnerDelayedPendingField == null ||
                    SpawnerDelayedPendingField.FieldType != typeof(bool) ||
                    !ReferenceEquals(delayedMobs, row.mobs) ||
                    !SameSpawnerMobs(delayedMobs, expectedMobs) ||
                    !(bool)SpawnerDelayedPendingField.GetValue(target)) return false;
                return target.unique_id == row.unique_id &&
                    string.Equals(target.custom_tag, row.custom_tag, StringComparison.Ordinal) &&
                    string.Equals(target.spawner_id, row.spawner_id, StringComparison.Ordinal) &&
                    BitConverter.ToInt32(BitConverter.GetBytes(target.chance_to_spawn), 0) ==
                        BitConverter.ToInt32(BitConverter.GetBytes(row.chance_to_spawn), 0);
            }
            catch (Exception) { return false; }
        }

        private static bool SameSpawnerMobs(List<long> current, long[] expected)
        {
            if (current == null || expected == null) return current == null && expected == null;
            if (current.Count != expected.Length) return false;
            for (int i = 0; i < current.Count; i++)
                if (current[i] != expected[i]) return false;
            return true;
        }

        [HarmonyPatch(typeof(WorldMap), "OnAddNewWGO")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void OnAddNewWGO_Prefix(WorldGameObject wgo, out object __state)
        {
            __state = null;
            InFlightWgoRegistration restoreCall = activeWgoRestore;
            if (restoreCall == null)
            {
                if (restoring == null) return;
                throw Refused("WGO registration", "registration is not inside an exact WGO restore call");
            }
            if (!ReferenceEquals(restoring, restoreCall.Scope) || !restoreCall.Scope.IsCurrent() ||
                !ReferenceEquals(restoreCall.Scope.RestoreIdentityPlan, restoreCall.Plan))
                throw Refused("WGO registration", "native restore scope changed before registration");
            if (restoreCall.Plan == null)
                throw Refused("WGO registration", "native registration plan is missing");
            if (!restoreCall.Plan.TryBeginInFlightRegistration(wgo, out string error))
                throw Refused("WGO registration", string.IsNullOrEmpty(error)
                    ? "native registration is not the exact in-flight restore target" : error);
            __state = new InFlightWgoRegistration
            { Scope = restoring, Plan = restoreCall.Plan, Target = wgo, RestoreCall = restoreCall };
        }

        [HarmonyPatch(typeof(WorldMap), "OnAddNewWGO")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        public static void OnAddNewWGO_Postfix(WorldGameObject wgo, object __state)
        {
            if (__state == null) return;
            var admitted = __state as InFlightWgoRegistration;
            if (admitted == null)
                throw Refused("WGO registration", "native registration state is invalid");
            if (!ReferenceEquals(restoring, admitted.Scope) ||
                !ReferenceEquals(activeWgoRestore, admitted.RestoreCall) ||
                !ReferenceEquals(wgo, admitted.Target) || !admitted.Scope.IsCurrent())
                throw Refused("WGO registration", "native registration lost its admitted scope");
            if (!admitted.Plan.CompleteInFlightRegistration(wgo, out string error))
                throw Refused("WGO registration", error);
        }

        [HarmonyPatch(typeof(SerializableGameMap), "DeserializeTechPoints")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void DeserializeTechPoints_Prefix(SerializableGameMap __instance, out MapOperationScope __state)
        {
            __state = null;
            RequireNoActiveOperation("technology drops");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            var scope = new MapOperationScope(__instance, requireCurrentMap: true);
            if (!scope.IsCurrent() || !CampaignMapStateBoundary.TryValidate(__instance, out string error))
                throw Refused("technology drops", "map admission failed");
            installingTechPoints = __state = scope;
        }

        [HarmonyPatch(typeof(SerializableGameMap), "DeserializeTechPoints")]
        [HarmonyFinalizer]
        public static Exception DeserializeTechPoints_Finalizer(Exception __exception, MapOperationScope __state)
        {
            if (__state != null && ReferenceEquals(installingTechPoints, __state)) installingTechPoints = null;
            return __exception;
        }

        private static void RequireAdmittedTechPoints(SerializableGameMap map)
        {
            if (installingTechPoints == null && !CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (installingTechPoints == null || !ReferenceEquals(installingTechPoints.Map, map) ||
                !installingTechPoints.IsCurrent())
                throw Refused("technology drop mutation", "install admission is missing or obsolete");
        }

        [HarmonyPatch(typeof(TechPointDrop), "Spawn")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void SpawnTechPoint_Prefix(TechPointsSpawner.Type type)
        {
            if (installingTechPoints == null) return;
            RequireAdmittedTechPoints(installingTechPoints.Map);
            if (!Enum.IsDefined(typeof(TechPointsSpawner.Type), type))
                throw Refused("technology drop spawn", "unclassified technology point type");
        }

        private static UnityEngine.Vector3 AdmitTechPosition(UnityEngine.Vector3 value, SerializableGameMap map)
        {
            RequireAdmittedTechPoints(map);
            if (installingTechPoints != null &&
                (float.IsNaN(value.x) || float.IsInfinity(value.x) ||
                 float.IsNaN(value.y) || float.IsInfinity(value.y) ||
                 float.IsNaN(value.z) || float.IsInfinity(value.z)))
                throw Refused("technology drop position", "non-finite native position");
            return value;
        }

        private static SerializedTechPointDrop AdmitTechRecord(SerializedTechPointDrop record)
        {
            if (installingTechPoints == null) return record;
            RequireAdmittedTechPoints(installingTechPoints.Map);
            if (!CampaignMapStateBoundary.TryValidateTechDrop(record, out string error))
                throw Refused("technology drop record", error);
            return record;
        }

        [HarmonyPatch(typeof(SerializableGameMap), "RestoreScene")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> RestoreScene_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                var method = instruction.operand as MethodInfo;
                if (method != null && ((method.DeclaringType == typeof(WorldGameObject) &&
                    (method.Name == "InstantiateWGOPrefab" || method.Name == "RestoreFromSerializedObject")) ||
                    (method.DeclaringType == typeof(MobSpawner) && method.Name == "FromSerializable") ||
                    (method.DeclaringType == typeof(WorldMap) && method.Name == "RescanGDPoints") ||
                    (method.DeclaringType == typeof(ObjectDynamicShadow) && method.Name == "InstantiateAllAdditionalShadows")))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels);
                    instruction.labels.Clear();
                    load.blocks.AddRange(instruction.blocks);
                    instruction.blocks.Clear();
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(RequireCurrentRestore)));
                }
                yield return instruction;
            }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "ClearSceneMap")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> ClearSceneMap_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                var method = instruction.operand as MethodInfo;
                if (method != null && ((method.DeclaringType == typeof(SaveSlotsMenuGUI) && method.Name == "PrepareScene") ||
                    (method.DeclaringType == typeof(UnityEngine.Object) && method.Name == "Destroy") ||
                    (method.DeclaringType == typeof(ChunkManager) && method.Name == "ClearChunksList") ||
                    (method.DeclaringType == typeof(ChunkedGameObject) && method.Name == "ResetAtTheBeginning")))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels);
                    instruction.labels.Clear();
                    load.blocks.AddRange(instruction.blocks);
                    instruction.blocks.Clear();
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(RequireCurrentRestore)));
                    if (method.DeclaringType != typeof(SaveSlotsMenuGUI))
                    {
                        yield return new CodeInstruction(OpCodes.Ldarg_0);
                        yield return new CodeInstruction(OpCodes.Call,
                            AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(RequireFirstClearMutation)));
                    }
                }
                yield return instruction;
                if (method != null && method.DeclaringType == typeof(SaveSlotsMenuGUI) &&
                    method.Name == "PrepareScene")
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(RequireFirstClearMutation)));
                }
                if (method != null && (method.DeclaringType == typeof(UnityEngine.Object) &&
                        method.Name == "Destroy" ||
                    method.DeclaringType == typeof(ChunkManager) && method.Name == "ClearChunksList" ||
                    method.DeclaringType == typeof(ChunkedGameObject) && method.Name == "ResetAtTheBeginning"))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(MarkFirstClearMutationStarted)));
                }
            }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "DeserializeTechPoints")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> DeserializeTechPoints_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                var field = instruction.operand as FieldInfo;
                if (instruction.opcode == OpCodes.Ldfld && field != null &&
                    field.DeclaringType == typeof(SerializedTechPointDrop) && field.Name == "type")
                {
                    var admit = new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(CampaignMapManifestPatches), nameof(AdmitTechRecord)));
                    admit.labels.AddRange(instruction.labels);
                    instruction.labels.Clear();
                    admit.blocks.AddRange(instruction.blocks);
                    instruction.blocks.Clear();
                    yield return admit;
                }
                var method = instruction.operand as MethodInfo;
                if (method != null && ((method.DeclaringType == typeof(TechPointDrop) && method.Name == "Spawn") ||
                    (method.DeclaringType == typeof(UnityEngine.Transform) && method.Name == "set_position")))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels);
                    instruction.labels.Clear();
                    load.blocks.AddRange(instruction.blocks);
                    instruction.blocks.Clear();
                    yield return load;
                    string guard = method.DeclaringType == typeof(UnityEngine.Transform) ?
                        nameof(AdmitTechPosition) : nameof(RequireAdmittedTechPoints);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CampaignMapManifestPatches), guard));
                }
                yield return instruction;
            }
        }

        [HarmonyPatch(typeof(SerializableGameMap), "SaveSceneToMe")]
        [HarmonyReversePatch]
        public static void NativeSaveSceneToMe(SerializableGameMap instance, bool at_game_start) =>
            throw new NotSupportedException("Native map capture reverse patch is not installed.");

        [HarmonyPatch(typeof(SerializableGameMap), "FromBinary")]
        [HarmonyReversePatch]
        public static void NativeFromBinary(SerializableGameMap instance, byte[] data) =>
            throw new NotSupportedException("Native map binary reverse patch is not installed.");

        [HarmonyPatch(typeof(SerializableGameMap), "FromJSON")]
        [HarmonyReversePatch]
        public static void NativeFromJSON(SerializableGameMap instance, string json) =>
            throw new NotSupportedException("Native map JSON reverse patch is not installed.");
    }
}
