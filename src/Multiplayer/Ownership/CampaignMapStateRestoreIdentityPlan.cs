using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Prepares the native restore copy of legacy campaign WGOs whose saved ID
    /// is the allocation sentinel. The admitted source map is never rewritten.
    /// IDs are a deterministic, reserved native-object domain so identical
    /// checkpoint rows produce the same IDs on peers with different allocators.
    /// </summary>
    internal sealed class CampaignMapRestoreIdentityPlan
    {
        internal const long CanonicalIdMinimum = 1500000000L;
        internal const long CanonicalIdMaximum = 1999999999L;
        internal const long MaximumExactlyRepresentableInteger = 9007199254740991L;
        internal const int MaximumLiveSurvivors = 128;
        internal const int MaximumRootOnlyRowsForRepeatedPin = 128;
        private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo WgosField = typeof(SerializableGameMap).GetField("_wgos", InstancePrivate);
        private static readonly FieldInfo SpawnersField = typeof(SerializableGameMap).GetField("_spawners", InstancePrivate);
        private static readonly FieldInfo WorkersField = typeof(SavedWorkersList).GetField("_workers", InstancePrivate);
        private static readonly FieldInfo WorkerWgoIdField = typeof(Worker).GetField("_wgo_unique_id", InstancePrivate);
        private static readonly FieldInfo ItemParamsField = typeof(Item).GetField("_params", InstancePrivate);
        private static readonly FieldInfo ItemMinimumField = typeof(Item).GetField("min_value", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo ItemMaximumField = typeof(Item).GetField("max_value", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo ItemSelfChanceField = typeof(Item).GetField("self_chance", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo ItemCommonChanceField = typeof(Item).GetField("common_chance", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo GameResTypesField = typeof(GameRes).GetField("_res_type", InstancePrivate);
        private static readonly FieldInfo GameResValuesField = typeof(GameRes).GetField("_res_v", InstancePrivate);
        private static readonly FieldInfo ExpressionCacheField = typeof(SmartExpression).GetField("_exp", InstancePrivate);
        private static readonly FieldInfo ExpressionWgoField = typeof(SmartExpression).GetField("_wgo", InstancePrivate);
        private static readonly MethodInfo MemberwiseCloneMethod = typeof(object).GetMethod(
            "MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo NativeIteratorField = typeof(UniqueID).GetField("_unique_id", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo WorldMapIdsField = typeof(WorldMap).GetField("_objs_ids", BindingFlags.Static | BindingFlags.NonPublic);

        private readonly SerializableGameMap map;
        private readonly GameSave save;
        private readonly List<SerializableWGO> sourceList;
        private readonly SerializableWGO[] sourceRows;
        private readonly long[] replacementIds;
        private readonly CampaignMapRestoreIdentityCursor cursor;
        private readonly List<WorldGameObject> liveObjects;
        private readonly WorldGameObject[] liveRows;
        private readonly Transform worldRoot;
        private readonly HashSet<int> rootInstanceIds;
        private readonly HashSet<int> rootPlayerInstanceIds;
        private readonly Dictionary<int, long> rootUniqueIdsByInstance;
        private readonly Dictionary<int, WorldGameObject> rootObjectsByInstance;
        private readonly HashSet<int> rootOnlyInstanceIds;
        private readonly HashSet<long> survivorIds;
        private readonly HashSet<long> savedPositiveIds;
        private readonly Dictionary<int, long> liveIdsByInstance;
        private readonly Dictionary<int, WorldGameObject> liveObjectsByInstance;
        private readonly Dictionary<int, int> liveIndexesByInstance;
        private readonly HashSet<int> expectedLiveSurvivorInstances;
        private readonly ReservationSnapshot reservations;
        private readonly SpawnerRestoreAssociation spawnerAssociation;
        private readonly Func<bool> isScopeCurrent;
        private readonly bool immediateClearPending;
        private readonly long nativeIterator;
        private readonly long saveIterator;
        private bool synchronousClearComplete;
        private bool firstClearMutationStarted;
        private bool firstInstallReservationsValidated;
        private readonly HashSet<int> registeredRestoreInstances = new HashSet<int>();
        private readonly HashSet<long> registeredRestoreIds = new HashSet<long>();
        private readonly HashSet<int> completedRestoreTargets = new HashSet<int>();
        private readonly CompletedRestoreTargetWitnesses<WorldGameObject> completedRestoreTargetWitnesses;
        private WorldGameObject activeRestoreTarget;
        private long activeRestoreId;
        private int activeRestoreIndex = -1;
        private SerializableWGO activeRestoreValue;
        private bool registrationPending;
        private bool registrationAlreadyPresent;
        private int registrationExistingIndex = -1;
        private int registrationListCountBefore;

        private CampaignMapRestoreIdentityPlan(SerializableGameMap map, GameSave save,
            List<SerializableWGO> sourceList, SerializableWGO[] sourceRows,
            long[] replacementIds, List<WorldGameObject> liveObjects,
            WorldGameObject[] liveRows, Transform worldRoot,
            HashSet<int> rootInstanceIds, HashSet<int> rootPlayerInstanceIds,
            Dictionary<int, long> rootUniqueIdsByInstance,
            Dictionary<int, WorldGameObject> rootObjectsByInstance,
            HashSet<int> rootOnlyInstanceIds,
            HashSet<long> survivorIds,
            Dictionary<int, long> liveIdsByInstance,
            Dictionary<int, WorldGameObject> liveObjectsByInstance,
            Dictionary<int, int> liveIndexesByInstance,
            HashSet<int> expectedLiveSurvivorInstances,
            ReservationSnapshot reservations, SpawnerRestoreAssociation spawnerAssociation,
            HashSet<long> savedPositiveIds, bool immediateClearPending,
            long nativeIterator, long saveIterator, Func<bool> isScopeCurrent)
        {
            this.map = map;
            this.save = save;
            this.sourceList = sourceList;
            this.sourceRows = sourceRows;
            this.replacementIds = replacementIds;
            cursor = new CampaignMapRestoreIdentityCursor(sourceList, sourceRows,
                replacementIds, reservations.InstallRows);
            this.liveObjects = liveObjects;
            this.liveRows = liveRows;
            this.worldRoot = worldRoot;
            this.rootInstanceIds = rootInstanceIds;
            this.rootPlayerInstanceIds = rootPlayerInstanceIds;
            this.rootUniqueIdsByInstance = rootUniqueIdsByInstance;
            this.rootObjectsByInstance = rootObjectsByInstance;
            this.rootOnlyInstanceIds = rootOnlyInstanceIds;
            this.survivorIds = survivorIds;
            this.liveIdsByInstance = liveIdsByInstance;
            this.liveObjectsByInstance = liveObjectsByInstance;
            this.liveIndexesByInstance = liveIndexesByInstance;
            this.expectedLiveSurvivorInstances = expectedLiveSurvivorInstances;
            this.reservations = reservations;
            this.spawnerAssociation = spawnerAssociation;
            this.savedPositiveIds = savedPositiveIds;
            this.immediateClearPending = immediateClearPending;
            this.nativeIterator = nativeIterator;
            this.saveIterator = saveIterator;
            this.isScopeCurrent = isScopeCurrent;
            completedRestoreTargetWitnesses = new CompletedRestoreTargetWitnesses<WorldGameObject>(
                target => target != null,
                target => target == null ? 0 : target.GetInstanceID(),
                target => target == null ? long.MinValue : target.unique_id);
        }

        internal int SourceRowCount => sourceRows.Length;
        internal int ConsumedRowCount => cursor.ConsumedRowCount;

        internal static bool TryReadNativeIterator(out long value)
        {
            value = 0L;
            try
            {
                if (NativeIteratorField == null || NativeIteratorField.FieldType != typeof(long) ||
                    !NativeIteratorField.IsStatic) return false;
                value = (long)NativeIteratorField.GetValue(null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// This mirrors the native preincrement and -1/0 skips, while reserving
        /// the canonical range and preventing signed wraparound. The Harmony
        /// prefix uses this only while authenticated online campaign play is active.
        /// </summary>
        internal static bool TryPlanNextNativeId(long current, out long next)
        {
            next = 0L;
            if (current >= MaximumExactlyRepresentableInteger - 1L) return false;
            long candidate = current + 1L;
            while (candidate == -1L || candidate == 0L) candidate++;
            if (candidate >= CanonicalIdMinimum && candidate <= CanonicalIdMaximum)
                candidate = CanonicalIdMaximum + 1L;
            next = candidate;
            return true;
        }

        // Returns false only when the native positive-ID domain has exhausted
        // exact integer precision. useNativeAllocator stays true for ordinary
        // IDs and for the native -1/0 recursion path.
        internal static bool TryPlanNativeIdAllocation(long current, out bool useNativeAllocator,
            out long next)
        {
            useNativeAllocator = true;
            next = 0L;
            if (current >= MaximumExactlyRepresentableInteger - 1L) return false;
            long nativeSuccessor = current + 1L;
            // The native method already recursively skips these two sentinels.
            if (nativeSuccessor == -1L || nativeSuccessor == 0L) return true;
            if (nativeSuccessor < CanonicalIdMinimum || nativeSuccessor > CanonicalIdMaximum)
            {
                next = nativeSuccessor;
                return true;
            }
            if (!TryPlanNextNativeId(current, out next)) return false;
            useNativeAllocator = false;
            return true;
        }

        internal static bool TryCreate(SerializableGameMap target, GameSave targetSave,
            Transform worldRoot, List<WorldGameObject> worldMapObjects,
            long nativeIterator, bool immediateClearPending, Func<bool> canPublish,
            out CampaignMapRestoreIdentityPlan plan, out string error)
        {
            plan = null;
            error = "native restore identity scope is obsolete";
            try
            {
                if (target == null || targetSave == null || worldRoot == null ||
                    worldMapObjects == null || canPublish == null || !canPublish()) return false;
                if (targetSave.unique_id_iterator < -1L || nativeIterator < -1L ||
                    targetSave.unique_id_iterator >= MaximumExactlyRepresentableInteger - 1L ||
                    nativeIterator >= MaximumExactlyRepresentableInteger - 1L)
                { error = "native unique ID iterator is outside the safe positive domain"; return false; }
                if (WgosField == null || SpawnersField == null || WorkersField == null ||
                    WorkerWgoIdField == null || WgosField.FieldType != typeof(List<SerializableWGO>) ||
                    SpawnersField.FieldType != typeof(List<MobSpawner.SerializableSpawner>) ||
                    WorkersField.FieldType != typeof(List<Worker>) ||
                    WorkerWgoIdField.FieldType != typeof(long) || WorldMapIdsField == null ||
                    WorldMapIdsField.FieldType != typeof(HashSet<long>) ||
                    !(WorldMapIdsField.GetValue(null) is HashSet<long>))
                { error = "native identity census is unclassified"; return false; }
                if (!CampaignMapStateBoundary.TryCaptureRestoreLists(target, out var wgos,
                        out var spawners, out string captureError))
                { error = captureError; return false; }
                if (wgos.Count > CampaignMapStateBoundary.MaxWgos ||
                    spawners.Count > CampaignMapStateBoundary.MaxSpawners ||
                    worldMapObjects.Count > CampaignMapStateBoundary.MaxWgos * 4)
                { error = "native identity census exceeds its bound"; return false; }

                SerializableWGO[] sourceRows = wgos.ToArray();
                WorldGameObject[] liveRows = worldMapObjects.ToArray();
                if (!ReservationSnapshot.TryCreate(target, targetSave, wgos, spawners,
                        sourceRows, out ReservationSnapshot reservations, out captureError))
                { error = captureError; return false; }
                WorldGameObject[] rootRows = worldRoot.GetComponentsInChildren<WorldGameObject>(true);
                if (!canPublish()) { error = "native identity census was superseded"; return false; }
                var rootIds = new HashSet<int>();
                var rootPlayerIds = new HashSet<int>();
                var rootUniqueIdsByInstance = new Dictionary<int, long>();
                var rootObjectsByInstance = new Dictionary<int, WorldGameObject>();
                for (int i = 0; i < rootRows.Length; i++)
                {
                    WorldGameObject row = rootRows[i];
                    if (row == null) { error = "native world root changed during identity census"; return false; }
                    int instanceId = row.GetInstanceID();
                    if (!rootIds.Add(instanceId))
                    { error = "native world root contains a duplicate WGO instance"; return false; }
                    rootUniqueIdsByInstance.Add(instanceId, row.unique_id);
                    rootObjectsByInstance.Add(instanceId, row);
                    if (row.GetComponent<PlayerComponent>() != null) rootPlayerIds.Add(instanceId);
                }

                var occupied = new HashSet<long>();
                var savedPositiveIds = new HashSet<long>();
                var survivorIds = new HashSet<long>();
                var replaceableLiveIds = new HashSet<long>();
                var liveIdsByInstance = new Dictionary<int, long>();
                var liveObjectsByInstance = new Dictionary<int, WorldGameObject>();
                var liveIndexesByInstance = new Dictionary<int, int>();
                var expectedLiveSurvivorInstances = new HashSet<int>();
                int itemNodes = 0;
                for (int i = 0; i < sourceRows.Length; i++)
                {
                    SerializableWGO row = sourceRows[i];
                    if (row.unique_id > 0L)
                    {
                        if (!savedPositiveIds.Add(row.unique_id))
                        { error = "native map contains duplicate positive WGO IDs"; return false; }
                        occupied.Add(row.unique_id);
                    }
                    AddPositive(occupied, row.worker_unique_id);
                    AddPositive(occupied, row.linked_worker_unique_id);
                    if (!CollectWgoItemWorkerIds(row, occupied, ref itemNodes))
                    { error = "native item worker-reference census exceeded its bound"; return false; }
                }
                for (int i = 0; i < spawners.Count; i++)
                {
                    var row = spawners[i];
                    AddPositive(occupied, row.unique_id);
                    if (row.mobs != null)
                        for (int j = 0; j < row.mobs.Count; j++) AddPositive(occupied, row.mobs[j]);
                }
                SavedWorkersList savedWorkers = targetSave.workers;
                if (savedWorkers != null)
                {
                    var workers = WorkersField.GetValue(savedWorkers) as List<Worker>;
                    if (workers == null || workers.Count > 65536)
                    { error = "native worker-reference census is missing or oversized"; return false; }
                    for (int i = 0; i < workers.Count; i++)
                    {
                        Worker worker = workers[i];
                        if (worker == null) { error = "native worker-reference census contains a null row"; return false; }
                        AddPositive(occupied, worker.worker_unique_id);
                        AddPositive(occupied, (long)WorkerWgoIdField.GetValue(worker));
                    }
                }
                for (int i = 0; i < liveRows.Length; i++)
                {
                    WorldGameObject row = liveRows[i];
                    if (row == null) continue;
                    long id = row.unique_id;
                    int instanceId = row.GetInstanceID();
                    if (liveIdsByInstance.ContainsKey(instanceId))
                    { error = "native live WGO census contains a duplicate instance"; return false; }
                    liveIdsByInstance.Add(instanceId, id);
                    liveObjectsByInstance.Add(instanceId, row);
                    liveIndexesByInstance.Add(instanceId, i);
                    bool inRoot = rootIds.Contains(instanceId);
                    bool survives = !inRoot || row.GetComponent<PlayerComponent>() != null;
                    if (survives)
                    {
                        expectedLiveSurvivorInstances.Add(instanceId);
                        AddPositive(survivorIds, id);
                    }
                    else AddPositive(replaceableLiveIds, id);
                }
                // The transform hierarchy and WorldMap's native registration
                // list have independent lifecycles. Root-only objects still
                // reserve their current IDs, but are never treated as registered.
                for (int i = 0; i < rootRows.Length; i++)
                {
                    WorldGameObject row = rootRows[i];
                    int instanceId = row.GetInstanceID();
                    if (liveIdsByInstance.ContainsKey(instanceId)) continue;
                    if (rootPlayerIds.Contains(instanceId)) AddPositive(survivorIds, row.unique_id);
                    else AddPositive(replaceableLiveIds, row.unique_id);
                }
                var rootOnlyInstanceIds = new HashSet<int>(rootIds);
                rootOnlyInstanceIds.ExceptWith(liveIdsByInstance.Keys);
                if (rootOnlyInstanceIds.Count > MaximumRootOnlyRowsForRepeatedPin)
                { error = "native root-only WGO subset exceeds its bounded currentness policy"; return false; }
                if (immediateClearPending &&
                    (rootPlayerIds.Count > MaximumLiveSurvivors ||
                     expectedLiveSurvivorInstances.Count > MaximumLiveSurvivors))
                { error = "native synchronous-clear survivor set exceeds its bound"; return false; }
                if (!canPublish()) { error = "native identity census was superseded"; return false; }
                // Replaceable old scene objects are not added to the deterministic
                // ID probe set: local allocation differs by peer. If a canonical
                // candidate would overlap one, the operation requires the existing
                // synchronous in-game clear; delayed Destroy/OnDestroy is unsafe.
                if (!TryAssignCanonicalIds(sourceRows, occupied, CanonicalIdMinimum,
                        CanonicalIdMaximum, out long[] ids, out error)) return false;
                if (!TryValidateLiveIdCollisions(ids, savedPositiveIds, survivorIds,
                        replaceableLiveIds, immediateClearPending, out error)) return false;
                if (!reservations.TryPrepareInstallRows(ids, out error)) return false;
                if (!SpawnerRestoreAssociation.TryCreate(reservations.SpawnerRows,
                        reservations.IsSpawnerRowCurrent, out SpawnerRestoreAssociation spawnerAssociation,
                        out error)) return false;

                if (!canPublish()) { error = "native identity plan was superseded"; return false; }
                plan = new CampaignMapRestoreIdentityPlan(target, targetSave, wgos,
                    sourceRows, ids, worldMapObjects, liveRows, worldRoot, rootIds,
                    rootPlayerIds, rootUniqueIdsByInstance, rootObjectsByInstance,
                    rootOnlyInstanceIds,
                    survivorIds, liveIdsByInstance, liveObjectsByInstance,
                    liveIndexesByInstance,
                    expectedLiveSurvivorInstances, reservations, spawnerAssociation,
                    savedPositiveIds,
                    immediateClearPending, nativeIterator,
                    targetSave.unique_id_iterator, canPublish);
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                plan = null;
                error = "native WGO identity plan could not be prepared";
                return false;
            }
        }

        internal bool IsPreClearCurrent(out string error)
        {
            error = "native restore identity plan is obsolete";
            try
            {
                if (map == null || save == null || !ReferenceEquals(save.map, map))
                { error = "native restore no longer targets the admitted campaign map"; return false; }
                if (save.unique_id_iterator != saveIterator)
                {
                    error = "the campaign save's unique-ID iterator moved from " + saveIterator +
                        " to " + save.unique_id_iterator + " during the restore";
                    return false;
                }
                if (!TryReadNativeIterator(out long currentIterator))
                { error = "the native unique-ID iterator could not be read"; return false; }
                if (currentIterator != nativeIterator)
                {
                    error = "the native unique-ID iterator moved from " + nativeIterator +
                        " to " + currentIterator + " during the restore";
                    return false;
                }
                if (!isScopeCurrent())
                { error = "the online session or campaign scope changed during the restore"; return false; }
                if (!ReferenceEquals(WgosField?.GetValue(map), sourceList))
                { error = "the native map's WGO list was replaced during the restore"; return false; }
                if (sourceList.Count != sourceRows.Length || !SameRows(sourceList, sourceRows))
                { error = "the native map's admitted WGO rows changed during the restore"; return false; }
                if (!reservations.IsCurrent(map, save))
                { error = "the native map's reservation rows changed during the restore"; return false; }
                if (!ReferenceEquals(WorldMap.objs, liveObjects))
                { error = "the native registered-WGO list was replaced during the restore"; return false; }

                WorldGameObject[] currentRoot = worldRoot?.GetComponentsInChildren<WorldGameObject>(true);
                if (currentRoot == null)
                { error = "the native world root is unavailable"; return false; }
                var currentRootIds = new HashSet<int>();
                for (int i = 0; i < currentRoot.Length; i++)
                {
                    WorldGameObject row = currentRoot[i];
                    if (row == null || !currentRootIds.Add(row.GetInstanceID()))
                    { error = "the native world root changed during the restore"; return false; }
                }
                if (synchronousClearComplete)
                {
                    foreach (int id in rootPlayerInstanceIds)
                        if (!currentRootIds.Contains(id))
                        { error = "the synchronous clear removed an admitted player survivor"; return false; }
                    foreach (int id in rootInstanceIds)
                        if (!rootPlayerInstanceIds.Contains(id) && currentRootIds.Contains(id))
                        { error = "the synchronous clear left an admitted non-player root object"; return false; }
                    if (currentRootIds.Any(id => !rootInstanceIds.Contains(id)))
                    { error = "the synchronous clear exposed a world-root object outside the admitted census"; return false; }
                }
                else if (!SameInstanceIds(currentRootIds, rootInstanceIds))
                { error = "the world root changed before the synchronous clear"; return false; }

                WorldGameObject[] currentLive = liveObjects.ToArray();
                if (!synchronousClearComplete)
                {
                    if (currentLive.Length != liveRows.Length)
                    { error = "the registered WGO list changed before the synchronous clear"; return false; }
                    for (int i = 0; i < currentLive.Length; i++)
                        if (!ReferenceEquals(currentLive[i], liveRows[i]) || currentLive[i] == null ||
                            !liveIdsByInstance.TryGetValue(currentLive[i].GetInstanceID(), out long expectedId) ||
                            currentLive[i].unique_id != expectedId)
                        { error = "the registered WGO list changed before the synchronous clear"; return false; }
                }
                else if (!MatchesExpectedLiveRows(currentLive))
                {
                    error = "the synchronous clear did not leave exactly the admitted registered survivors";
                    return false;
                }

                var canonical = new HashSet<long>(replacementIds.Where(value => value > 0L));
                canonical.UnionWith(savedPositiveIds);
                for (int i = 0; i < currentLive.Length; i++)
                {
                    WorldGameObject row = currentLive[i];
                    if (row == null) continue;
                    if (canonical.Contains(row.unique_id) &&
                        !(immediateClearPending && !synchronousClearComplete &&
                            rootInstanceIds.Contains(row.GetInstanceID()) &&
                            row.GetComponent<PlayerComponent>() == null))
                    { error = "canonical WGO ID still belongs to a native object at scene registration"; return false; }
                    if (survivorIds.Contains(row.unique_id) && savedPositiveIds.Contains(row.unique_id))
                    { error = "saved WGO ID collides with a player proxy survivor"; return false; }
                }
                if (!isScopeCurrent())
                { error = "the online session or campaign scope changed during the restore"; return false; }
                if (!TryReadNativeIterator(out currentIterator) || currentIterator != nativeIterator)
                { error = "the native unique-ID iterator changed after the survivor check"; return false; }
                if (save.unique_id_iterator != saveIterator)
                { error = "the campaign save's unique-ID iterator changed after the survivor check"; return false; }
                if (!reservations.IsCurrent(map, save))
                { error = "the native map's reservation rows changed after the survivor check"; return false; }
                if (!ReferenceEquals(WorldMap.objs, liveObjects))
                { error = "the native registered-WGO list was replaced after the survivor check"; return false; }
                if (!MatchesExpectedLiveRows(liveObjects.ToArray()))
                { error = "the registered WGO list changed after the synchronous clear"; return false; }
                if (!IsCurrentRootState())
                { error = "the world-root survivor set changed after the synchronous clear"; return false; }
                error = string.Empty;
                return true;
            }
            catch (Exception) { error = "native restore identity currentness could not be proved"; return false; }
        }

        internal bool ValidateBeforeFirstClearMutation(out string error)
        {
            if (firstClearMutationStarted)
            { error = string.Empty; return true; }
            return IsPreClearCurrent(out error);
        }

        internal void MarkFirstClearMutationStarted() => firstClearMutationStarted = true;

        internal bool TryBeginSpawnerInstall(object target, int x, int y,
            ref MobSpawner.SerializableSpawner data, out int sourceIndex, out string error)
        {
            sourceIndex = -1;
            error = "native spawner target does not match an admitted first-coordinate row";
            return isScopeCurrent() && spawnerAssociation.TryBegin(target, x, y,
                ref data, out sourceIndex, out error);
        }

        internal bool CompleteSpawnerInstall(object target, int x, int y,
            MobSpawner.SerializableSpawner data, Func<long[], bool> targetCurrent,
            out string error)
        {
            error = "native spawner install lost its exact target or selected row";
            if (!isScopeCurrent()) return false;
            return spawnerAssociation.Complete(target, x, y, data, targetCurrent,
                out error);
        }

        internal bool HasIncompleteSpawnerInstall => spawnerAssociation.IsPending;

        internal bool TryBeginInFlightRegistration(WorldGameObject target, out string error)
        {
            error = "native WGO registration is not the exact in-flight restore target";
            try
            {
                if (target == null || activeRestoreTarget == null || registrationPending ||
                    !ReferenceEquals(target, activeRestoreTarget) ||
                    target.unique_id != activeRestoreId ||
                    activeRestoreIndex != cursor.ConsumedRowCount - 1 ||
                    !isScopeCurrent() || !ReferenceEquals(WorldMap.objs, liveObjects) ||
                    completedRestoreTargets.Contains(target.GetInstanceID()) ||
                    registeredRestoreInstances.Contains(target.GetInstanceID()) ||
                    !(WorldMapIdsField?.GetValue(null) is HashSet<long> nativeIds) ||
                    liveObjects.Count != ExpectedNativeObjectCount() || target.obj_def == null)
                    return false;
                bool alreadyPresent = liveIdsByInstance.TryGetValue(
                    target.GetInstanceID(), out long existingId);
                if (alreadyPresent)
                {
                    if (existingId != activeRestoreId) return false;
                }
                int existingIndex = -1;
                bool exactListMember = alreadyPresent &&
                    liveIndexesByInstance.TryGetValue(target.GetInstanceID(), out existingIndex) &&
                    existingIndex >= 0 && existingIndex < liveObjects.Count &&
                    ReferenceEquals(liveObjects[existingIndex], target);
                if (!CanBeginInFlightRegistration(
                        ReferenceEquals(target, activeRestoreTarget), isScopeCurrent(),
                        registrationPending, target.obj_def != null, alreadyPresent,
                        alreadyPresent && rootPlayerInstanceIds.Contains(target.GetInstanceID()) &&
                            existingId == activeRestoreId,
                        exactListMember, nativeIds.Contains(activeRestoreId),
                        target.unique_id == activeRestoreId)) return false;
                registrationExistingIndex = alreadyPresent ? existingIndex : -1;
                registrationAlreadyPresent = alreadyPresent;
                registrationListCountBefore = liveObjects.Count;
                registrationPending = true;
                error = string.Empty;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool CompleteInFlightRegistration(WorldGameObject target, out string error)
        {
            error = "native WGO registration did not append its exact in-flight target";
            try
            {
                if (!registrationPending || target == null ||
                    !ReferenceEquals(WorldMap.objs, liveObjects) ||
                    !(WorldMapIdsField?.GetValue(null) is HashSet<long> nativeIds) ||
                    completedRestoreTargets.Contains(target.GetInstanceID()))
                {
                    registrationPending = false;
                    return false;
                }
                bool exactTarget = ReferenceEquals(target, activeRestoreTarget) &&
                    target.unique_id == activeRestoreId;
                bool exactListMember = registrationAlreadyPresent &&
                    registrationExistingIndex >= 0 &&
                    registrationExistingIndex < liveObjects.Count &&
                    ReferenceEquals(liveObjects[registrationExistingIndex], target) &&
                    liveIdsByInstance.TryGetValue(target.GetInstanceID(), out long expectedId) &&
                    expectedId == activeRestoreId && rootPlayerInstanceIds.Contains(target.GetInstanceID());
                bool exactLastAppend = liveObjects.Count > 0 &&
                    ReferenceEquals(liveObjects[liveObjects.Count - 1], target);
                if (!CanCompleteInFlightRegistration(exactTarget, isScopeCurrent(),
                        registrationAlreadyPresent, exactListMember,
                        nativeIds.Contains(activeRestoreId), registrationListCountBefore,
                        liveObjects.Count, exactLastAppend))
                {
                    registrationPending = false;
                    return false;
                }
                if (registrationAlreadyPresent)
                {
                    // Native OnAdd already had this exact player survivor; its
                    // HashSet fast path is valid only while list membership stays exact.
                }
                else
                {
                    if (registeredRestoreInstances.Contains(target.GetInstanceID()) ||
                        registeredRestoreIds.Contains(activeRestoreId))
                    {
                        registrationPending = false;
                        return false;
                    }
                    registeredRestoreInstances.Add(target.GetInstanceID());
                    registeredRestoreIds.Add(activeRestoreId);
                }
                completedRestoreTargets.Add(target.GetInstanceID());
                registrationPending = false;
                registrationAlreadyPresent = false;
                registrationExistingIndex = -1;
                error = string.Empty;
                return true;
            }
            catch (Exception) { registrationPending = false; return false; }
        }

        internal bool HasIncompleteRegistration => registrationPending;

        internal static bool CanBeginInFlightRegistration(bool exactTarget,
            bool currentScope, bool pending, bool hasObjectDefinition,
            bool alreadyRegistered, bool exactPlayerSurvivor, bool exactListMember,
            bool nativeIdPresent, bool targetIdMatches)
        {
            if (!exactTarget || !currentScope || pending || !hasObjectDefinition ||
                !targetIdMatches) return false;
            return alreadyRegistered
                ? exactPlayerSurvivor && exactListMember && nativeIdPresent
                : !nativeIdPresent;
        }

        internal static bool CanCompleteInFlightRegistration(bool exactTarget,
            bool currentScope, bool alreadyRegistered, bool exactListMember,
            bool nativeIdPresent, int beforeCount, int afterCount, bool exactLastAppend)
        {
            if (!exactTarget || !currentScope || !nativeIdPresent) return false;
            return alreadyRegistered
                ? exactListMember && beforeCount == afterCount
                : beforeCount < int.MaxValue && afterCount == beforeCount + 1 && exactLastAppend;
        }

        private int ExpectedNativeObjectCount() =>
            (synchronousClearComplete ? expectedLiveSurvivorInstances.Count : liveIdsByInstance.Count) +
            registeredRestoreInstances.Count;

        private bool IsWgoInstallCurrent(int index, SerializableWGO value)
        {
            try
            {
                if (index < 0 || index >= sourceRows.Length || !isScopeCurrent() ||
                    !ReferenceEquals(WgosField?.GetValue(map), sourceList) ||
                    !ReferenceEquals(WorldMap.objs, liveObjects)) return false;
                // The first install re-proves the whole accepted census after
                // clear. Later installs validate the exact source row at its
                // consumption boundary; their detached item graphs cannot be
                // changed through callbacks that still hold future source rows.
                bool firstInstall = !firstInstallReservationsValidated;
                if (firstInstall)
                {
                    if (!IsPreClearCurrent(out _)) return false;
                }
                if (!reservations.IsWgoCurrent(index, value)) return false;
                long installedId = replacementIds[index] > 0L ? replacementIds[index] : value.unique_id;
                if (replacementIds[index] > 0L && !IsInstallIdAvailable(installedId)) return false;
                if (!isScopeCurrent()) return false;
                if (firstInstall && (!reservations.IsCurrent(map, save) ||
                        !ReferenceEquals(WorldMap.objs, liveObjects) ||
                        !MatchesExpectedLiveRows(liveObjects.ToArray()) || !IsCurrentRootState()))
                    return false;
                firstInstallReservationsValidated = true;
                return ReferenceEquals(WgosField?.GetValue(map), sourceList) &&
                    reservations.IsWgoCurrent(index, value) &&
                    (replacementIds[index] <= 0L || IsInstallIdAvailable(installedId));
            }
            catch (Exception) { return false; }
        }

        private bool IsInstallIdAvailable(long id)
        {
            if (id <= 0L) return true;
            if (!(WorldMapIdsField?.GetValue(null) is HashSet<long> registeredIds)) return false;
            if (registeredIds.Contains(id)) return false;
            int expectedNativeCount = (synchronousClearComplete
                ? expectedLiveSurvivorInstances.Count : liveIdsByInstance.Count) +
                registeredRestoreInstances.Count;
            if (liveObjects.Count != expectedNativeCount) return false;
            if (registeredRestoreIds.Contains(id)) return false;

            // Check exact pinned survivors by reference without rescanning all
            // newly restored rows. The per-object OnAdd hooks account for each
            // allowed append to WorldMap's native list.
            if (synchronousClearComplete)
            {
                foreach (int instanceId in expectedLiveSurvivorInstances)
                {
                    if (!liveObjectsByInstance.TryGetValue(instanceId, out WorldGameObject survivor) ||
                        survivor == null || survivor.GetInstanceID() != instanceId ||
                        !liveIdsByInstance.TryGetValue(instanceId, out long expectedId) ||
                        survivor.unique_id != expectedId || survivor.unique_id == id) return false;
                }
            }
            foreach (int instanceId in rootPlayerInstanceIds)
            {
                if (!rootObjectsByInstance.TryGetValue(instanceId, out WorldGameObject rootObject) ||
                    rootObject == null || rootObject.GetInstanceID() != instanceId ||
                    !rootUniqueIdsByInstance.TryGetValue(instanceId, out long expectedRootId) ||
                    rootObject.unique_id != expectedRootId || rootObject.unique_id == id) return false;
            }
            if (!synchronousClearComplete)
            {
                foreach (int instanceId in rootOnlyInstanceIds)
                {
                    if (!rootObjectsByInstance.TryGetValue(instanceId, out WorldGameObject rootOnly) ||
                        rootOnly == null || rootOnly.GetInstanceID() != instanceId ||
                        !rootUniqueIdsByInstance.TryGetValue(instanceId, out long expectedRootId) ||
                        rootOnly.unique_id != expectedRootId || rootOnly.unique_id == id) return false;
                }
            }
            return true;
        }

        internal static bool IsCanonicalIdAvailable(long id,
            IEnumerable<long> registeredIds, IEnumerable<long> survivingIds)
        {
            if (id <= 0L || registeredIds == null || survivingIds == null) return false;
            foreach (long registeredId in registeredIds)
                if (registeredId == id) return false;
            foreach (long survivingId in survivingIds)
                if (survivingId == id) return false;
            return true;
        }

        internal static bool IsExpectedLiveIdentitySet(int[] currentInstances,
            long[] currentUniqueIds, int[] expectedInstances, long[] expectedUniqueIds)
        {
            if (currentInstances == null || currentUniqueIds == null ||
                expectedInstances == null || expectedUniqueIds == null ||
                currentInstances.Length != currentUniqueIds.Length ||
                expectedInstances.Length != expectedUniqueIds.Length ||
                currentInstances.Length != expectedInstances.Length) return false;
            var expected = new Dictionary<int, long>();
            for (int i = 0; i < expectedInstances.Length; i++)
                if (expected.ContainsKey(expectedInstances[i])) return false;
                else expected.Add(expectedInstances[i], expectedUniqueIds[i]);
            var seen = new HashSet<int>();
            for (int i = 0; i < currentInstances.Length; i++)
            {
                if (!seen.Add(currentInstances[i]) ||
                    !expected.TryGetValue(currentInstances[i], out long expectedId) ||
                    currentUniqueIds[i] != expectedId) return false;
            }
            return seen.Count == expected.Count;
        }

        internal static bool IsExpectedRootIdentitySet(int[] currentInstances,
            long[] currentUniqueIds, int[] expectedInstances, long[] expectedUniqueIds) =>
            IsExpectedLiveIdentitySet(currentInstances, currentUniqueIds,
                expectedInstances, expectedUniqueIds);

        private bool IsCurrentLiveState()
            => IsCurrentRootState() && MatchesExpectedLiveRows(liveObjects.ToArray());

        private bool IsCurrentRootState()
        {
            WorldGameObject[] rootRows = worldRoot?.GetComponentsInChildren<WorldGameObject>(true);
            if (rootRows == null || rootRows.Length >
                (synchronousClearComplete ? MaximumLiveSurvivors : CampaignMapStateBoundary.MaxWgos)) return false;
            HashSet<int> expectedRoots = synchronousClearComplete ? rootPlayerInstanceIds : rootInstanceIds;
            var rootIds = new HashSet<int>();
            var currentInstances = new int[rootRows.Length];
            var currentUniqueIds = new long[rootRows.Length];
            for (int i = 0; i < rootRows.Length; i++)
            {
                WorldGameObject row = rootRows[i];
                if (row == null || !rootIds.Add(row.GetInstanceID()) ||
                    !expectedRoots.Contains(row.GetInstanceID()) ||
                    !rootObjectsByInstance.TryGetValue(row.GetInstanceID(), out WorldGameObject expectedObject) ||
                    !ReferenceEquals(expectedObject, row) ||
                    !rootUniqueIdsByInstance.TryGetValue(row.GetInstanceID(), out long expectedId) ||
                    row.unique_id != expectedId) return false;
                currentInstances[i] = row.GetInstanceID();
                currentUniqueIds[i] = row.unique_id;
            }
            int[] expectedInstanceArray = expectedRoots.ToArray();
            var expectedUniqueIds = new long[expectedInstanceArray.Length];
            for (int i = 0; i < expectedInstanceArray.Length; i++)
                if (!rootUniqueIdsByInstance.TryGetValue(expectedInstanceArray[i], out expectedUniqueIds[i]))
                    return false;
            return IsExpectedRootIdentitySet(currentInstances, currentUniqueIds,
                expectedInstanceArray, expectedUniqueIds);
        }

        private bool MatchesExpectedLiveRows(WorldGameObject[] current)
        {
            if (current == null) return false;
            var currentInstances = new int[current.Length];
            var currentIds = new long[current.Length];
            for (int i = 0; i < current.Length; i++)
            {
                WorldGameObject row = current[i];
                if (row == null) return false;
                int instanceId = row.GetInstanceID();
                if (!liveObjectsByInstance.TryGetValue(instanceId, out WorldGameObject expectedObject) ||
                    !ReferenceEquals(expectedObject, row)) return false;
                currentInstances[i] = instanceId;
                currentIds[i] = row.unique_id;
            }
            IEnumerable<int> expectedKeys = synchronousClearComplete
                ? expectedLiveSurvivorInstances : liveIdsByInstance.Keys;
            int[] expectedInstances = expectedKeys.ToArray();
            long[] expectedIds = new long[expectedInstances.Length];
            for (int i = 0; i < expectedInstances.Length; i++)
                if (!liveIdsByInstance.TryGetValue(expectedInstances[i], out expectedIds[i])) return false;
            return IsExpectedLiveIdentitySet(currentInstances, currentIds,
                expectedInstances, expectedIds);
        }

        internal bool TryRewriteNext(List<SerializableWGO> currentList,
            ref SerializableWGO value, WorldGameObject restoreTarget, out string error)
        {
            error = "native restore row is already active or its owner changed";
            // Check reentry before touching the in-flight parent. Native prefab
            // activation can synchronously enter this prefix while an outer
            // cursor currentness callback is still running.
            if (cursor.IsActive || activeRestoreIndex >= 0 || activeRestoreTarget != null ||
                registrationPending || spawnerAssociation.IsPending) return false;
            int index = cursor.ConsumedRowCount;
            SerializableWGO expectedRow = index >= 0 && index < sourceRows.Length
                ? sourceRows[index] : default(SerializableWGO);
            if (restoreTarget == null || index < 0 || index >= sourceRows.Length ||
                completedRestoreTargets.Contains(restoreTarget.GetInstanceID()) ||
                registeredRestoreInstances.Contains(restoreTarget.GetInstanceID()))
            { error = "native restore target is already part of the admitted scene"; return false; }
            if (liveIdsByInstance.TryGetValue(restoreTarget.GetInstanceID(), out long existingId))
            {
                long expectedId = replacementIds[index] > 0L
                    ? replacementIds[index] : expectedRow.unique_id;
                if (!rootPlayerInstanceIds.Contains(restoreTarget.GetInstanceID()) ||
                    existingId != expectedId || restoreTarget.unique_id != existingId)
                { error = "native restore target is not the exact admitted player survivor"; return false; }
            }
            if (!cursor.TryRewriteNext(currentList, ref value,
                    () => IsWgoInstallCurrent(index, expectedRow), out error)) return false;
            activeRestoreTarget = restoreTarget;
            activeRestoreId = value.unique_id;
            activeRestoreIndex = index;
            activeRestoreValue = value;
            return true;
        }

        internal bool TryRewriteNext(ref SerializableWGO value, WorldGameObject restoreTarget,
            out string error) => TryRewriteNext(sourceList, ref value, restoreTarget, out error);

        internal bool EndRestoreCall(out string error)
        {
            error = string.Empty;
            bool current = true;
            if (activeRestoreIndex >= 0)
            {
                current = activeRestoreIndex < sourceRows.Length &&
                    reservations.IsWgoCurrent(activeRestoreIndex, sourceRows[activeRestoreIndex]) &&
                    reservations.IsInstallWgoCurrent(activeRestoreIndex, activeRestoreValue) &&
                    activeRestoreTarget != null && activeRestoreTarget.unique_id == activeRestoreId &&
                    completedRestoreTargetWitnesses.TryRecord(activeRestoreTarget, activeRestoreId) &&
                    isScopeCurrent();
                if (current) completedRestoreTargets.Add(activeRestoreTarget.GetInstanceID());
                else error = "native WGO source, installed identity, or detached reservation changed during installation";
            }
            registrationPending = false;
            registrationAlreadyPresent = false;
            registrationExistingIndex = -1;
            activeRestoreTarget = null;
            activeRestoreId = 0L;
            activeRestoreIndex = -1;
            activeRestoreValue = default(SerializableWGO);
            cursor.EndRestoreCall();
            return current;
        }

        internal bool IsRestoreCompleteCurrent(out string error)
        {
            error = "native restore input snapshot is obsolete or incomplete";
            try
            {
                if (cursor.IsActive || activeRestoreIndex >= 0 || activeRestoreTarget != null ||
                    registrationPending || spawnerAssociation.IsPending ||
                    cursor.ConsumedRowCount != sourceRows.Length || !isScopeCurrent() ||
                    !ReferenceEquals(WgosField?.GetValue(map), sourceList) ||
                    !ReferenceEquals(SpawnersField?.GetValue(map), reservations.SpawnerList) ||
                    !reservations.IsCurrent(map, save) ||
                    !reservations.AreAllInstallWgosCurrent() ||
                    !completedRestoreTargetWitnesses.AreCurrent(sourceRows.Length) ||
                    !spawnerAssociation.AreCompletedTargetsCurrent() ||
                    !isScopeCurrent()) return false;
                error = string.Empty;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal void EndRestoreCall() => EndRestoreCall(out _);

        internal void MarkSynchronousClearComplete()
        {
            synchronousClearComplete = true;
            if (IsCurrentLiveState()) return;
            string detail = DescribeLiveSurvivorMismatch();
            synchronousClearComplete = false;
            throw new InvalidOperationException(
                "synchronous scene clear did not preserve the exact admitted survivor set: " + detail);
        }

        private string DescribeLiveSurvivorMismatch()
        {
            try
            {
                WorldGameObject[] rootRows = worldRoot?.GetComponentsInChildren<WorldGameObject>(true);
                WorldGameObject[] liveRowsNow = liveObjects?.ToArray();
                return "the world root holds " + (rootRows?.Length ?? -1) +
                    " object(s) for " + rootPlayerInstanceIds.Count +
                    " admitted player survivor(s); the registered list holds " +
                    (liveRowsNow?.Length ?? -1) + " row(s) for " +
                    expectedLiveSurvivorInstances.Count + " admitted survivor row(s)";
            }
            catch (Exception)
            {
                return "the current scene survivor state could not be read";
            }
        }

        private static bool TryAssignCanonicalIds(SerializableWGO[] rows,
            HashSet<long> occupied, long minimum, long maximum,
            out long[] assigned, out string error)
        {
            assigned = new long[rows.Length];
            error = string.Empty;
            if (minimum <= 0L || maximum < minimum || maximum > MaximumExactlyRepresentableInteger)
            { error = "canonical WGO ID range is invalid"; return false; }
            var groups = new Dictionary<WorldObjectAssetIdentity, List<int>>();
            for (int i = 0; i < rows.Length; i++)
            {
                SerializableWGO row = rows[i];
                if (row.unique_id != -1L || string.Equals(row.obj_id, "0", StringComparison.Ordinal)) continue;
                if (string.IsNullOrEmpty(row.obj_id) ||
                    !WorldObjectAssetIdentity.TryCreate(row.obj_id, row.custom_tag,
                        row.position, out var identity))
                { error = "legacy WGO identity is absent or non-finite"; return false; }
                if (!groups.TryGetValue(identity, out List<int> indices))
                    groups.Add(identity, indices = new List<int>());
                indices.Add(i);
            }

            var pending = new List<CanonicalEntry>();
            foreach (var pair in groups)
            {
                List<int> indices = pair.Value;
                indices.Sort((left, right) => CompareDuplicateRows(rows[left], left, rows[right], right));
                for (int rank = 0; rank < indices.Count; rank++)
                    pending.Add(new CanonicalEntry(indices[rank], pair.Key, rank, indices.Count));
            }
            pending.Sort(CanonicalEntry.Compare);
            ulong capacity = (ulong)(maximum - minimum) + 1UL;
            if ((ulong)pending.Count > capacity)
            { error = "native map exceeds the canonical WGO ID range"; return false; }
            var idsUsed = new HashSet<long>(occupied);
            foreach (CanonicalEntry entry in pending)
            {
                ulong hash = StableHash(entry.Identity, entry.Rank, entry.GroupCount);
                long candidate = minimum + (long)(hash % capacity);
                long first = candidate;
                while (idsUsed.Contains(candidate))
                {
                    candidate = candidate == maximum ? minimum : candidate + 1L;
                    if (candidate == first)
                    { error = "canonical WGO ID range is exhausted"; return false; }
                }
                assigned[entry.SourceIndex] = candidate;
                idsUsed.Add(candidate);
            }
            return true;
        }

        internal static bool TryBuildCanonicalIds(SerializableWGO[] rows,
            IEnumerable<long> reservedIds, out long[] assigned, out string error)
            => TryBuildCanonicalIds(rows, reservedIds, CanonicalIdMinimum,
                CanonicalIdMaximum, out assigned, out error);

        internal static bool TryBuildCanonicalIds(SerializableWGO[] rows,
            IEnumerable<long> reservedIds, long minimum, long maximum,
            out long[] assigned, out string error)
        {
            var occupied = new HashSet<long>();
            if (reservedIds != null)
                foreach (long id in reservedIds) AddPositive(occupied, id);
            return TryAssignCanonicalIds(rows ?? Array.Empty<SerializableWGO>(),
                occupied, minimum, maximum, out assigned, out error);
        }

        internal static bool TryValidateLiveIdCollisions(IEnumerable<long> canonicalIds,
            IEnumerable<long> savedPositiveIds, IEnumerable<long> liveSurvivorIds,
            IEnumerable<long> replaceableLiveIds, bool immediateClearPending,
            out string error)
        {
            error = string.Empty;
            var survivors = new HashSet<long>();
            if (liveSurvivorIds != null)
                foreach (long id in liveSurvivorIds) AddPositive(survivors, id);
            var replaceable = new HashSet<long>();
            if (replaceableLiveIds != null)
                foreach (long id in replaceableLiveIds) AddPositive(replaceable, id);
            if (savedPositiveIds != null)
                foreach (long id in savedPositiveIds)
                {
                    if (id <= 0L) continue;
                    if (survivors.Contains(id))
                    { error = "a saved WGO ID collides with a live scene survivor"; return false; }
                    if (!immediateClearPending && replaceable.Contains(id))
                    { error = "a saved WGO ID overlaps a delayed native scene teardown"; return false; }
                }
            if (canonicalIds != null)
                foreach (long id in canonicalIds)
                {
                    if (id <= 0L) continue;
                    if (survivors.Contains(id))
                    { error = "a canonical WGO ID collides with a local scene survivor"; return false; }
                    if (!immediateClearPending && replaceable.Contains(id))
                    { error = "a canonical WGO ID overlaps a delayed native scene teardown"; return false; }
                }
            return true;
        }

        internal static bool TryCreateCursorForAdmittedRows(
            List<SerializableWGO> sourceList, IEnumerable<long> reservedIds,
            out CampaignMapRestoreIdentityCursor cursor, out string error)
        {
            cursor = null;
            error = "native restore rows are missing";
            if (sourceList == null) return false;
            SerializableWGO[] rows = sourceList.ToArray();
            if (!TryBuildCanonicalIds(rows, reservedIds, out long[] ids, out error)) return false;
            if (!TryCreateDetachedInstallRows(rows, ids, out SerializableWGO[] installs,
                    out _, out error)) return false;
            cursor = new CampaignMapRestoreIdentityCursor(sourceList, rows, ids, installs);
            return true;
        }

        internal static bool TryCreateReservationSnapshotForTests(SerializableGameMap target,
            GameSave targetSave, out ReservationSnapshot snapshot, out string error)
        {
            snapshot = null;
            if (!CampaignMapStateBoundary.TryCaptureRestoreLists(target, out var wgos,
                    out var spawners, out error)) return false;
            return ReservationSnapshot.TryCreate(target, targetSave, wgos, spawners,
                wgos.ToArray(), out snapshot, out error);
        }

        internal sealed class ReservationSnapshot
        {
            private readonly SerializableGameMap map;
            private readonly GameSave save;
            private readonly List<SerializableWGO> wgoList;
            private readonly SerializableWGO[] wgoRows;
            private readonly WgoReservationEvidence[] wgoReservations;
            private readonly List<MobSpawner.SerializableSpawner> spawnerList;
            private readonly MobSpawner.SerializableSpawner[] spawnerRows;
            private readonly SpawnerReservationEvidence[] spawnerReservations;
            private readonly SavedWorkersList workerOwner;
            private readonly List<Worker> workerList;
            private readonly Worker[] workerRows;
            private readonly WorkerReservationEvidence[] workerReservations;
            private SerializableWGO[] installRows;
            private WgoReservationEvidence[] installReservations;

            private ReservationSnapshot(SerializableGameMap map, GameSave save,
                List<SerializableWGO> wgoList, SerializableWGO[] wgoRows,
                WgoReservationEvidence[] wgoReservations,
                List<MobSpawner.SerializableSpawner> spawnerList,
                MobSpawner.SerializableSpawner[] spawnerRows,
                SpawnerReservationEvidence[] spawnerReservations,
                SavedWorkersList workerOwner, List<Worker> workerList,
                Worker[] workerRows, WorkerReservationEvidence[] workerReservations)
            {
                this.map = map;
                this.save = save;
                this.wgoList = wgoList;
                this.wgoRows = wgoRows;
                this.wgoReservations = wgoReservations;
                this.spawnerList = spawnerList;
                this.spawnerRows = spawnerRows;
                this.spawnerReservations = spawnerReservations;
                this.workerOwner = workerOwner;
                this.workerList = workerList;
                this.workerRows = workerRows;
                this.workerReservations = workerReservations;
            }

            internal List<MobSpawner.SerializableSpawner> SpawnerList => spawnerList;
            internal MobSpawner.SerializableSpawner[] SpawnerRows => spawnerRows;

            internal bool TryPrepareInstallRows(long[] replacementIds, out string error)
            {
                if (installRows != null || replacementIds == null ||
                    replacementIds.Length != wgoRows.Length)
                { error = "native detached restore rows are already prepared or misaligned"; return false; }
                if (!TryCreateDetachedInstallRows(wgoRows, replacementIds,
                        out SerializableWGO[] rows, out WgoReservationEvidence[] evidence,
                        out error)) return false;
                installRows = rows;
                installReservations = evidence;
                error = string.Empty;
                return true;
            }

            internal bool TryPrepareInstallRowsForTests(long[] replacementIds,
                out SerializableWGO[] rows, out string error)
            {
                rows = null;
                if (!TryPrepareInstallRows(replacementIds, out error)) return false;
                rows = installRows;
                return true;
            }

            internal SerializableWGO[] InstallRows => installRows;

            internal bool IsInstallWgoCurrent(int index, SerializableWGO row) =>
                installReservations != null && index >= 0 && index < installReservations.Length &&
                installReservations[index].IsCurrent(row);

            internal bool AreAllInstallWgosCurrent()
            {
                if (installRows == null || installReservations == null ||
                    installRows.Length != wgoRows.Length || installReservations.Length != wgoRows.Length)
                    return false;
                for (int i = 0; i < installRows.Length; i++)
                    if (!installReservations[i].IsCurrent(installRows[i])) return false;
                return true;
            }

            internal bool IsSpawnerRowCurrent(int index, MobSpawner.SerializableSpawner row) =>
                index >= 0 && index < spawnerRows.Length &&
                ReferenceEquals(SpawnersField?.GetValue(map), spawnerList) &&
                spawnerList.Count == spawnerRows.Length &&
                spawnerReservations[index].IsCurrent(spawnerRows[index]) &&
                spawnerReservations[index].IsCurrent(spawnerList[index]) &&
                spawnerReservations[index].IsCurrent(row);

            internal bool IsSpawnerInstallRowCurrent(int index,
                MobSpawner.SerializableSpawner row) =>
                index >= 0 && index < spawnerRows.Length &&
                spawnerReservations[index].Matches(row);

            internal static bool TryCreate(SerializableGameMap map, GameSave save,
                List<SerializableWGO> wgoList,
                List<MobSpawner.SerializableSpawner> spawnerList,
                SerializableWGO[] wgoRows, out ReservationSnapshot snapshot,
                out string error)
            {
                snapshot = null;
                error = "native reservation witness is incomplete";
                try
                {
                    if (map == null || save == null || wgoList == null || spawnerList == null ||
                        wgoRows == null || wgoList.Count != wgoRows.Length ||
                        !ReferenceEquals(WgosField?.GetValue(map), wgoList) ||
                        !ReferenceEquals(SpawnersField?.GetValue(map), spawnerList) ||
                        WorkersField == null || WorkerWgoIdField == null) return false;

                    var wgoReservations = new WgoReservationEvidence[wgoRows.Length];
                    for (int i = 0; i < wgoRows.Length; i++)
                    {
                        if (!wgoRows[i].Equals(wgoList[i]) ||
                            !WgoReservationEvidence.TryCreate(wgoRows[i],
                                out wgoReservations[i]))
                        { error = "native WGO reservation witness changed during capture"; return false; }
                    }

                    MobSpawner.SerializableSpawner[] spawnerRows = spawnerList.ToArray();
                    var spawnerReservations = new SpawnerReservationEvidence[spawnerRows.Length];
                    for (int i = 0; i < spawnerRows.Length; i++)
                    {
                        if (!SpawnerReservationEvidence.TryCreate(spawnerRows[i],
                                out spawnerReservations[i]))
                        { error = "native spawner reservation witness exceeds its bound"; return false; }
                    }

                    SavedWorkersList workerOwner = save.workers;
                    List<Worker> workerList = workerOwner == null ? null :
                        WorkersField.GetValue(workerOwner) as List<Worker>;
                    if (workerOwner != null && (workerList == null || workerList.Count > 65536))
                    { error = "native saved-worker reservation witness is missing or oversized"; return false; }
                    Worker[] workerRows = workerList?.ToArray() ?? Array.Empty<Worker>();
                    var workerReservations = new WorkerReservationEvidence[workerRows.Length];
                    for (int i = 0; i < workerRows.Length; i++)
                    {
                        if (!WorkerReservationEvidence.TryCreate(workerRows[i],
                                out workerReservations[i]))
                        { error = "native saved-worker reservation witness contains a null or unreadable row"; return false; }
                    }

                    snapshot = new ReservationSnapshot(map, save, wgoList, wgoRows,
                        wgoReservations, spawnerList, spawnerRows, spawnerReservations,
                        workerOwner, workerList, workerRows, workerReservations);
                    if (!snapshot.IsCurrent(map, save))
                    { snapshot = null; error = "native reservation witness changed during capture"; return false; }
                    error = string.Empty;
                    return true;
                }
                catch (Exception)
                {
                    snapshot = null;
                    error = "native reservation witness could not be captured";
                    return false;
                }
            }

            internal bool IsCurrent(SerializableGameMap currentMap, GameSave currentSave)
            {
                try
                {
                    if (!ReferenceEquals(currentMap, map) || !ReferenceEquals(currentSave, save) ||
                        !ReferenceEquals(WgosField?.GetValue(map), wgoList) ||
                        !ReferenceEquals(SpawnersField?.GetValue(map), spawnerList) ||
                        !ReferenceEquals(save.workers, workerOwner) ||
                        !ReferenceEquals(workerOwner == null ? null : WorkersField?.GetValue(workerOwner), workerList) ||
                        wgoList.Count != wgoRows.Length || spawnerList.Count != spawnerRows.Length ||
                        workerRows.Length != (workerList?.Count ?? 0)) return false;
                    for (int i = 0; i < wgoRows.Length; i++)
                        if (!wgoRows[i].Equals(wgoList[i]) ||
                            !wgoReservations[i].IsCurrent(wgoList[i])) return false;
                    for (int i = 0; i < spawnerRows.Length; i++)
                        if (!spawnerReservations[i].IsCurrent(spawnerList[i])) return false;
                    for (int i = 0; i < workerRows.Length; i++)
                        if (!ReferenceEquals(workerRows[i], workerList[i]) ||
                            !workerReservations[i].IsCurrent(workerList[i])) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool AreWorkersCurrent()
            {
                try
                {
                    if (!ReferenceEquals(save.workers, workerOwner) ||
                        !ReferenceEquals(workerOwner == null ? null : WorkersField?.GetValue(workerOwner),
                            workerList) || workerRows.Length != (workerList?.Count ?? 0)) return false;
                    for (int i = 0; i < workerRows.Length; i++)
                        if (!ReferenceEquals(workerRows[i], workerList[i]) ||
                            !workerReservations[i].IsCurrent(workerList[i])) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsWgoCurrent(int index, SerializableWGO row) =>
                index >= 0 && index < wgoRows.Length && wgoRows[index].Equals(row) &&
                wgoReservations[index].IsCurrent(row);
        }

        internal sealed class SpawnerRestoreAssociation
        {
            private readonly MobSpawner.SerializableSpawner[] sourceRows;
            private readonly Func<int, MobSpawner.SerializableSpawner, bool> sourceCurrent;
            private readonly MobSpawner.SerializableSpawner[] installRows;
            private readonly bool[] sourceVerified;
            private readonly Dictionary<SpawnerCoordinate, int> firstRows =
                new Dictionary<SpawnerCoordinate, int>();
            private readonly List<Func<bool>> completedTargetChecks = new List<Func<bool>>();
            private object activeTarget;
            private int activeSourceIndex = -1;
            private int activeX;
            private int activeY;
            private MobSpawner.SerializableSpawner activeInstalledRow;

            private SpawnerRestoreAssociation(MobSpawner.SerializableSpawner[] sourceRows,
                Func<int, MobSpawner.SerializableSpawner, bool> sourceCurrent)
            {
                this.sourceRows = sourceRows;
                this.sourceCurrent = sourceCurrent;
                installRows = new MobSpawner.SerializableSpawner[sourceRows.Length];
                sourceVerified = new bool[sourceRows.Length];
                for (int i = 0; i < sourceRows.Length; i++)
                {
                    DungeonGenerator.IntVector2 coords = sourceRows[i].coords;
                    if (coords == null)
                        throw new InvalidOperationException("native spawner coordinates are absent");
                    var key = new SpawnerCoordinate(coords.x, coords.y);
                    if (!firstRows.ContainsKey(key)) firstRows.Add(key, i);
                    MobSpawner.SerializableSpawner install = sourceRows[i];
                    install.coords = new DungeonGenerator.IntVector2(coords.x, coords.y);
                    install.mobs = sourceRows[i].mobs == null
                        ? null : new List<long>(sourceRows[i].mobs);
                    installRows[i] = install;
                }
            }

            internal bool IsPending => activeTarget != null;

            internal static bool TryCreate(MobSpawner.SerializableSpawner[] rows,
                Func<int, MobSpawner.SerializableSpawner, bool> sourceCurrent,
                out SpawnerRestoreAssociation association, out string error)
            {
                association = null;
                error = "native spawner first-coordinate table is unavailable";
                if (rows == null || sourceCurrent == null) return false;
                try
                {
                    association = new SpawnerRestoreAssociation(rows, sourceCurrent);
                    error = string.Empty;
                    return true;
                }
                catch (Exception)
                {
                    association = null;
                    error = "native spawner coordinates could not be pinned";
                    return false;
                }
            }

            internal static bool TryCreateForTests(
                List<MobSpawner.SerializableSpawner> rows,
                out SpawnerRestoreAssociation association, out string error)
            {
                association = null;
                if (rows == null) { error = "source list is absent"; return false; }
                MobSpawner.SerializableSpawner[] expected = rows.ToArray();
                var evidence = new SpawnerReservationEvidence[expected.Length];
                for (int i = 0; i < expected.Length; i++)
                    if (!SpawnerReservationEvidence.TryCreate(expected[i], out evidence[i]))
                    { error = "source row is invalid"; return false; }
                return TryCreate(expected, (index, row) => index >= 0 && index < expected.Length &&
                    index < rows.Count && evidence[index].IsCurrent(rows[index]) &&
                    evidence[index].IsCurrent(row) && ReferenceEquals(rows[index].mobs, row.mobs),
                    out association, out error);
            }

            internal bool TryBegin(object target, int x, int y,
                ref MobSpawner.SerializableSpawner nativeRow, out int sourceIndex,
                out string error)
            {
                sourceIndex = -1;
                error = "native spawner call is not the admitted first row for its target coordinate";
                // Preserve an active parent call on every reentrant refusal.
                if (activeTarget != null || target == null || sourceCurrent == null ||
                    !firstRows.TryGetValue(new SpawnerCoordinate(x, y), out int index) ||
                    !IsExactSourceArgument(sourceRows[index], nativeRow) ||
                    (!sourceVerified[index] &&
                        (!sourceCurrent(index, sourceRows[index]) ||
                         !sourceCurrent(index, nativeRow)))) return false;

                // The native method retains data.mobs for delayed binding. Give
                // every receiver its own list so callbacks or later receivers
                // cannot alter an earlier receiver's admitted list.
                MobSpawner.SerializableSpawner installRow = installRows[index];
                installRow.coords = new DungeonGenerator.IntVector2(x, y);
                installRow.mobs = installRows[index].mobs == null
                    ? null : new List<long>(installRows[index].mobs);
                sourceVerified[index] = true;
                activeTarget = target;
                activeSourceIndex = index;
                activeX = x;
                activeY = y;
                activeInstalledRow = installRow;
                nativeRow = installRow;
                sourceIndex = index;
                error = string.Empty;
                return true;
            }

            internal bool Complete(object target, int x, int y,
                MobSpawner.SerializableSpawner installedRow, Func<long[], bool> targetCurrent,
                out string error)
            {
                error = "native spawner callback changed its exact admitted input or target";
                long[] expectedMobs = installedRow.mobs == null
                    ? null : installedRow.mobs.ToArray();
                if (activeTarget == null || !ReferenceEquals(activeTarget, target) ||
                    activeSourceIndex < 0 || x != activeX || y != activeY ||
                    !firstRows.TryGetValue(new SpawnerCoordinate(x, y), out int selectedIndex) ||
                    selectedIndex != activeSourceIndex || targetCurrent == null ||
                    !SameValue(installRows[activeSourceIndex], installedRow) ||
                    !ReferenceEquals(activeInstalledRow.mobs, installedRow.mobs) ||
                    !targetCurrent(expectedMobs) || !targetCurrent(expectedMobs)) return false;

                completedTargetChecks.Add(() => targetCurrent(expectedMobs));
                activeTarget = null;
                activeSourceIndex = -1;
                activeInstalledRow = default(MobSpawner.SerializableSpawner);
                error = string.Empty;
                return true;
            }

            internal bool AreCompletedTargetsCurrent()
            {
                if (activeTarget != null || activeSourceIndex >= 0) return false;
                for (int i = 0; i < completedTargetChecks.Count; i++)
                    if (completedTargetChecks[i] == null || !completedTargetChecks[i]()) return false;
                return true;
            }

            private static bool IsExactSourceArgument(
                MobSpawner.SerializableSpawner expected,
                MobSpawner.SerializableSpawner actual) =>
                SameHeader(expected, actual) && ReferenceEquals(expected.mobs, actual.mobs) &&
                ReferenceEquals(expected.coords, actual.coords) &&
                (expected.mobs == null ? 0 : expected.mobs.Count) ==
                    (actual.mobs == null ? 0 : actual.mobs.Count);

            private static bool SameHeader(MobSpawner.SerializableSpawner expected,
                MobSpawner.SerializableSpawner actual) =>
                expected.unique_id == actual.unique_id &&
                string.Equals(expected.custom_tag, actual.custom_tag, StringComparison.Ordinal) &&
                string.Equals(expected.spawner_id, actual.spawner_id, StringComparison.Ordinal) &&
                BitConverter.ToInt32(BitConverter.GetBytes(expected.chance_to_spawn), 0) ==
                    BitConverter.ToInt32(BitConverter.GetBytes(actual.chance_to_spawn), 0) &&
                expected.coords != null && actual.coords != null &&
                expected.coords.x == actual.coords.x && expected.coords.y == actual.coords.y;

            private static bool SameValue(MobSpawner.SerializableSpawner expected,
                MobSpawner.SerializableSpawner actual)
            {
                if (expected.unique_id != actual.unique_id ||
                    !string.Equals(expected.custom_tag, actual.custom_tag, StringComparison.Ordinal) ||
                    !string.Equals(expected.spawner_id, actual.spawner_id, StringComparison.Ordinal) ||
                    BitConverter.ToInt32(BitConverter.GetBytes(expected.chance_to_spawn), 0) !=
                        BitConverter.ToInt32(BitConverter.GetBytes(actual.chance_to_spawn), 0) ||
                    expected.coords == null || actual.coords == null ||
                    expected.coords.x != actual.coords.x || expected.coords.y != actual.coords.y)
                    return false;
                if (expected.mobs == null || actual.mobs == null)
                    return expected.mobs == null && actual.mobs == null;
                return expected.mobs.Count == actual.mobs.Count &&
                    expected.mobs.SequenceEqual(actual.mobs);
            }

            private readonly struct SpawnerCoordinate : IEquatable<SpawnerCoordinate>
            {
                private readonly int x;
                private readonly int y;
                internal SpawnerCoordinate(int x, int y) { this.x = x; this.y = y; }
                public bool Equals(SpawnerCoordinate other) => x == other.x && y == other.y;
                public override bool Equals(object obj) => obj is SpawnerCoordinate other && Equals(other);
                public override int GetHashCode() => unchecked((x * 397) ^ y);
            }
        }

        /// <summary>
        /// Retains completed native objects independently from their serialized
        /// map rows. Native callbacks after registration may change an object's
        /// ID without changing the record that supplied it.
        /// </summary>
        internal sealed class CompletedRestoreTargetWitnesses<TTarget> where TTarget : class
        {
            private readonly Func<TTarget, bool> isAlive;
            private readonly Func<TTarget, int> getInstanceId;
            private readonly Func<TTarget, long> getUniqueId;
            private readonly Dictionary<int, CompletedTargetWitness> witnesses =
                new Dictionary<int, CompletedTargetWitness>();

            internal CompletedRestoreTargetWitnesses(Func<TTarget, bool> isAlive,
                Func<TTarget, int> getInstanceId, Func<TTarget, long> getUniqueId)
            {
                this.isAlive = isAlive;
                this.getInstanceId = getInstanceId;
                this.getUniqueId = getUniqueId;
            }

            internal bool TryRecord(TTarget target, long expectedId)
            {
                if (ReferenceEquals(target, null) || isAlive == null || getInstanceId == null ||
                    getUniqueId == null || !isAlive(target) || getUniqueId(target) != expectedId)
                    return false;
                int instanceId = getInstanceId(target);
                if (witnesses.TryGetValue(instanceId, out CompletedTargetWitness existing))
                    return ReferenceEquals(existing.Target, target) &&
                        existing.ExpectedId == expectedId;
                witnesses.Add(instanceId, new CompletedTargetWitness(target, instanceId, expectedId));
                return true;
            }

            internal bool AreCurrent(int expectedCount)
            {
                if (expectedCount < 0 || witnesses.Count != expectedCount ||
                    isAlive == null || getInstanceId == null || getUniqueId == null) return false;
                foreach (KeyValuePair<int, CompletedTargetWitness> pair in witnesses)
                {
                    CompletedTargetWitness expected = pair.Value;
                    if (expected == null || expected.Target == null || !isAlive(expected.Target) ||
                        pair.Key != expected.InstanceId || getInstanceId(expected.Target) != pair.Key ||
                        getUniqueId(expected.Target) != expected.ExpectedId) return false;
                }
                return true;
            }

            private sealed class CompletedTargetWitness
            {
                internal readonly TTarget Target;
                internal readonly int InstanceId;
                internal readonly long ExpectedId;
                internal CompletedTargetWitness(TTarget target, int instanceId, long expectedId)
                { Target = target; InstanceId = instanceId; ExpectedId = expectedId; }
            }
        }

        private sealed class WgoReservationEvidence
        {
            private readonly long uniqueId;
            private readonly long workerId;
            private readonly long linkedWorkerId;
            private readonly List<Item> craftItems;
            private readonly int craftItemsCount;
            private readonly CraftResultReservationEvidence craftResult;
            private readonly List<CraftComponent.CraftQueueItem> craftQueue;
            private readonly CraftQueueReservationEvidence[] craftQueueRows;
            private readonly WorldGameObject.SerializableEvents events;
            private readonly List<string> eventIds;
            private readonly string[] eventIdRows;
            private readonly List<float> eventDelays;
            private readonly int[] eventDelayBits;
            private readonly BaseCharacterIdle.SerializableCharacterIdle idle;
            private readonly SerializableWGO.SerializeblePorterStation porter;
            private readonly List<string> porterBlacklist;
            private readonly string[] porterBlacklistRows;
            private readonly ItemReservationEvidence[] items;

            private WgoReservationEvidence(SerializableWGO row,
                ItemReservationEvidence[] items)
            {
                uniqueId = row.unique_id;
                workerId = row.worker_unique_id;
                linkedWorkerId = row.linked_worker_unique_id;
                craftItems = row.craft.cur_craft_items_used;
                craftItemsCount = craftItems == null ? -1 : craftItems.Count;
                craftResult = new CraftResultReservationEvidence(
                    row.craft.multiquality_craft_result);
                craftQueue = row.craft.queue;
                craftQueueRows = CaptureCraftQueue(craftQueue);
                events = row.events_as_class;
                eventIds = events?.event_ids;
                eventIdRows = eventIds?.ToArray();
                eventDelays = events?.event_delays;
                eventDelayBits = eventDelays?.Select(FloatBits).ToArray();
                idle = row.idle;
                porter = row.porter_station;
                porterBlacklist = porter.items_black_list;
                porterBlacklistRows = porterBlacklist?.ToArray();
                this.items = items;
            }

            internal static bool TryCreate(SerializableWGO row,
                out WgoReservationEvidence evidence)
            {
                evidence = null;
                var items = new List<ItemReservationEvidence>();
                int total = 0;
                if (!CaptureItem(row.item, 0, ref total, items)) return false;
                List<Item> craftItems = row.craft.cur_craft_items_used;
                if (craftItems != null)
                {
                    if (craftItems.Count > 4096) return false;
                    for (int i = 0; i < craftItems.Count; i++)
                        if (!CaptureItem(craftItems[i], 0, ref total, items)) return false;
                }
                if (row.craft.queue != null && row.craft.queue.Count > 4096) return false;
                if (row.events_as_class != null &&
                    ((row.events_as_class.event_ids?.Count ?? 0) > 4096 ||
                     (row.events_as_class.event_delays?.Count ?? 0) > 4096)) return false;
                if ((row.porter_station.items_black_list?.Count ?? 0) > 4096) return false;
                evidence = new WgoReservationEvidence(row, items.ToArray());
                return true;
            }

            internal bool IsCurrent(SerializableWGO row)
            {
                if (row.unique_id != uniqueId || row.worker_unique_id != workerId ||
                    row.linked_worker_unique_id != linkedWorkerId ||
                    !ReferenceEquals(row.craft.cur_craft_items_used, craftItems) ||
                    (row.craft.cur_craft_items_used == null ? -1 :
                        row.craft.cur_craft_items_used.Count) != craftItemsCount ||
                    !craftResult.IsCurrent(row.craft.multiquality_craft_result) ||
                    !CraftQueueCurrent(row.craft.queue) ||
                    !EventsCurrent(row.events_as_class) ||
                    !IdleCurrent(row.idle) || !PorterCurrent(row.porter_station)) return false;
                int cursor = 0;
                int total = 0;
                if (!MatchItem(row.item, 0, ref total, items, ref cursor)) return false;
                if (craftItems != null)
                    for (int i = 0; i < craftItems.Count; i++)
                        if (!MatchItem(craftItems[i], 0, ref total, items, ref cursor)) return false;
                return cursor == items.Length;
            }

            private static CraftQueueReservationEvidence[] CaptureCraftQueue(
                List<CraftComponent.CraftQueueItem> queue)
            {
                if (queue == null) return null;
                var rows = new CraftQueueReservationEvidence[queue.Count];
                for (int i = 0; i < rows.Length; i++)
                    rows[i] = new CraftQueueReservationEvidence(queue[i]);
                return rows;
            }

            private bool CraftQueueCurrent(List<CraftComponent.CraftQueueItem> current)
            {
                if (!ReferenceEquals(craftQueue, current) ||
                    (current?.Count ?? -1) != (craftQueueRows == null ? -1 : craftQueueRows.Length))
                    return false;
                if (current == null) return true;
                for (int i = 0; i < current.Count; i++)
                    if (craftQueueRows[i] == null || !craftQueueRows[i].IsCurrent(current[i])) return false;
                return true;
            }

            private bool EventsCurrent(WorldGameObject.SerializableEvents current)
            {
                if (!ReferenceEquals(events, current)) return false;
                if (events == null) return true;
                if (!ReferenceEquals(eventIds, current.event_ids) ||
                    !ReferenceEquals(eventDelays, current.event_delays) ||
                    !StringListCurrent(eventIds, eventIdRows) ||
                    !FloatListCurrent(eventDelays, eventDelayBits)) return false;
                return true;
            }

            private bool IdleCurrent(BaseCharacterIdle.SerializableCharacterIdle current)
            {
                if (!ReferenceEquals(idle, current)) return false;
                if (idle == null) return true;
                return FloatBits(idle.spawner_coords.x) == FloatBits(current.spawner_coords.x) &&
                    FloatBits(idle.spawner_coords.y) == FloatBits(current.spawner_coords.y) &&
                    FloatBits(idle.start_pos.x) == FloatBits(current.start_pos.x) &&
                    FloatBits(idle.start_pos.y) == FloatBits(current.start_pos.y) &&
                    idle.has_spawner == current.has_spawner && idle.state == current.state &&
                    FloatBits(idle.delay) == FloatBits(current.delay);
            }

            private bool PorterCurrent(SerializableWGO.SerializeblePorterStation current)
            {
                if (porter.state != current.state ||
                    !ReferenceEquals(porterBlacklist, current.items_black_list)) return false;
                return StringListCurrent(porterBlacklist, porterBlacklistRows);
            }

            private static bool StringListCurrent(List<string> current, string[] expected)
            {
                if (current == null || expected == null) return current == null && expected == null;
                return current.Count == expected.Length && current.SequenceEqual(expected,
                    StringComparer.Ordinal);
            }

            private static bool FloatListCurrent(List<float> current, int[] expected)
            {
                if (current == null || expected == null) return current == null && expected == null;
                if (current.Count != expected.Length) return false;
                for (int i = 0; i < current.Count; i++)
                    if (FloatBits(current[i]) != expected[i]) return false;
                return true;
            }

            private static int FloatBits(float value) =>
                BitConverter.ToInt32(BitConverter.GetBytes(value), 0);

            private sealed class CraftQueueReservationEvidence
            {
                private readonly CraftComponent.CraftQueueItem item;
                private readonly string id;
                private readonly int count;
                private readonly bool infinite;
                private readonly bool gratitude;

                internal CraftQueueReservationEvidence(CraftComponent.CraftQueueItem item)
                {
                    this.item = item;
                    if (item != null)
                    {
                        id = item.id;
                        count = item.n;
                        infinite = item.infinite;
                        gratitude = item.is_gratitude_points_craft;
                    }
                }

                internal bool IsCurrent(CraftComponent.CraftQueueItem current) =>
                    ReferenceEquals(item, current) && (item == null ||
                        (string.Equals(id, current.id, StringComparison.Ordinal) &&
                         count == current.n && infinite == current.infinite &&
                         gratitude == current.is_gratitude_points_craft));
            }

            private sealed class CraftResultReservationEvidence
            {
                private readonly CraftDefinition.MultiqualityCraftResult result;
                private readonly int valueItems;
                private readonly int valuePerks;
                private readonly int valueDifficulty;
                private readonly int qualityOne;
                private readonly int qualityTwo;
                private readonly int qualityThree;

                internal CraftResultReservationEvidence(
                    CraftDefinition.MultiqualityCraftResult result)
                {
                    this.result = result;
                    if (result == null) return;
                    valueItems = FloatBits(result.value_items);
                    valuePerks = FloatBits(result.value_perks);
                    valueDifficulty = FloatBits(result.value_difficulty);
                    qualityOne = FloatBits(result.qp_1);
                    qualityTwo = FloatBits(result.qp_2);
                    qualityThree = FloatBits(result.qp_3);
                }

                internal bool IsCurrent(CraftDefinition.MultiqualityCraftResult current) =>
                    ReferenceEquals(result, current) && (result == null ||
                        (FloatBits(current.value_items) == valueItems &&
                         FloatBits(current.value_perks) == valuePerks &&
                         FloatBits(current.value_difficulty) == valueDifficulty &&
                         FloatBits(current.qp_1) == qualityOne &&
                         FloatBits(current.qp_2) == qualityTwo &&
                         FloatBits(current.qp_3) == qualityThree));
            }

            private static bool CaptureItem(Item item, int depth, ref int total,
                List<ItemReservationEvidence> evidence)
            {
                if (depth >= 128 || ++total > CampaignMapStateBoundary.MaxTotalItemNodes) return false;
                if (item == null)
                {
                    evidence.Add(new ItemReservationEvidence(null, null, -1, null, -1, -1L));
                    return true;
                }
                List<Item> inventory = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                if ((inventory != null && inventory.Count > 4096) ||
                    (secondary != null && secondary.Count > 4096)) return false;
                evidence.Add(new ItemReservationEvidence(item, inventory,
                    inventory == null ? -1 : inventory.Count, secondary,
                    secondary == null ? -1 : secondary.Count, item.worker_unique_id));
                if (inventory != null)
                    for (int i = 0; i < inventory.Count; i++)
                        if (!CaptureItem(inventory[i], depth + 1, ref total, evidence)) return false;
                if (secondary != null)
                    for (int i = 0; i < secondary.Count; i++)
                        if (!CaptureItem(secondary[i], depth + 1, ref total, evidence)) return false;
                return true;
            }

            private bool MatchItem(Item item, int depth, ref int total,
                ItemReservationEvidence[] evidence, ref int cursor)
            {
                if (depth >= 128 || ++total > CampaignMapStateBoundary.MaxTotalItemNodes ||
                    cursor >= evidence.Length) return false;
                ItemReservationEvidence expected = evidence[cursor++];
                if (!expected.Matches(item)) return false;
                if (item == null) return true;
                if (item.inventory != null)
                    for (int i = 0; i < item.inventory.Count; i++)
                        if (!MatchItem(item.inventory[i], depth + 1, ref total, evidence, ref cursor)) return false;
                if (item.secondary_inventory != null)
                    for (int i = 0; i < item.secondary_inventory.Count; i++)
                        if (!MatchItem(item.secondary_inventory[i], depth + 1, ref total, evidence, ref cursor)) return false;
                return true;
            }
        }

        private sealed class ItemReservationEvidence
        {
            private readonly Item item;
            private readonly List<Item> inventory;
            private readonly int inventoryCount;
            private readonly List<Item> secondary;
            private readonly int secondaryCount;
            private readonly long workerId;
            internal ItemReservationEvidence(Item item, List<Item> inventory,
                int inventoryCount, List<Item> secondary, int secondaryCount, long workerId)
            {
                this.item = item;
                this.inventory = inventory;
                this.inventoryCount = inventoryCount;
                this.secondary = secondary;
                this.secondaryCount = secondaryCount;
                this.workerId = workerId;
            }
            internal bool Matches(Item current) => ReferenceEquals(item, current) &&
                (current == null || (ReferenceEquals(inventory, current.inventory) &&
                    (current.inventory == null ? -1 : current.inventory.Count) == inventoryCount &&
                    ReferenceEquals(secondary, current.secondary_inventory) &&
                    (current.secondary_inventory == null ? -1 : current.secondary_inventory.Count) == secondaryCount &&
                    current.worker_unique_id == workerId &&
                    (current.inventory == null ? -1 : current.inventory.Count) == inventoryCount));
        }

        private sealed class SpawnerReservationEvidence
        {
            private readonly long uniqueId;
            private readonly string customTag;
            private readonly string spawnerId;
            private readonly int chanceBits;
            private readonly DungeonGenerator.IntVector2 coords;
            private readonly List<long> mobsList;
            private readonly long[] mobs;

            private SpawnerReservationEvidence(MobSpawner.SerializableSpawner row,
                long[] mobs)
            {
                uniqueId = row.unique_id;
                customTag = row.custom_tag;
                spawnerId = row.spawner_id;
                chanceBits = BitConverter.ToInt32(BitConverter.GetBytes(row.chance_to_spawn), 0);
                coords = row.coords;
                mobsList = row.mobs;
                this.mobs = mobs;
            }

            internal static bool TryCreate(MobSpawner.SerializableSpawner row,
                out SpawnerReservationEvidence evidence)
            {
                evidence = null;
                if (row.mobs != null && row.mobs.Count > 65536) return false;
                evidence = new SpawnerReservationEvidence(row, row.mobs?.ToArray() ?? Array.Empty<long>());
                return true;
            }

            internal bool IsCurrent(MobSpawner.SerializableSpawner row) =>
                Matches(row) && ReferenceEquals(row.mobs, mobsList) &&
                (row.mobs == null ? 0 : row.mobs.Count) == mobs.Length &&
                (row.mobs == null || row.mobs.SequenceEqual(mobs));

            internal bool Matches(MobSpawner.SerializableSpawner row) =>
                row.unique_id == uniqueId &&
                string.Equals(row.custom_tag, customTag, StringComparison.Ordinal) &&
                string.Equals(row.spawner_id, spawnerId, StringComparison.Ordinal) &&
                BitConverter.ToInt32(BitConverter.GetBytes(row.chance_to_spawn), 0) == chanceBits &&
                ((row.coords == null && coords == null) || (row.coords != null && coords != null &&
                    row.coords.x == coords.x && row.coords.y == coords.y)) &&
                (row.mobs == null ? 0 : row.mobs.Count) == mobs.Length &&
                (row.mobs == null || row.mobs.SequenceEqual(mobs));
        }

        private sealed class WorkerReservationEvidence
        {
            private readonly Worker worker;
            private readonly long workerId;
            private readonly long wgoId;
            private WorkerReservationEvidence(Worker worker, long workerId, long wgoId)
            { this.worker = worker; this.workerId = workerId; this.wgoId = wgoId; }
            internal static bool TryCreate(Worker worker, out WorkerReservationEvidence evidence)
            {
                evidence = null;
                if (worker == null || WorkerWgoIdField == null) return false;
                try
                {
                    evidence = new WorkerReservationEvidence(worker, worker.worker_unique_id,
                        (long)WorkerWgoIdField.GetValue(worker));
                    return true;
                }
                catch (Exception) { return false; }
            }
            internal bool IsCurrent(Worker current)
            {
                if (!ReferenceEquals(worker, current) || current == null ||
                    current.worker_unique_id != workerId) return false;
                try { return (long)WorkerWgoIdField.GetValue(current) == wgoId; }
                catch (Exception) { return false; }
            }
        }

        private sealed class CanonicalEntry
        {
            internal readonly int SourceIndex;
            internal readonly WorldObjectAssetIdentity Identity;
            internal readonly int Rank;
            internal readonly int GroupCount;
            internal CanonicalEntry(int sourceIndex, WorldObjectAssetIdentity identity,
                int rank, int groupCount)
            { SourceIndex = sourceIndex; Identity = identity; Rank = rank; GroupCount = groupCount; }
            internal static int Compare(CanonicalEntry left, CanonicalEntry right)
            {
                int c = string.CompareOrdinal(left.Identity.ObjectId, right.Identity.ObjectId);
                if (c != 0) return c;
                c = string.CompareOrdinal(left.Identity.CustomTag, right.Identity.CustomTag);
                if (c != 0) return c;
                c = left.Identity.XBits.CompareTo(right.Identity.XBits);
                if (c != 0) return c;
                c = left.Identity.YBits.CompareTo(right.Identity.YBits);
                if (c != 0) return c;
                c = left.Identity.ZBits.CompareTo(right.Identity.ZBits);
                if (c != 0) return c;
                return left.Rank.CompareTo(right.Rank);
            }
        }

        private static int CompareDuplicateRows(SerializableWGO left, int leftIndex,
            SerializableWGO right, int rightIndex)
        {
            int c = CompareBits(left.rotation.x, right.rotation.x);
            if (c != 0) return c;
            c = CompareBits(left.rotation.y, right.rotation.y);
            if (c != 0) return c;
            c = CompareBits(left.rotation.z, right.rotation.z);
            if (c != 0) return c;
            c = CompareBits(left.rotation.w, right.rotation.w);
            if (c != 0) return c;
            c = CompareBits(left.scale.x, right.scale.x);
            if (c != 0) return c;
            c = CompareBits(left.scale.y, right.scale.y);
            if (c != 0) return c;
            c = CompareBits(left.scale.z, right.scale.z);
            if (c != 0) return c;
            c = left.variation.CompareTo(right.variation);
            if (c != 0) return c;
            c = left.variation_2.CompareTo(right.variation_2);
            if (c != 0) return c;
            c = string.CompareOrdinal(left.wop_skin_id ?? string.Empty,
                right.wop_skin_id ?? string.Empty);
            return c != 0 ? c : leftIndex.CompareTo(rightIndex);
        }

        private static int CompareBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0)
                .CompareTo(BitConverter.ToInt32(BitConverter.GetBytes(right), 0));

        private static ulong StableHash(WorldObjectAssetIdentity identity, int rank, int groupCount)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            HashString(ref hash, "GKC-native-world-object-id-v70", prime);
            HashString(ref hash, identity.ObjectId, prime);
            HashString(ref hash, identity.CustomTag, prime);
            HashInt32(ref hash, identity.XBits, prime);
            HashInt32(ref hash, identity.YBits, prime);
            HashInt32(ref hash, identity.ZBits, prime);
            HashInt32(ref hash, groupCount > 1 ? rank + 1 : 0, prime);
            return hash;
        }

        private static void HashString(ref ulong hash, string value, ulong prime)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            HashInt32(ref hash, bytes.Length, prime);
            for (int i = 0; i < bytes.Length; i++) { hash ^= bytes[i]; hash *= prime; }
        }

        private static void HashInt32(ref ulong hash, int value, ulong prime)
        {
            unchecked
            {
                uint bits = (uint)value;
                for (int i = 0; i < 4; i++) { hash ^= (byte)(bits >> (i * 8)); hash *= prime; }
            }
        }

        private static void AddPositive(HashSet<long> values, long value)
        { if (value > 0L) values.Add(value); }

        private static bool CollectItemWorkerIds(Item item, HashSet<long> values,
            int depth, ref int totalNodes)
        {
            if (item == null) return true;
            if (depth >= 128 || ++totalNodes > CampaignMapStateBoundary.MaxTotalItemNodes) return false;
            AddPositive(values, item.worker_unique_id);
            if (item.inventory != null)
            {
                if (item.inventory.Count > 4096) return false;
                for (int i = 0; i < item.inventory.Count; i++)
                    if (!CollectItemWorkerIds(item.inventory[i], values, depth + 1, ref totalNodes)) return false;
            }
            if (item.secondary_inventory != null)
            {
                if (item.secondary_inventory.Count > 4096) return false;
                for (int i = 0; i < item.secondary_inventory.Count; i++)
                    if (!CollectItemWorkerIds(item.secondary_inventory[i], values, depth + 1, ref totalNodes)) return false;
            }
            return true;
        }

        private static bool CollectWgoItemWorkerIds(SerializableWGO row,
            HashSet<long> values, ref int totalNodes)
        {
            if (!CollectItemWorkerIds(row.item, values, 0, ref totalNodes)) return false;
            List<Item> craftItems = row.craft.cur_craft_items_used;
            if (craftItems == null) return true;
            if (craftItems.Count > 4096) return false;
            for (int i = 0; i < craftItems.Count; i++)
                if (!CollectItemWorkerIds(craftItems[i], values, 0, ref totalNodes)) return false;
            return true;
        }

        private static bool TryCreateDetachedInstallRows(SerializableWGO[] sourceRows,
            long[] replacementIds, out SerializableWGO[] installRows,
            out WgoReservationEvidence[] installReservations, out string error)
        {
            installRows = null;
            installReservations = null;
            error = "native detached restore inputs are unavailable";
            if (sourceRows == null || replacementIds == null ||
                sourceRows.Length != replacementIds.Length || MemberwiseCloneMethod == null ||
                ItemParamsField == null || ItemMinimumField == null || ItemMaximumField == null ||
                ItemSelfChanceField == null || ItemCommonChanceField == null ||
                ExpressionCacheField == null || ExpressionWgoField == null ||
                GameResTypesField == null || GameResValuesField == null) return false;
            try
            {
                var rows = new SerializableWGO[sourceRows.Length];
                var evidence = new WgoReservationEvidence[sourceRows.Length];
                // Preserve aliases shared by the admitted map's object graph,
                // while detaching every mutable install input from its source.
                var cloner = new InstallInputCloner();
                for (int i = 0; i < sourceRows.Length; i++)
                {
                    SerializableWGO row = sourceRows[i];
                    row.item = cloner.CloneItem(row.item);
                    SerializableWGO.SerializableCraft craft = row.craft;
                    craft.multiquality_craft_result = cloner.CloneMultiqualityCraftResult(
                        craft.multiquality_craft_result);
                    craft.cur_craft_items_used = cloner.CloneItemList(craft.cur_craft_items_used);
                    craft.queue = cloner.CloneCraftQueueList(craft.queue);
                    row.craft = craft;
                    if (row.events_as_class != null)
                        row.events_as_class = cloner.CloneEvents(row.events_as_class);
                    if (row.idle != null)
                        row.idle = cloner.CloneIdle(row.idle);
                    SerializableWGO.SerializeblePorterStation porter = row.porter_station;
                    porter.items_black_list = cloner.CloneStringList(porter.items_black_list);
                    row.porter_station = porter;
                    if (replacementIds[i] > 0L) row.unique_id = replacementIds[i];
                    if (!WgoReservationEvidence.TryCreate(row, out evidence[i]))
                    { error = "native detached WGO item graph exceeds its bound"; return false; }
                    rows[i] = row;
                }
                installRows = rows;
                installReservations = evidence;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                installRows = null;
                installReservations = null;
                error = "native detached WGO install inputs could not be prepared";
                return false;
            }
        }

        internal static bool TryCreateDetachedInstallRowsForTests(SerializableWGO[] sourceRows,
            long[] replacementIds, out SerializableWGO[] installRows, out string error)
        {
            bool result = TryCreateDetachedInstallRows(sourceRows, replacementIds,
                out installRows, out _, out error);
            return result;
        }

        internal static bool IsDetachedInstallRowCurrentForTests(SerializableWGO expected,
            SerializableWGO current)
        {
            return WgoReservationEvidence.TryCreate(expected, out WgoReservationEvidence evidence) &&
                evidence.IsCurrent(current);
        }

        private sealed class InstallInputCloner
        {
            private readonly Dictionary<Item, Item> itemCopies =
                new Dictionary<Item, Item>(ReferenceComparer<Item>.Instance);
            private readonly Dictionary<List<Item>, List<Item>> itemLists =
                new Dictionary<List<Item>, List<Item>>(ReferenceComparer<List<Item>>.Instance);
            private readonly Dictionary<List<string>, List<string>> stringLists =
                new Dictionary<List<string>, List<string>>(ReferenceComparer<List<string>>.Instance);
            private readonly Dictionary<List<float>, List<float>> floatLists =
                new Dictionary<List<float>, List<float>>(ReferenceComparer<List<float>>.Instance);
            private readonly Dictionary<GameRes, GameRes> resourceCopies =
                new Dictionary<GameRes, GameRes>(ReferenceComparer<GameRes>.Instance);
            private readonly Dictionary<SmartExpression, SmartExpression> expressionCopies =
                new Dictionary<SmartExpression, SmartExpression>(ReferenceComparer<SmartExpression>.Instance);
            private readonly Dictionary<List<CraftComponent.CraftQueueItem>, List<CraftComponent.CraftQueueItem>> queueLists =
                new Dictionary<List<CraftComponent.CraftQueueItem>, List<CraftComponent.CraftQueueItem>>(
                    ReferenceComparer<List<CraftComponent.CraftQueueItem>>.Instance);
            private readonly Dictionary<CraftComponent.CraftQueueItem, CraftComponent.CraftQueueItem> queueCopies =
                new Dictionary<CraftComponent.CraftQueueItem, CraftComponent.CraftQueueItem>(
                    ReferenceComparer<CraftComponent.CraftQueueItem>.Instance);
            private readonly Dictionary<CraftDefinition.MultiqualityCraftResult,
                CraftDefinition.MultiqualityCraftResult> multiqualityResultCopies =
                new Dictionary<CraftDefinition.MultiqualityCraftResult,
                    CraftDefinition.MultiqualityCraftResult>(
                        ReferenceComparer<CraftDefinition.MultiqualityCraftResult>.Instance);
            private readonly Dictionary<WorldGameObject.SerializableEvents, WorldGameObject.SerializableEvents> eventCopies =
                new Dictionary<WorldGameObject.SerializableEvents, WorldGameObject.SerializableEvents>(
                    ReferenceComparer<WorldGameObject.SerializableEvents>.Instance);
            private readonly Dictionary<BaseCharacterIdle.SerializableCharacterIdle,
                BaseCharacterIdle.SerializableCharacterIdle> idleCopies =
                new Dictionary<BaseCharacterIdle.SerializableCharacterIdle,
                    BaseCharacterIdle.SerializableCharacterIdle>(
                        ReferenceComparer<BaseCharacterIdle.SerializableCharacterIdle>.Instance);

            internal Item CloneItem(Item source)
            {
                if (source == null) return null;
                if (itemCopies.TryGetValue(source, out Item existing)) return existing;
                var clone = (Item)MemberwiseCloneMethod.Invoke(source, null);
                itemCopies.Add(source, clone);
                clone.inventory = CloneItemList(source.inventory);
                clone.secondary_inventory = CloneItemList(source.secondary_inventory);
                clone.multiquality_items = CloneStringList(source.multiquality_items);
                ItemParamsField.SetValue(clone, CloneGameRes(ItemParamsField.GetValue(source) as GameRes));
                ItemMinimumField.SetValue(clone, CloneExpression(ItemMinimumField.GetValue(source) as SmartExpression));
                ItemMaximumField.SetValue(clone, CloneExpression(ItemMaximumField.GetValue(source) as SmartExpression));
                ItemSelfChanceField.SetValue(clone, CloneExpression(ItemSelfChanceField.GetValue(source) as SmartExpression));
                ItemCommonChanceField.SetValue(clone, CloneExpression(ItemCommonChanceField.GetValue(source) as SmartExpression));
                return clone;
            }

            internal List<Item> CloneItemList(List<Item> source)
            {
                if (source == null) return null;
                if (itemLists.TryGetValue(source, out List<Item> existing)) return existing;
                var clone = new List<Item>(source.Count);
                itemLists.Add(source, clone);
                for (int i = 0; i < source.Count; i++) clone.Add(CloneItem(source[i]));
                return clone;
            }

            internal List<string> CloneStringList(List<string> source)
            {
                if (source == null) return null;
                if (stringLists.TryGetValue(source, out List<string> existing)) return existing;
                var clone = new List<string>(source);
                stringLists.Add(source, clone);
                return clone;
            }

            internal List<float> CloneFloatList(List<float> source)
            {
                if (source == null) return null;
                if (floatLists.TryGetValue(source, out List<float> existing)) return existing;
                var clone = new List<float>(source);
                floatLists.Add(source, clone);
                return clone;
            }

            internal GameRes CloneGameRes(GameRes source)
            {
                if (source == null) return null;
                if (resourceCopies.TryGetValue(source, out GameRes existing)) return existing;
                var clone = (GameRes)MemberwiseCloneMethod.Invoke(source, null);
                resourceCopies.Add(source, clone);
                GameResTypesField.SetValue(clone,
                    CloneStringList(GameResTypesField.GetValue(source) as List<string>));
                GameResValuesField.SetValue(clone,
                    CloneFloatList(GameResValuesField.GetValue(source) as List<float>));
                return clone;
            }

            private SmartExpression CloneExpression(SmartExpression source)
            {
                if (source == null) return null;
                if (expressionCopies.TryGetValue(source, out SmartExpression existing)) return existing;
                var clone = (SmartExpression)MemberwiseCloneMethod.Invoke(source, null);
                expressionCopies.Add(source, clone);
                // These are runtime parser/target caches and are not serialized.
                // The native install needs an expression bound to its restored WGO.
                ExpressionCacheField.SetValue(clone, null);
                ExpressionWgoField.SetValue(clone, null);
                return clone;
            }

            internal List<CraftComponent.CraftQueueItem> CloneCraftQueueList(
                List<CraftComponent.CraftQueueItem> source)
            {
                if (source == null) return null;
                if (queueLists.TryGetValue(source, out List<CraftComponent.CraftQueueItem> existing))
                    return existing;
                var clone = new List<CraftComponent.CraftQueueItem>(source.Count);
                queueLists.Add(source, clone);
                for (int i = 0; i < source.Count; i++)
                {
                    CraftComponent.CraftQueueItem item = source[i];
                    if (item == null) { clone.Add(null); continue; }
                    if (!queueCopies.TryGetValue(item, out CraftComponent.CraftQueueItem copy))
                    {
                        copy = (CraftComponent.CraftQueueItem)MemberwiseCloneMethod.Invoke(item, null);
                        queueCopies.Add(item, copy);
                    }
                    clone.Add(copy);
                }
                return clone;
            }

            internal CraftDefinition.MultiqualityCraftResult CloneMultiqualityCraftResult(
                CraftDefinition.MultiqualityCraftResult source)
            {
                if (source == null) return null;
                if (multiqualityResultCopies.TryGetValue(source,
                        out CraftDefinition.MultiqualityCraftResult existing)) return existing;
                var clone = (CraftDefinition.MultiqualityCraftResult)MemberwiseCloneMethod.Invoke(
                    source, null);
                multiqualityResultCopies.Add(source, clone);
                return clone;
            }

            internal WorldGameObject.SerializableEvents CloneEvents(
                WorldGameObject.SerializableEvents source)
            {
                if (source == null) return null;
                if (eventCopies.TryGetValue(source, out WorldGameObject.SerializableEvents existing))
                    return existing;
                var clone = (WorldGameObject.SerializableEvents)MemberwiseCloneMethod.Invoke(source, null);
                eventCopies.Add(source, clone);
                clone.event_ids = CloneStringList(source.event_ids);
                clone.event_delays = CloneFloatList(source.event_delays);
                return clone;
            }

            internal BaseCharacterIdle.SerializableCharacterIdle CloneIdle(
                BaseCharacterIdle.SerializableCharacterIdle source)
            {
                if (source == null) return null;
                if (idleCopies.TryGetValue(source,
                        out BaseCharacterIdle.SerializableCharacterIdle existing)) return existing;
                var clone = (BaseCharacterIdle.SerializableCharacterIdle)MemberwiseCloneMethod.Invoke(source, null);
                idleCopies.Add(source, clone);
                return clone;
            }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) => value == null ? 0 : RuntimeHelpers.GetHashCode(value);
        }

        private static bool SameRows(List<SerializableWGO> list, SerializableWGO[] expected)
        {
            if (list.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!list[i].Equals(expected[i])) return false;
            return true;
        }

        private static bool SameInstanceIds(HashSet<int> left, HashSet<int> right)
        { return left.Count == right.Count && left.SetEquals(right); }

    }

    /// <summary>
    /// Binds one native RestoreFromSerializedObject argument to exactly one
    /// immutable admitted map row, then changes only that struct copy's ID.
    /// </summary>
    internal sealed class CampaignMapRestoreIdentityCursor
    {
        private readonly List<SerializableWGO> sourceList;
        private readonly SerializableWGO[] sourceRows;
        private readonly long[] replacementIds;
        private readonly SerializableWGO[] installRows;
        private bool active;
        private int nextSourceIndex;

        internal CampaignMapRestoreIdentityCursor(List<SerializableWGO> sourceList,
            SerializableWGO[] sourceRows, long[] replacementIds,
            SerializableWGO[] installRows)
        {
            this.sourceList = sourceList;
            this.sourceRows = sourceRows;
            this.replacementIds = replacementIds;
            this.installRows = installRows;
        }

        internal int ConsumedRowCount => nextSourceIndex;
        internal bool IsActive => active;

        internal bool TryRewriteNext(List<SerializableWGO> currentList,
            ref SerializableWGO value, Func<bool> isCurrent, out string error)
        {
            error = "native WGO restore row does not match its admitted source";
            if (active) return false;
            active = true;
            int matched = nextSourceIndex;
            try
            {
                if (isCurrent == null || !isCurrent() ||
                    !ReferenceEquals(currentList, sourceList) || currentList == null ||
                    currentList.Count != sourceRows.Length || matched >= sourceRows.Length ||
                    !sourceRows[matched].Equals(value) || !currentList[matched].Equals(sourceRows[matched]) ||
                    !isCurrent() ||
                    !ReferenceEquals(currentList, sourceList) || currentList.Count != sourceRows.Length ||
                    !sourceRows[matched].Equals(value) || !currentList[matched].Equals(sourceRows[matched]))
                {
                    error = "native restore identity scope changed before WGO installation";
                    return false;
                }
                nextSourceIndex++;
                value = installRows != null && matched < installRows.Length
                    ? installRows[matched] : sourceRows[matched];
                if (replacementIds[matched] > 0L) value.unique_id = replacementIds[matched];
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native restore identity currentness check failed";
                return false;
            }
            finally
            {
                if (error.Length != 0)
                {
                    if (nextSourceIndex == matched + 1) nextSourceIndex--;
                    active = false;
                }
            }
        }

        internal void EndRestoreCall() => active = false;
    }
}
