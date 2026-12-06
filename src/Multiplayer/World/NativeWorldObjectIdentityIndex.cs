using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NativeWorldObjectOriginKind
    {
        Unknown,
        SavedPositiveId,
        SavedLegacyIdentity,
        SharedSpawn,
        // A live object no saved row names, held by its unique positive runtime
        // ID. A fresh world's saved map predates its native scene, so it names
        // almost nothing. It identifies only the offering side's own station:
        // a receiver installs a row only against its own saved or shared proof.
        LiveUnsaved
    }

    internal struct NativeWorldObjectOrigin : IEquatable<NativeWorldObjectOrigin>
    {
        internal NativeWorldObjectOriginKind Kind;
        internal int SavedRecordIndex;
        internal long SavedUniqueId;
        internal uint SpawnIncarnation;

        public bool Equals(NativeWorldObjectOrigin other) => Kind == other.Kind &&
            SavedRecordIndex == other.SavedRecordIndex && SavedUniqueId == other.SavedUniqueId &&
            SpawnIncarnation == other.SpawnIncarnation;

        public override bool Equals(object other) =>
            other is NativeWorldObjectOrigin origin && Equals(origin);

        public override int GetHashCode() =>
            ((int)Kind * 397) ^ SavedRecordIndex ^ SavedUniqueId.GetHashCode() ^
            unchecked((int)SpawnIncarnation);
    }

    /// <summary>
    /// Full-world identity evidence for native checkpoint baselines. It binds
    /// one inactive-inclusive scene walk to the save map's immutable WGO rows.
    /// Saved legacy rows identify the station's source asset, while the wire
    /// runtime ID must still match the current peer's restored positive ID.
    /// Sparse gameplay resolution uses the same positive ID directly.
    /// </summary>
    internal sealed class NativeWorldObjectIdentityIndex
    {
        internal const int MaximumWorldObjects = 131072;
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo MapWgos = typeof(SerializableWGO).Assembly
            .GetType("SerializableGameMap", false)?.GetField("_wgos",
                BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SavedUniqueId = typeof(SerializableWGO).GetField(
            "unique_id", InstanceFields);
        private static readonly FieldInfo SavedObjectId = typeof(SerializableWGO).GetField(
            "obj_id", InstanceFields);
        private static readonly FieldInfo SavedCustomTag = typeof(SerializableWGO).GetField(
            "custom_tag", InstanceFields);
        private static readonly FieldInfo SavedPosition = typeof(SerializableWGO).GetField(
            "position", InstanceFields);

        private readonly MainGame game;
        private readonly GameSave save;
        private readonly object map;
        private readonly IList savedRows;
        private readonly object registry;
        private readonly long registryRevision;
        private readonly World nativeWorld;
        private readonly Transform worldRoot;
        private readonly WorldGameObject[] worldRows;
        private readonly List<WorldGameObject> worldObjects;
        private readonly List<WorldGameObject> indexedObjects;
        private readonly WorldGameObject[] indexedRows;
        private readonly SavedRow[] savedSnapshot;
        private readonly Dictionary<WorldObjectAssetIdentity, List<WorldRow>> byAsset =
            new Dictionary<WorldObjectAssetIdentity, List<WorldRow>>();
        private readonly Dictionary<long, List<WorldRow>> byRuntimeId =
            new Dictionary<long, List<WorldRow>>();
        private readonly Dictionary<long, List<SavedRow>> savedByPositiveId =
            new Dictionary<long, List<SavedRow>>();
        private readonly Dictionary<WorldObjectAssetIdentity, List<SavedRow>> savedByAsset =
            new Dictionary<WorldObjectAssetIdentity, List<SavedRow>>();
        private bool invalid;

        private NativeWorldObjectIdentityIndex(MainGame exactGame, GameSave exactSave,
            World exactWorld, Transform exactRoot, WGORegistry exactRegistry)
        {
            game = exactGame;
            save = exactSave;
            map = save.map;
            registry = exactRegistry;
            registryRevision = exactRegistry.Revision;
            nativeWorld = exactWorld;
            worldRoot = exactRoot;

            WorldGameObject[] sceneRows = nativeWorld.GetComponentsInChildren<WorldGameObject>(true);
            if (sceneRows == null || sceneRows.Length > MaximumWorldObjects)
                throw new InvalidOperationException("Complete WGO scene exceeds its bound.");
            worldRows = (WorldGameObject[])sceneRows.Clone();
            worldObjects = new List<WorldGameObject>(worldRows.Length);
            var liveReferences = new HashSet<WorldGameObject>(ReferenceComparer.Instance);
            for (int i = 0; i < worldRows.Length; i++)
            {
                WorldGameObject target = worldRows[i];
                if (target == null || !liveReferences.Add(target))
                    throw new InvalidOperationException("Complete WGO scene has a null or duplicate reference.");
                worldObjects.Add(target);
                if (!WorldObjectAssetIdentity.TryCreate(target.obj_id, target.custom_tag,
                        target.transform.position, out var identity)) continue;
                Add(byAsset, identity, new WorldRow(target, identity));
                if (target.unique_id > 0)
                    Add(byRuntimeId, target.unique_id, new WorldRow(target, identity));
            }

            indexedObjects = WorldMap.objs;
            if (indexedObjects == null || indexedObjects.Count > MaximumWorldObjects)
                throw new InvalidOperationException("Native WGO index is absent or exceeds its bound.");
            indexedRows = indexedObjects.ToArray();
            var seenIndexed = new HashSet<WorldGameObject>(ReferenceComparer.Instance);
            for (int i = 0; i < indexedRows.Length; i++)
                if (indexedRows[i] == null || !liveReferences.Contains(indexedRows[i]) ||
                    !seenIndexed.Add(indexedRows[i]))
                throw new InvalidOperationException("Native WGO index contains a foreign target outside MainGame.world.");

            if (map == null || MapWgos == null || SavedUniqueId == null ||
                SavedObjectId == null || SavedCustomTag == null || SavedPosition == null ||
                MapWgos.FieldType != typeof(List<SerializableWGO>))
                throw new InvalidOperationException("Native saved WGO identity fields are unavailable.");
            savedRows = MapWgos.GetValue(map) as IList;
            if (savedRows == null || savedRows.Count > MaximumWorldObjects)
                throw new InvalidOperationException("Native saved WGO list is absent or exceeds its bound.");
            savedSnapshot = new SavedRow[savedRows.Count];
            for (int i = 0; i < savedSnapshot.Length; i++)
            {
                object row = savedRows[i];
                if (row == null || row.GetType() != typeof(SerializableWGO))
                    throw new InvalidOperationException("Native saved WGO row has an unknown shape.");
                long savedId = (long)SavedUniqueId.GetValue(row);
                string objectId = (string)SavedObjectId.GetValue(row);
                string tag = (string)SavedCustomTag.GetValue(row);
                Vector3 position = (Vector3)SavedPosition.GetValue(row);
                WorldObjectAssetIdentity identity = default(WorldObjectAssetIdentity);
                bool hasIdentity = WorldObjectAssetIdentity.TryCreate(objectId, tag, position, out identity);
                if (!hasIdentity)
                    throw new InvalidOperationException("Native saved WGO row has an invalid asset identity.");
                var saved = new SavedRow(i, savedId, identity, objectId, tag, hasIdentity);
                savedSnapshot[i] = saved;
                Add(savedByAsset, identity, saved);
                if (savedId > 0) Add(savedByPositiveId, savedId, saved);
            }
            if (!IsCompleteWorldCurrent())
                throw new InvalidOperationException("Complete WGO scene changed during identity capture.");
        }

        internal List<WorldGameObject> WorldObjects => worldObjects;

        internal static bool TryCapture(MainGame game, GameSave save, World nativeWorld, Transform worldRoot,
            WGORegistry registry, out NativeWorldObjectIdentityIndex index)
        {
            index = null;
            if (!MainGame.game_started || game == null || save == null || nativeWorld == null ||
                worldRoot == null || registry == null ||
                !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.world, nativeWorld) ||
                !ReferenceEquals(game.world_root, worldRoot) || !ReferenceEquals(WGORegistry.Instance, registry))
                return false;
            try
            {
                var candidate = new NativeWorldObjectIdentityIndex(game, save, nativeWorld, worldRoot, registry);
                if (!candidate.IsCurrent()) return false;
                index = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Cheap passive lifetime proof; no scene scan or lazy native read.</summary>
        internal bool IsCurrent()
        {
            if (invalid) return false;
            try
            {
                bool current = MainGame.game_started && ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game.save, save) && ReferenceEquals(save.map, map) &&
                    ReferenceEquals(game.world, nativeWorld) && ReferenceEquals(game.world_root, worldRoot) &&
                    ReferenceEquals(WGORegistry.Instance, registry) &&
                    ((WGORegistry)registry).IsCurrentRevision(registryRevision) &&
                    ReferenceEquals(WorldMap.objs, indexedObjects) && indexedObjects.Count == indexedRows.Length &&
                    ReferenceEquals(MapWgos.GetValue(map), savedRows) && savedRows.Count == savedSnapshot.Length;
                if (!current) return Reject();
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>
        /// Expensive boundary proof used only at complete-baseline capture and
        /// readback boundaries, never once per target. It rechecks the native
        /// root's exact reference set and the immutable save-row identities.
        /// </summary>
        internal bool IsCompleteWorldCurrent()
        {
            if (!IsCurrent()) return false;
            try
            {
                WorldGameObject[] current = nativeWorld.GetComponentsInChildren<WorldGameObject>(true);
                if (current == null || current.Length != worldRows.Length) return Reject();
                if (indexedObjects.Count != indexedRows.Length) return Reject();
                for (int i = 0; i < indexedRows.Length; i++)
                    if (!ReferenceEquals(indexedObjects[i], indexedRows[i])) return Reject();
                var expected = new HashSet<WorldGameObject>(worldRows, ReferenceComparer.Instance);
                if (expected.Count != worldRows.Length) return Reject();
                for (int i = 0; i < current.Length; i++)
                    if (current[i] == null || !expected.Remove(current[i])) return Reject();
                if (expected.Count != 0 || !IsCurrent()) return Reject();
                for (int i = 0; i < savedSnapshot.Length; i++)
                    if (!savedSnapshot[i].IsCurrent(savedRows[i])) return Reject();
                return IsCurrent();
            }
            catch (Exception) { return Reject(); }
        }

        internal bool TryGetIdentity(WorldGameObject target, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
            out WorldObjectAssetIdentity identity, out NativeWorldObjectOrigin origin)
        {
            identity = default(WorldObjectAssetIdentity);
            origin = default(NativeWorldObjectOrigin);
            if (!IsCurrent() || target == null || !TryGetLiveRow(target, out WorldRow row) ||
                !row.IsCurrent() || !WorldObjectAssetIdentity.TryCreate(
                    target.obj_id, target.custom_tag, target.transform.position, out identity)) return false;
            if (!TryGetOrigin(row, readIncarnationEvidence, out origin)) return false;
            return IsCurrent() && row.IsCurrent();
        }

        internal bool IsIdentityCurrent(WorldGameObject target, WorldObjectAssetIdentity identity,
            NativeWorldObjectOrigin origin, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence)
        {
            return TryGetIdentity(target, readIncarnationEvidence, out var currentIdentity,
                    out NativeWorldObjectOrigin currentOrigin) && identity.Equals(currentIdentity) &&
                origin.Equals(currentOrigin);
        }

        internal bool TryResolveExact(long offeredRuntimeId, uint offeredGeneration, WorldObjectAssetIdentity identity,
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence, out WorldGameObject target)
        {
            target = null;
            if (!IsCurrent() || !byAsset.TryGetValue(identity, out var matching) ||
                matching == null || matching.Count != 1) return false;
            WorldRow selected = matching[0];
            if (!selected.IsCurrent() ||
                !TryGetOrigin(selected, readIncarnationEvidence, out var origin, out var evidence)) return false;
            // A legacy save row (-1) does not authorize an alias to another
            // peer's runtime ID. The game's load path restores the same
            // positive ID for current protocol peers.
            if (offeredRuntimeId <= 0 || offeredRuntimeId != selected.Target.unique_id) return false;
            // A generation names a creation, and no saved identity is one: a row that carries a
            // generation is admitted only as the shared spawn it names.
            if (origin.Kind != NativeWorldObjectOriginKind.SharedSpawn && offeredGeneration != 0U) return false;
            if (origin.Kind == NativeWorldObjectOriginKind.SavedPositiveId)
            {
                if (offeredRuntimeId <= 0 || offeredRuntimeId != origin.SavedUniqueId ||
                    selected.Target.unique_id != origin.SavedUniqueId ||
                    HasRuntimeIdConflict(offeredRuntimeId, selected))
                    return false;
            }
            else if (origin.Kind == NativeWorldObjectOriginKind.SavedLegacyIdentity)
            {
                if (HasRuntimeIdConflict(offeredRuntimeId, selected)) return false;
            }
            else if (origin.Kind == NativeWorldObjectOriginKind.SharedSpawn)
            {
                // A station the host created in this session is named by the generation the host
                // issued for that creation, which is agreement only with the same live generation
                // installed here as the exact replica of it. It usually has no saved row either
                // peer could check. Once the host has saved, it has one, and the live generation
                // still outranks it (TryGetOrigin), so the same proof applies. A row without a
                // generation, a generation this machine merely holds, and a retired or superseded
                // one are refused.
                if (!HostCreatedReplicas.AdmitsGeneration(offeredGeneration, evidence, selected.Target)) return false;
            }
            else return false;

            if (!IsCurrent() || !selected.IsCurrent()) return false;
            target = selected.Target;
            return true;
        }

        private bool HasRuntimeIdConflict(long uniqueId, WorldRow selected)
        {
            if (!byRuntimeId.TryGetValue(uniqueId, out var rows)) return false;
            for (int i = 0; i < rows.Count; i++)
                if (!ReferenceEquals(rows[i].Target, selected.Target)) return true;
            return false;
        }

        private bool TryGetOrigin(WorldRow live, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
            out NativeWorldObjectOrigin origin) =>
            TryGetOrigin(live, readIncarnationEvidence, out origin, out _);

        // The evidence is returned with the origin so a caller checks a row's generation against
        // the same single read the origin was classified by.
        private bool TryGetOrigin(WorldRow live, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
            out NativeWorldObjectOrigin origin, out NativeWgoIncarnationEvidence evidence)
        {
            origin = new NativeWorldObjectOrigin
            { Kind = NativeWorldObjectOriginKind.Unknown, SavedRecordIndex = -1 };
            evidence = default;
            if (live == null || !live.IsCurrent()) return false;

            try { evidence = readIncarnationEvidence?.Invoke(live.Target.unique_id) ?? default; }
            catch (Exception) { return false; }

            // A removal is evidence that this saved UID no longer names the
            // same continuous object. If the current generation does not
            // strictly supersede it, reject the alias. In particular, a
            // removal tombstone is never treated as proof of a live spawn.
            if (evidence.HasRemovedIncarnation &&
                (!evidence.HasLiveIncarnation || evidence.LiveIncarnation <= evidence.RemovedIncarnation))
                return false;

            // A live noninitial generation outranks any saved row with the
            // same chassis identity, including a positive saved UID. The
            // checkpoint wire does not carry cross-peer generation proof.
            if (evidence.HasLiveIncarnation && evidence.LiveIncarnation > 1U && live.Target.unique_id > 0)
            {
                if (!byRuntimeId.TryGetValue(live.Target.unique_id, out var sameId) || sameId.Count != 1)
                    return false;
                origin = new NativeWorldObjectOrigin
                {
                    Kind = NativeWorldObjectOriginKind.SharedSpawn,
                    SavedRecordIndex = -1,
                    SavedUniqueId = 0L,
                    SpawnIncarnation = evidence.LiveIncarnation
                };
                return true;
            }

            if (live.Target.unique_id > 0 && savedByPositiveId.TryGetValue(
                    live.Target.unique_id, out var byId))
            {
                // Positive saved IDs are strong identities, so neither a
                // duplicate save row nor a changed asset position may be
                // laundered through a runtime-ID or type/tag fallback.
                if (byId.Count != 1) return false;
                SavedRow saved = byId[0];
                if (!SameSavedIdentity(saved, live) ||
                    !saved.IsCurrent(savedRows[saved.Index])) return false;
                origin = new NativeWorldObjectOrigin
                {
                    Kind = NativeWorldObjectOriginKind.SavedPositiveId,
                    SavedRecordIndex = saved.Index,
                    SavedUniqueId = saved.UniqueId
                };
                return true;
            }

            if (savedByAsset.TryGetValue(live.Identity, out var byAssetRows))
            {
                if (byAssetRows.Count != 1) return false;
                SavedRow saved = byAssetRows[0];
                if (!saved.IsCurrent(savedRows[saved.Index])) return false;
                if (saved.UniqueId > 0)
                {
                    if (live.Target.unique_id != saved.UniqueId) return false;
                    origin = new NativeWorldObjectOrigin
                    {
                        Kind = NativeWorldObjectOriginKind.SavedPositiveId,
                        SavedRecordIndex = saved.Index,
                        SavedUniqueId = saved.UniqueId
                    };
                    return true;
                }
                origin = new NativeWorldObjectOrigin
                {
                    Kind = NativeWorldObjectOriginKind.SavedLegacyIdentity,
                    SavedRecordIndex = saved.Index,
                    SavedUniqueId = saved.UniqueId
                };
                return true;
            }

            // No saved row names this object by its ID or its asset. A positive
            // runtime ID that exactly one live object holds still names it.
            if (live.Target.unique_id > 0 &&
                byRuntimeId.TryGetValue(live.Target.unique_id, out var sole) &&
                sole.Count == 1 && ReferenceEquals(sole[0].Target, live.Target))
            {
                origin = new NativeWorldObjectOrigin
                {
                    Kind = NativeWorldObjectOriginKind.LiveUnsaved,
                    SavedRecordIndex = -1,
                    SavedUniqueId = 0L
                };
            }
            return true;
        }

        // The game can save a map object before it assigns the object's id (it
        // logs "WGO with an empty ID found"; the swamp camp's table site is one).
        // That row still names this object: same positive saved ID, tag and exact
        // position, with only the id left empty. Any other difference refuses.
        private static bool SameSavedIdentity(SavedRow saved, WorldRow live) =>
            saved.Identity.Equals(live.Identity) ||
            (string.IsNullOrEmpty(saved.Identity.ObjectId) && !string.IsNullOrEmpty(live.Identity.ObjectId) &&
             string.Equals(saved.Identity.CustomTag, live.Identity.CustomTag, StringComparison.Ordinal) &&
             saved.Identity.XBits == live.Identity.XBits && saved.Identity.YBits == live.Identity.YBits &&
             saved.Identity.ZBits == live.Identity.ZBits && saved.UniqueId > 0 &&
             saved.UniqueId == live.Target.unique_id);

        private bool TryGetLiveRow(WorldGameObject target, out WorldRow row)
        {
            row = null;
            if (target == null || !WorldObjectAssetIdentity.TryCreate(target.obj_id,
                    target.custom_tag, target.transform.position, out var identity) ||
                !byAsset.TryGetValue(identity, out var matching) || matching == null ||
                matching.Count != 1 || !ReferenceEquals(matching[0].Target, target)) return false;
            row = matching[0];
            return true;
        }

        private bool Reject() { invalid = true; return false; }

        private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> index, TKey key, TValue row)
        {
            if (!index.TryGetValue(key, out var rows))
            {
                rows = new List<TValue>();
                index.Add(key, rows);
            }
            rows.Add(row);
        }

        private sealed class WorldRow
        {
            internal readonly WorldGameObject Target;
            internal readonly WorldObjectAssetIdentity Identity;
            internal readonly long UniqueId;
            internal readonly string ObjectId, CustomTag;
            internal readonly Transform Transform;
            internal readonly GameObject GameObject;

            internal WorldRow(WorldGameObject target, WorldObjectAssetIdentity identity)
            {
                Target = target;
                Identity = identity;
                UniqueId = target.unique_id;
                ObjectId = target.obj_id;
                CustomTag = target.custom_tag;
                Transform = target.transform;
                GameObject = target.gameObject;
            }

            internal bool IsCurrent() => Target != null && ReferenceEquals(Target.transform, Transform) &&
                ReferenceEquals(Target.gameObject, GameObject) && Target.unique_id == UniqueId &&
                string.Equals(Target.obj_id, ObjectId, StringComparison.Ordinal) &&
                string.Equals(Target.custom_tag, CustomTag, StringComparison.Ordinal) &&
                Transform != null && SamePosition(Transform.position, Identity);

            private static bool SamePosition(Vector3 position, WorldObjectAssetIdentity identity) =>
                WorldObjectAssetIdentity.TryCreate(identity.ObjectId, identity.CustomTag, position, out var actual) &&
                actual.Equals(identity);
        }

        private sealed class SavedRow
        {
            internal readonly int Index;
            internal readonly long UniqueId;
            internal readonly WorldObjectAssetIdentity Identity;
            internal readonly string ObjectId, CustomTag;
            internal readonly bool HasIdentity;

            internal SavedRow(int index, long uniqueId, WorldObjectAssetIdentity identity,
                string objectId, string customTag, bool hasIdentity)
            {
                Index = index;
                UniqueId = uniqueId;
                Identity = identity;
                ObjectId = objectId;
                CustomTag = customTag;
                HasIdentity = hasIdentity;
            }

            internal bool IsCurrent(object current)
            {
                if (current == null || current.GetType() != typeof(SerializableWGO)) return false;
                try
                {
                    long id = (long)SavedUniqueId.GetValue(current);
                    string objectId = (string)SavedObjectId.GetValue(current);
                    string tag = (string)SavedCustomTag.GetValue(current);
                    Vector3 position = (Vector3)SavedPosition.GetValue(current);
                    bool hasIdentity = WorldObjectAssetIdentity.TryCreate(objectId, tag, position,
                        out var identity);
                    return id == UniqueId && hasIdentity == HasIdentity &&
                        string.Equals(objectId, ObjectId, StringComparison.Ordinal) &&
                        string.Equals(tag, CustomTag, StringComparison.Ordinal) &&
                        (!hasIdentity || Identity.Equals(identity));
                }
                catch (Exception) { return false; }
            }
        }

        private sealed class ReferenceComparer : IEqualityComparer<WorldGameObject>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(WorldGameObject left, WorldGameObject right) => ReferenceEquals(left, right);
            public int GetHashCode(WorldGameObject value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
