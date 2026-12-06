using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Lightweight live transform lane for physics-backed non-player WGOs.
    /// Full WGOStateSync remains the authoritative reconciliation path; this keeps
    /// short-lived motion looking correct between those snapshots.
    /// </summary>
    public class LiveWGOTransformSync : SyncBehaviour
    {
        public static LiveWGOTransformSync Instance => GetInstance<LiveWGOTransformSync>();

        private struct CachedWgo
        {
            public long UniqueId;
            public WorldGameObject Wgo;
        }

        private sealed class TransformTarget
        {
            internal Vector3 Position;
            // Canonical WGO placement targets come from the authoritative
            // placement path. Live transform targets carry their exact admitted
            // envelope scope and are never applied after that scope retires.
            internal LiveWgoTransformScope Scope;
        }

        private struct TargetSnapshot
        {
            internal long UniqueId;
            internal TransformTarget Target;
        }

        private struct TransformCorrection
        {
            internal long UniqueId;
            internal TransformTarget Target;
            internal WorldGameObject Wgo;
            internal WGORegistry Registry;
            internal GameObject GameObject;
            internal Transform Transform;
            internal object ObjectDefinition;
            internal Vector3 Position;
            internal LiveWgoTransformScope Scope;
        }

        private struct StaleTransformTarget
        {
            internal long UniqueId;
            internal TransformTarget Target;
            internal bool ClearLocalState;
        }

        private const float BroadcastIntervalSeconds = 0.08f;
        private const float CacheRebuildSeconds = 3f;
        private const float MovedDistance = 0.35f;
        private const float SnapDistance = 4f;
        private const float CorrectionLerpSpeed = 8f;
        private const float LocalAuthoritySeconds = 0.45f;
        private const float DiagnosticIntervalSeconds = 5f;
        private const int CacheBuildObjectsPerFrame = 512;
        private const int BroadcastScanPerTick = 512;
        private const int MaxSendPerTick = LiveWgoTransformCodec.MaxEntries;
        private const int MaxPayloadBytes = 16 * 1024;

        private readonly List<CachedWgo> cache = new List<CachedWgo>();
        private readonly List<CachedWgo> pendingCache = new List<CachedWgo>();
        private readonly Dictionary<long, Vector3> lastBroadcastPositions = new Dictionary<long, Vector3>();
        private readonly Dictionary<long, TransformTarget> targetPositions =
            new Dictionary<long, TransformTarget>();
        private readonly Dictionary<long, float> localAuthorityUntil = new Dictionary<long, float>();
        private readonly List<StaleTransformTarget> staleTargets =
            new List<StaleTransformTarget>();
        private readonly List<TargetSnapshot> targetSnapshot =
            new List<TargetSnapshot>();
        private readonly List<LiveWgoTransformEntry> movedObjects =
            new List<LiveWgoTransformEntry>(MaxSendPerTick);
        private readonly List<TransformCorrection> pendingCorrections =
            new List<TransformCorrection>();
        // Client: per object, the last host batch whose position was taken.
        private readonly LiveWgoTransformOrder takenBatches = new LiveWgoTransformOrder();

        private List<WorldGameObject> cacheBuildSource;
        private float broadcastTimer;
        private float cacheTimer = CacheRebuildSeconds;
        private float diagnosticTimer;
        private int cacheBuildIndex;
        private int cacheBuildStartFrame;
        private int cacheBuildObjectsScanned;
        private int cacheBuildInfoLogs;
        private int broadcastScanIndex;
        private bool cacheBuildInProgress;
        private float cacheBuildStartedAt;
        private int diagSentBatches;
        private int diagSentItems;
        private int diagReceivedBatches;
        private int diagReceivedItems;
        private int diagAppliedItems;
        private int diagAuthoritySkips;
        private int diagStaleTargets;
        private int diagOlderItems;
        private int diagRefusedBatches;
        private int diagCacheBuilds;
        private int diagCacheObjectsScanned;
        private bool runtimeEnabled;

        public int CachedObjectCount => cache.Count;
        public int TargetObjectCount => targetPositions.Count;
        public int CacheBuildScannedCount => cacheBuildObjectsScanned;
        public int CacheBuildTotalCount => cacheBuildSource?.Count ?? 0;
        public bool IsRuntimeActive => runtimeEnabled && IsSyncEnabled;
        public bool IsCacheBuildInProgress => cacheBuildInProgress;
        public bool HasCompletedInitialCacheBuild { get; private set; }

        protected override string LogPrefix => "[LiveWGOTransformSync]";

        internal void AcceptCanonicalPlacement(WorldGameObject wgo, Vector3 position)
        {
            if (wgo == null || IsHost || wgo.unique_id == 0L)
                return;

            if (IsNpc(wgo))
            {
                targetPositions.Remove(wgo.unique_id);
                localAuthorityUntil.Remove(wgo.unique_id);
                lastBroadcastPositions.Remove(wgo.unique_id);
                return;
            }

            targetPositions[wgo.unique_id] = new TransformTarget { Position = position };
            localAuthorityUntil.Remove(wgo.unique_id);
            lastBroadcastPositions[wgo.unique_id] = position;
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWGOTransformSyncReceived -= OnTransformSyncReceived;
                SteamP2PManager.Instance.OnWGOTransformSyncReceived += OnTransformSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWGOTransformSyncReceived -= OnTransformSyncReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            runtimeEnabled = SessionAuthorityConfig.EnableLiveWgoTransformSync;
            if (!runtimeEnabled)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Disabled by config");
                ResetTransientState();
                return;
            }

            // Sync toggles replace only this component's lifecycle. The current
            // authenticated session/world/peer scope still owns its replay
            // floors, so an old batch cannot become new after re-enable.
            ResetTransientState();
        }

        protected override void OnSyncDisabled()
        {
            runtimeEnabled = false;
            ResetTransientState();
        }

        public void ResetSessionState()
        {
            ResetTransientState();
            takenBatches.Reset();
        }

        private void ResetTransientState()
        {
            broadcastTimer = 0f;
            cacheTimer = CacheRebuildSeconds;
            diagnosticTimer = 0f;
            cache.Clear();
            pendingCache.Clear();
            cacheBuildSource = null;
            cacheBuildIndex = 0;
            cacheBuildStartFrame = 0;
            cacheBuildObjectsScanned = 0;
            cacheBuildInfoLogs = 0;
            cacheBuildStartedAt = 0f;
            broadcastScanIndex = 0;
            cacheBuildInProgress = false;
            HasCompletedInitialCacheBuild = false;
            lastBroadcastPositions.Clear();
            targetPositions.Clear();
            localAuthorityUntil.Clear();
            targetSnapshot.Clear();
            staleTargets.Clear();
            movedObjects.Clear();
            pendingCorrections.Clear();
            ResetDiagnostics();
        }

        // The host's departure ends the scope of its batch marks; a later
        // incarnation of it starts its sequence again.
        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            LiveWgoTransformScope releasedScope = takenBatches.CurrentScope;
            if (releasedScope == null || releasedScope.SenderSteamId != peerSteamId) return;
            takenBatches.Reset();
            RetireScopedTargets(releasedScope);
        }

        private void Update()
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { UpdateInternal(); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("LWGO.Update", __profStart); }
        }

        private void UpdateInternal()
        {
            if (!runtimeEnabled || !IsSyncEnabled) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !IsSessionActive() ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            cacheTimer += Time.deltaTime;
            if (!cacheBuildInProgress && cacheTimer >= CacheRebuildSeconds)
            {
                cacheTimer = 0f;
                BeginCacheRebuild();
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            }

            if (cacheBuildInProgress)
            {
                ProcessCacheRebuild();
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            }

            broadcastTimer += Time.deltaTime;
            if (broadcastTimer >= BroadcastIntervalSeconds)
            {
                broadcastTimer = 0f;
                BroadcastMovedObjects(sequenceOperation);
            }

            diagnosticTimer += Time.deltaTime;
            if (diagnosticTimer >= DiagnosticIntervalSeconds)
            {
                diagnosticTimer = 0f;
                ReportDiagnostics();
            }
        }

        private void LateUpdate()
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { LateUpdateInternal(); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("LWGO.LateUpdate", __profStart); }
        }

        private void LateUpdateInternal()
        {
            if (!runtimeEnabled || !IsSyncEnabled || !IsSessionActive() || targetPositions.Count == 0) return;

            targetSnapshot.Clear();
            foreach (var pair in targetPositions)
                targetSnapshot.Add(new TargetSnapshot { UniqueId = pair.Key, Target = pair.Value });
            staleTargets.Clear();
            pendingCorrections.Clear();
            float snapSqr = SnapDistance * SnapDistance;
            float lerp = Mathf.Clamp01(Time.deltaTime * CorrectionLerpSpeed);
            SteamP2PManager transport = SteamP2PManager.Instance;
            LiveWgoTransformScope scopeForValidation = null;

            for (int snapshotIndex = 0; snapshotIndex < targetSnapshot.Count; snapshotIndex++)
            {
                TargetSnapshot capturedTarget = targetSnapshot[snapshotIndex];
                long uniqueId = capturedTarget.UniqueId;
                TransformTarget target = capturedTarget.Target;
                if (!IsTargetRecordCurrent(uniqueId, target)) continue;

                if (localAuthorityUntil.TryGetValue(uniqueId, out float authorityUntil) &&
                    Time.realtimeSinceStartup < authorityUntil)
                {
                    diagAuthoritySkips++;
                    continue;
                }

                LiveWgoTransformScope scope = target.Scope;
                if (scope != null && !takenBatches.IsCurrentScope(scope))
                {
                    MarkStaleTarget(uniqueId, target);
                    continue;
                }

                WorldGameObject wgo = ResolveByUniqueId(uniqueId);
                WGORegistry registry = WGORegistry.Instance;
                if (wgo == null || registry == null ||
                    !registry.IsCurrentRegistration(wgo, uniqueId))
                {
                    MarkStaleTarget(uniqueId, target);
                    diagStaleTargets++;
                    continue;
                }

                if (!ShouldSync(wgo))
                {
                    MarkStaleTarget(uniqueId, target, clearLocalState: true);
                    continue;
                }

                GameObject gameObject = wgo.gameObject;
                Transform transform = wgo.transform;
                object objectDefinition = wgo.obj_def;
                Vector3 current = GetPosition(wgo);
                Vector3 targetPosition = target.Position;
                targetPosition.z = current.z;
                Vector3 corrected = (current - targetPosition).sqrMagnitude > snapSqr
                    ? targetPosition
                    : Vector3.Lerp(current, targetPosition, lerp);

                if (scope != null) scopeForValidation = scope;
                var correction = new TransformCorrection
                {
                    UniqueId = uniqueId,
                    Target = target,
                    Wgo = wgo,
                    Registry = registry,
                    GameObject = gameObject,
                    Transform = transform,
                    ObjectDefinition = objectDefinition,
                    Position = corrected,
                    Scope = scope
                };
                if (!IsCorrectionTargetCurrent(correction))
                {
                    MarkStaleTarget(uniqueId, target);
                    continue;
                }
                pendingCorrections.Add(correction);
            }

            // Resolving all WGOs and reading their native transforms can invoke
            // game callbacks. Refresh the full lobby/member/owner/advertisement
            // proof once after those queries, then use the cheaper exact
            // world-root and peer-lifetime terminal check for each mutation.
            bool authorityCurrent = scopeForValidation == null ||
                (transport != null &&
                 transport.IsLiveWgoTransformScopeCurrent(scopeForValidation));
            LiveWgoTransformScope retiredScope = !authorityCurrent && transport != null &&
                transport.IsLiveWgoTransformScopeRetired(scopeForValidation)
                    ? scopeForValidation : null;
            RemoveStaleTargets();
            if (retiredScope != null)
                RetireScopedTargets(retiredScope);

            LiveWgoTransformScope terminalRetiredScope = null;
            for (int i = 0; i < pendingCorrections.Count; i++)
            {
                TransformCorrection correction = pendingCorrections[i];
                LiveWgoTransformScope scope = correction.Scope;
                if (!IsCorrectionTargetCurrent(correction))
                {
                    MarkStaleTarget(correction.UniqueId, correction.Target);
                    continue;
                }

                if (scope != null)
                {
                    if (!authorityCurrent || terminalRetiredScope != null || transport == null ||
                        !takenBatches.IsCurrentScope(scope))
                        continue;

                    // Steam authority was refreshed once for the batch. This
                    // terminal proof retains only the native-root and peer
                    // lifetime checks for this target.
                    if (!transport.IsLiveWgoTransformScopeTerminalCurrent(scope))
                    {
                        if (transport.IsLiveWgoTransformScopeRetired(scope))
                            terminalRetiredScope = scope;
                        continue;
                    }
                }

                // Full-scope and native-root queries can synchronously deliver
                // a newer transform or canonical placement. Only the exact
                // target record and registered native object captured above may
                // receive this correction.
                if (!IsCorrectionTargetCurrent(correction) ||
                    (scope != null && !takenBatches.IsCurrentScope(scope)))
                {
                    MarkStaleTarget(correction.UniqueId, correction.Target);
                    continue;
                }

                bool placed = TryPlacePosition(correction.Wgo, correction.Position);
                if (!placed)
                {
                    // PlaceAtPos may have replaced the target or native world.
                    // Recheck before the fallback transform write.
                    if (!IsCorrectionReadyForNativeWrite(correction, transport))
                    {
                        MarkStaleTarget(correction.UniqueId, correction.Target);
                        continue;
                    }
                    correction.Transform.position = correction.Position;
                }

                // PlaceAtPos can dispatch game callbacks. Fence every later
                // physics/cache mutation against a successor target, native
                // registration, or retired peer/world.
                if (!IsCorrectionReadyForNativeWrite(correction, transport))
                {
                    MarkStaleTarget(correction.UniqueId, correction.Target);
                    if (scope != null && transport != null &&
                        transport.IsLiveWgoTransformScopeRetired(scope))
                        terminalRetiredScope = scope;
                    continue;
                }

                StopPhysics(correction.Wgo);
                if (!IsCorrectionTargetCurrent(correction) ||
                    (scope != null && !takenBatches.IsCurrentScope(scope)))
                {
                    MarkStaleTarget(correction.UniqueId, correction.Target);
                    continue;
                }
                lastBroadcastPositions[correction.UniqueId] = correction.Position;
                diagAppliedItems++;
            }

            if (terminalRetiredScope != null)
                RetireScopedTargets(terminalRetiredScope);
            RemoveStaleTargets();
            targetSnapshot.Clear();
            pendingCorrections.Clear();
        }

        private void RemoveStaleTargets()
        {
            for (int i = 0; i < staleTargets.Count; i++)
            {
                StaleTransformTarget stale = staleTargets[i];
                if (!IsTargetRecordCurrent(stale.UniqueId, stale.Target))
                    continue;

                targetPositions.Remove(stale.UniqueId);
                if (stale.ClearLocalState)
                {
                    localAuthorityUntil.Remove(stale.UniqueId);
                    lastBroadcastPositions.Remove(stale.UniqueId);
                }
            }
            staleTargets.Clear();
        }

        private bool IsTargetRecordCurrent(long uniqueId, TransformTarget target) =>
            target != null && targetPositions.TryGetValue(uniqueId, out TransformTarget current) &&
            ReferenceEquals(current, target);

        private bool IsCorrectionTargetCurrent(TransformCorrection correction)
        {
            WorldGameObject wgo = correction.Wgo;
            WGORegistry registry = correction.Registry;
            return correction.Target != null &&
                IsTargetRecordCurrent(correction.UniqueId, correction.Target) &&
                ReferenceEquals(correction.Target.Scope, correction.Scope) &&
                wgo != null && registry != null && ReferenceEquals(WGORegistry.Instance, registry) &&
                registry.IsCurrentRegistration(wgo, correction.UniqueId) &&
                wgo.unique_id == correction.UniqueId &&
                wgo.gameObject != null && correction.GameObject != null &&
                ReferenceEquals(wgo.gameObject, correction.GameObject) &&
                wgo.transform != null && correction.Transform != null &&
                ReferenceEquals(wgo.transform, correction.Transform) &&
                ReferenceEquals(wgo.obj_def, correction.ObjectDefinition);
        }

        private bool IsCorrectionReadyForNativeWrite(
            TransformCorrection correction, SteamP2PManager transport)
        {
            if (!IsCorrectionTargetCurrent(correction)) return false;
            LiveWgoTransformScope scope = correction.Scope;
            if (scope == null) return true;
            return transport != null && takenBatches.IsCurrentScope(scope) &&
                transport.IsLiveWgoTransformScopeTerminalCurrent(scope) &&
                IsCorrectionTargetCurrent(correction) && takenBatches.IsCurrentScope(scope);
        }

        private void MarkStaleTarget(long uniqueId, TransformTarget target,
            bool clearLocalState = false)
        {
            if (target == null) return;
            staleTargets.Add(new StaleTransformTarget
            {
                UniqueId = uniqueId,
                Target = target,
                ClearLocalState = clearLocalState
            });
        }

        private void BroadcastMovedObjects(object sequenceOperation)
        {
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            // Shared world objects are host-authoritative. Allowing a client to publish
            // its stationary observer copy can pin a host-side scripted NPC in place
            // (notably the donkey while its FlowScript is walking it off screen).
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsHost) return;

            if (cache.Count == 0) return;

            movedObjects.Clear();
            float movedSqr = MovedDistance * MovedDistance;
            int cacheCount = cache.Count;
            if (broadcastScanIndex < 0 || broadcastScanIndex >= cacheCount)
                broadcastScanIndex = 0;

            int scanned = 0;
            while (scanned < cacheCount &&
                   scanned < BroadcastScanPerTick &&
                   movedObjects.Count < MaxSendPerTick)
            {
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                int index = (broadcastScanIndex + scanned) % cacheCount;
                scanned++;

                CachedWgo item = cache[index];
                WorldGameObject wgo = item.Wgo;
                if (wgo == null)
                {
                    lastBroadcastPositions.Remove(item.UniqueId);
                    continue;
                }

                Vector3 pos = GetPosition(wgo);
                if (!lastBroadcastPositions.TryGetValue(item.UniqueId, out Vector3 previous))
                {
                    lastBroadcastPositions[item.UniqueId] = pos;
                    continue;
                }

                if ((pos - previous).sqrMagnitude < movedSqr) continue;

                lastBroadcastPositions[item.UniqueId] = pos;
                localAuthorityUntil[item.UniqueId] = Time.realtimeSinceStartup + LocalAuthoritySeconds;
                targetPositions.Remove(item.UniqueId);
                movedObjects.Add(new LiveWgoTransformEntry { UniqueId = item.UniqueId, X = pos.x, Y = pos.y, Z = pos.z });
            }

            broadcastScanIndex = cacheCount > 0 ? (broadcastScanIndex + scanned) % cacheCount : 0;

            if (movedObjects.Count == 0) return;

            if (!TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                sequence == uint.MaxValue) return;
            byte[] payload = LiveWgoTransformCodec.Encode(sequence + 1U, movedObjects);
            if (payload.Length > MaxPayloadBytes)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Payload too large ({payload.Length}); skipping");
                return;
            }

            SteamP2PManager.Instance?.BroadcastWGOTransformSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            diagSentBatches++;
            diagSentItems += movedObjects.Count;
        }

        private void OnTransformSyncReceived(CSteamID senderID, byte[] payload,
            WorldGenerationEnvelope envelope)
        {
            if (!runtimeEnabled || !IsSyncEnabled || payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return;

            // The host owns shared WGO simulation and must never consume client
            // transform corrections. Clients only accept the lobby owner, which
            // is the one peer that broadcasts them.
            if (onlineCoop.IsHost) return;

            if (!LiveWgoTransformCodec.TryDecode(payload, out uint sequence, out var updates, out _))
            {
                diagRefusedBatches++;
                return;
            }
            SteamP2PManager transport = SteamP2PManager.Instance;
            LiveWgoTransformScope scope = transport != null
                ? transport.TryCaptureLiveWgoTransformScope(senderID, envelope)
                : null;
            if (scope == null)
            {
                diagRefusedBatches++;
                return;
            }

            if (!takenBatches.TryEnterScope(scope, out bool scopeChanged))
            {
                diagRefusedBatches++;
                return;
            }
            if (scopeChanged) RetireScopedTargets();

            int accepted = 0;
            for (int i = 0; i < updates.Count; i++)
            {
                long uniqueId = updates[i].UniqueId;
                if (uniqueId == 0L) continue;

                if (localAuthorityUntil.TryGetValue(uniqueId, out float authorityUntil) &&
                    Time.realtimeSinceStartup < authorityUntil)
                {
                    diagAuthoritySkips++;
                    continue;
                }

                // The complete batch scope was closed immediately before any
                // mark or target changes. This loop performs only dictionary and
                // scalar work, so no callback can replace the sender or world in
                // the middle of the batch.
                if (!takenBatches.TryTake(uniqueId, sequence))
                {
                    diagOlderItems++;
                    continue;
                }

                targetPositions[uniqueId] = new TransformTarget
                {
                    Position = new Vector3(updates[i].X, updates[i].Y, updates[i].Z),
                    Scope = scope
                };
                accepted++;
            }

            if (accepted > 0)
            {
                diagReceivedBatches++;
                diagReceivedItems += accepted;
            }
        }

        private void RetireScopedTargets(LiveWgoTransformScope scopeToRetire = null)
        {
            foreach (var pair in targetPositions)
            {
                LiveWgoTransformScope scope = pair.Value?.Scope;
                if (scope != null && (scopeToRetire == null ||
                    scope.SameLifetimeIdentity(scopeToRetire)))
                    MarkStaleTarget(pair.Key, pair.Value, clearLocalState: true);
            }
            RemoveStaleTargets();
        }

        private void BeginCacheRebuild()
        {
            WGORegistry registry = WGORegistry.Instance;
            cacheBuildSource = registry?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
            cacheBuildIndex = 0;
            cacheBuildObjectsScanned = 0;
            cacheBuildStartFrame = Time.frameCount;
            cacheBuildStartedAt = Time.realtimeSinceStartup;
            pendingCache.Clear();
            cacheBuildInProgress = cacheBuildSource != null;
        }

        private void ProcessCacheRebuild()
        {
            if (cacheBuildSource == null)
            {
                FinishCacheRebuild();
                return;
            }

            int processed = 0;
            while (cacheBuildIndex < cacheBuildSource.Count && processed < CacheBuildObjectsPerFrame)
            {
                WorldGameObject wgo = cacheBuildSource[cacheBuildIndex++];
                processed++;
                if (!ShouldSync(wgo)) continue;

                long uniqueId = wgo.unique_id;
                if (uniqueId == 0L) continue;

                pendingCache.Add(new CachedWgo { UniqueId = uniqueId, Wgo = wgo });
                if (!lastBroadcastPositions.ContainsKey(uniqueId))
                    lastBroadcastPositions[uniqueId] = GetPosition(wgo);
            }

            diagCacheObjectsScanned += processed;
            cacheBuildObjectsScanned += processed;

            if (cacheBuildIndex >= cacheBuildSource.Count)
            {
                FinishCacheRebuild();
            }
        }

        private void FinishCacheRebuild()
        {
            cache.Clear();
            cache.AddRange(pendingCache);
            pendingCache.Clear();
            cacheBuildSource = null;
            cacheBuildIndex = 0;
            broadcastScanIndex = 0;
            cacheBuildInProgress = false;
            HasCompletedInitialCacheBuild = true;
            diagCacheBuilds++;

            if (cacheBuildInfoLogs < 3)
            {
                cacheBuildInfoLogs++;
                int frames = Mathf.Max(1, Time.frameCount - cacheBuildStartFrame + 1);
                float elapsedMs = Mathf.Max(0f, (Time.realtimeSinceStartup - cacheBuildStartedAt) * 1000f);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Cache rebuild completed: scanned={cacheBuildObjectsScanned}, " +
                    $"cached={cache.Count}, frames={frames}, elapsed_ms={elapsedMs:F1}");
            }
        }

        private bool IsSessionActive()
        {
            return IsOnline && MainGame.me != null && MainGame.game_started;
        }

        private static bool ShouldSync(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_player || IsNpc(wgo)) return false;
            if (wgo.GetComponent<FloatingWorldGameObject>() != null) return false;
            if (wgo.GetComponent<RemoteBuildingPreviewMarker>() != null) return false;

            Scene scene = wgo.gameObject.scene;
            if (!scene.IsValid() || string.IsNullOrEmpty(scene.name)) return false;

            if (wgo.GetComponent<DropResGameObject>() != null) return false;

            return wgo.GetComponent<Rigidbody2D>() != null ||
                   wgo.GetComponentInChildren<Rigidbody2D>(true) != null;
        }

        private static bool IsNpc(WorldGameObject wgo)
        {
            if (wgo?.obj_def == null)
                return false;

            try { return wgo.obj_def.IsNPC(); }
            catch { return false; }
        }

        private static WorldGameObject ResolveByUniqueId(long uniqueId)
        {
            if (uniqueId == 0L) return null;

            if (WGORegistry.Instance != null && WGORegistry.Instance.TryGet(uniqueId, out var indexed))
                return indexed;

            List<WorldGameObject> objects = WGORegistry.Instance?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
            if (objects == null) return null;

            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject wgo = objects[i];
                if (wgo != null && wgo.unique_id == uniqueId) return wgo;
            }

            return null;
        }

        private static Vector3 GetPosition(WorldGameObject wgo)
        {
            if (wgo == null) return Vector3.zero;
            return wgo.transform != null ? wgo.transform.position : wgo.pos3;
        }

        private static bool TryPlacePosition(WorldGameObject wgo, Vector3 position)
        {
            if (wgo == null) return false;
            try
            {
                wgo.PlaceAtPos(position);
                return true;
            }
            catch { return false; }
        }

        private static void StopPhysics(WorldGameObject wgo)
        {
            if (wgo == null) return;

            Rigidbody2D[] bodies = wgo.GetComponentsInChildren<Rigidbody2D>(true);
            for (int i = 0; i < bodies.Length; i++)
            {
                Rigidbody2D body = bodies[i];
                if (body == null) continue;
                body.velocity = Vector2.zero;
                body.angularVelocity = 0f;
            }
        }

        private void ReportDiagnostics()
        {
            if (diagSentBatches == 0 && diagReceivedBatches == 0 && diagAppliedItems == 0 &&
                diagAuthoritySkips == 0 && diagStaleTargets == 0 && diagCacheBuilds == 0 &&
                diagOlderItems == 0 && diagRefusedBatches == 0) return;

            CoopMod.Logger.LogDebug(
                $"{LogPrefix} cache={cache.Count} targets={targetPositions.Count} " +
                $"sent={diagSentBatches}/{diagSentItems} recv={diagReceivedBatches}/{diagReceivedItems} " +
                $"applied={diagAppliedItems} authority-skips={diagAuthoritySkips} stale={diagStaleTargets} " +
                $"older={diagOlderItems} refused={diagRefusedBatches} " +
                $"cache-builds={diagCacheBuilds} scanned={diagCacheObjectsScanned}");
            ResetDiagnostics();
        }

        private void ResetDiagnostics()
        {
            diagSentBatches = 0;
            diagSentItems = 0;
            diagReceivedBatches = 0;
            diagReceivedItems = 0;
            diagAppliedItems = 0;
            diagAuthoritySkips = 0;
            diagStaleTargets = 0;
            diagOlderItems = 0;
            diagRefusedBatches = 0;
            diagCacheBuilds = 0;
            diagCacheObjectsScanned = 0;
        }
    }
}
