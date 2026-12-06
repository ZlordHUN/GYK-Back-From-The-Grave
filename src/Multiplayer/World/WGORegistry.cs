using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared runtime index for WorldGameObjects. This avoids each sync lane scanning
    /// the whole world repeatedly and gives remote apply paths one consistent resolver.
    /// </summary>
    public class WGORegistry : MonoBehaviour
    {
        private sealed class WorldGameObjectReferenceComparer : IEqualityComparer<WorldGameObject>
        {
            public bool Equals(WorldGameObject left, WorldGameObject right) => ReferenceEquals(left, right);
            public int GetHashCode(WorldGameObject value) =>
                ReferenceEquals(value, null) ? 0 : RuntimeHelpers.GetHashCode(value);
        }

        private sealed class RegistrationIncarnation
        {
            internal object Token = new object();
        }

        private static WGORegistry _instance;
        public static WGORegistry Instance => _instance;

        private readonly Dictionary<long, WorldGameObject> byUniqueId = new Dictionary<long, WorldGameObject>();
        private readonly List<WorldGameObject> snapshot = new List<WorldGameObject>();
        private readonly HashSet<WorldGameObject> byReference =
            new HashSet<WorldGameObject>(new WorldGameObjectReferenceComparer());
        private readonly ConditionalWeakTable<WorldGameObject, RegistrationIncarnation>
            registrationIncarnations =
                new ConditionalWeakTable<WorldGameObject, RegistrationIncarnation>();

        private bool dirty = true;
        private long revision;

        public int Count => byUniqueId.Count;

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo("[WGORegistry] Initialized");
        }

        public void MarkDirty()
        {
            dirty = true;
            revision++;
        }

        public void RebuildNow()
        {
            Rebuild();
        }

        public void Register(WorldGameObject wgo)
        {
            if (!IsUsable(wgo))
                return;

            bool hasPositiveUniqueId = wgo.unique_id > 0L;
            WorldGameObject previous = null;
            if (hasPositiveUniqueId)
                byUniqueId.TryGetValue(wgo.unique_id, out previous);
            bool changed = !byReference.Contains(wgo) ||
                (hasPositiveUniqueId &&
                 (!byUniqueId.TryGetValue(wgo.unique_id, out WorldGameObject current) ||
                  !ReferenceEquals(current, wgo)));
            if (hasPositiveUniqueId && changed && !ReferenceEquals(previous, null) &&
                !ReferenceEquals(previous, wgo))
                AdvanceRegistrationIncarnation(previous);
            if (!snapshot.Contains(wgo))
                snapshot.Add(wgo);
            byReference.Add(wgo);

            if (hasPositiveUniqueId)
                byUniqueId[wgo.unique_id] = wgo;

            dirty = false;
            if (changed)
            {
                AdvanceRegistrationIncarnation(wgo);
                revision++;
            }
        }

        public void Unregister(long uniqueId)
        {
            if (uniqueId <= 0L)
                return;

            byUniqueId.TryGetValue(uniqueId, out WorldGameObject registered);
            bool changed = byUniqueId.Remove(uniqueId);
            if (!ReferenceEquals(registered, null))
                AdvanceRegistrationIncarnation(registered);
            snapshot.RemoveAll(wgo =>
            {
                bool remove = !IsUsable(wgo) || wgo.unique_id == uniqueId;
                if (remove && !ReferenceEquals(wgo, null))
                {
                    if (!ReferenceEquals(wgo, registered))
                        AdvanceRegistrationIncarnation(wgo);
                    byReference.Remove(wgo);
                    changed = true;
                }
                return remove;
            });
            if (changed) revision++;
        }

        public void Unregister(WorldGameObject target)
        {
            if (ReferenceEquals(target, null))
                return;

            long uniqueId = target.unique_id;
            bool changed = false;
            if (uniqueId > 0L &&
                byUniqueId.TryGetValue(uniqueId, out WorldGameObject registered) &&
                ReferenceEquals(registered, target))
                changed = byUniqueId.Remove(uniqueId);

            if (byReference.Remove(target))
                changed = true;
            int removed = snapshot.RemoveAll(candidate =>
                ReferenceEquals(candidate, target));
            if (removed > 0)
                changed = true;
            if (!changed)
                return;

            AdvanceRegistrationIncarnation(target);
            revision++;
        }

        public bool TryGet(long uniqueId, out WorldGameObject wgo)
        {
            wgo = null;
            if (uniqueId <= 0L)
                return false;

            if (dirty)
                Rebuild();

            if (byUniqueId.TryGetValue(uniqueId, out wgo) && IsUsable(wgo))
                return true;

            return false;
        }

        // The object an id is registered under right now, with no scene rebuild and no native
        // read. A receiver pins the object its host-attested install just registered. A dirty
        // registry proves nothing here, so the caller then records no pin.
        internal bool TryGetRegistered(long uniqueId, out WorldGameObject wgo)
        {
            wgo = null;
            if (dirty || uniqueId <= 0L || !byUniqueId.TryGetValue(uniqueId, out wgo)) return false;
            return !ReferenceEquals(wgo, null) && wgo.unique_id == uniqueId;
        }

        public List<WorldGameObject> SnapshotAll()
        {
            if (dirty)
                Rebuild();

            // Hot-path callers only enumerate this list. Returning the cached list avoids
            // allocating/copying tens of thousands of WGO references several times a second.
            return snapshot;
        }

        // Passive proof for prepared craft target sets: do not rebuild or scan
        // the scene while deciding whether a captured source is still current.
        internal bool IsCurrentSnapshot(List<WorldGameObject> source) =>
            !dirty && ReferenceEquals(snapshot, source);

        internal long Revision => revision;

        internal bool IsCurrentRevision(long expectedRevision) =>
            !dirty && revision == expectedRevision;

        internal bool IsRegisteredReference(WorldGameObject target) =>
            !dirty && target != null && byReference.Contains(target);

        // Constant-time passive proof for per-target continuations. A positive
        // UID must still name this exact object; nonpositive/UID-less entries
        // are pinned by their captured identity and reference membership, never
        // by a nearest-object rescan.
        internal bool IsCurrentRegistration(WorldGameObject target, long uniqueId)
        {
            if (dirty || target == null || !byReference.Contains(target)) return false;
            if (uniqueId <= 0L) return target.unique_id == uniqueId;
            return byUniqueId.TryGetValue(uniqueId, out var registered) &&
                ReferenceEquals(registered, target) && target.unique_id == uniqueId;
        }

        internal bool TryCaptureCurrentRegistrationIncarnation(
            WorldGameObject target,
            long uniqueId,
            out object incarnation)
        {
            incarnation = null;
            if (!IsCurrentRegistration(target, uniqueId))
                return false;
            if (!registrationIncarnations.TryGetValue(
                    target, out RegistrationIncarnation current))
            {
                current = new RegistrationIncarnation();
                try { registrationIncarnations.Add(target, current); }
                catch (ArgumentException)
                {
                    if (!registrationIncarnations.TryGetValue(
                            target, out current))
                        return false;
                }
            }
            incarnation = current.Token;
            return incarnation != null &&
                IsCurrentRegistration(target, uniqueId);
        }

        internal bool IsCurrentRegistrationIncarnation(
            WorldGameObject target,
            long uniqueId,
            object expectedIncarnation)
        {
            return expectedIncarnation != null &&
                IsCurrentRegistration(target, uniqueId) &&
                registrationIncarnations.TryGetValue(
                    target, out RegistrationIncarnation current) &&
                ReferenceEquals(current.Token, expectedIncarnation);
        }

        private void AdvanceRegistrationIncarnation(WorldGameObject target)
        {
            if (ReferenceEquals(target, null))
                return;
            if (!registrationIncarnations.TryGetValue(
                    target, out RegistrationIncarnation current))
            {
                current = new RegistrationIncarnation();
                try { registrationIncarnations.Add(target, current); }
                catch (ArgumentException)
                {
                    if (!registrationIncarnations.TryGetValue(
                            target, out current))
                        return;
                }
            }
            current.Token = new object();
        }

        // Capture callers must arrange any scene refresh before entering their
        // passive serialization boundary. A dirty cache cannot be rebuilt here.
        internal bool TryGetCurrentSnapshot(out List<WorldGameObject> source)
        {
            source = dirty ? null : snapshot;
            return source != null;
        }

        public WorldGameObject Resolve(long uniqueId, string objId, string customTag, Vector3 position, float maxDistance = 128f)
        {
            if (TryGet(uniqueId, out var byId))
                return byId;

            if (!string.IsNullOrEmpty(customTag))
            {
                try
                {
                    WorldGameObject byTag = WorldMap.GetWorldGameObjectByCustomTag(customTag, true);
                    if (IsUsable(byTag))
                        return byTag;
                }
                catch { }
            }

            return ResolveNearest(objId, position, maxDistance);
        }

        public WorldGameObject ResolveNearest(string objId, Vector3 position, float maxDistance = 128f)
        {
            if (string.IsNullOrEmpty(objId))
                return null;

            if (dirty)
                Rebuild();

            WorldGameObject nearest = null;
            float nearestSqr = maxDistance * maxDistance;
            for (int i = 0; i < snapshot.Count; i++)
            {
                WorldGameObject candidate = snapshot[i];
                if (!IsUsable(candidate) || candidate.obj_id != objId)
                    continue;

                float distance = (candidate.transform.position - position).sqrMagnitude;
                if (distance < nearestSqr)
                {
                    nearestSqr = distance;
                    nearest = candidate;
                }
            }

            return nearest;
        }

        private void Rebuild()
        {
            revision++;
            var priorUniqueIdMappings = new Dictionary<long, WorldGameObject>(
                byUniqueId);
            var priorReferences = new HashSet<WorldGameObject>(
                byReference, new WorldGameObjectReferenceComparer());
            byUniqueId.Clear();
            snapshot.Clear();
            byReference.Clear();

            List<WorldGameObject> objects = null;
            try
            {
                objects = MainGame.me?.GetListOfWorldObjects();
            }
            catch { }

            if (objects == null && WorldMap.objs != null)
                objects = WorldMap.objs;

            if (objects != null)
            {
                for (int i = 0; i < objects.Count; i++)
                {
                    WorldGameObject wgo = objects[i];
                    if (!IsUsable(wgo))
                        continue;

                    snapshot.Add(wgo);
                    byReference.Add(wgo);
                    if (wgo.unique_id > 0L && !byUniqueId.ContainsKey(wgo.unique_id))
                        byUniqueId[wgo.unique_id] = wgo;
                }
            }

            foreach (KeyValuePair<long, WorldGameObject> prior in priorUniqueIdMappings)
            {
                if (prior.Key <= 0L)
                    continue;
                if (!byUniqueId.TryGetValue(
                        prior.Key, out WorldGameObject current) ||
                    !ReferenceEquals(prior.Value, current))
                {
                    AdvanceRegistrationIncarnation(prior.Value);
                    if (!ReferenceEquals(current, null))
                        AdvanceRegistrationIncarnation(current);
                }
            }
            foreach (KeyValuePair<long, WorldGameObject> current in byUniqueId)
                if (current.Key > 0L &&
                    !priorUniqueIdMappings.ContainsKey(current.Key))
                    AdvanceRegistrationIncarnation(current.Value);

            foreach (WorldGameObject prior in priorReferences)
                if (!byReference.Contains(prior))
                    AdvanceRegistrationIncarnation(prior);
            foreach (WorldGameObject current in byReference)
                if (!priorReferences.Contains(current))
                    AdvanceRegistrationIncarnation(current);

            dirty = false;
        }

        private static bool IsUsable(WorldGameObject wgo)
        {
            if (wgo == null || wgo.gameObject == null)
                return false;
            if (wgo.GetComponent<RemoteBuildingPreviewMarker>() != null)
                return false;

            Scene scene = wgo.gameObject.scene;
            return scene.IsValid() && !string.IsNullOrEmpty(scene.name);
        }
    }
}
