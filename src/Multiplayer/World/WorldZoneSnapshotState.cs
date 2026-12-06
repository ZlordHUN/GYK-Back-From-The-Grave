using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A scalar collider baseline, not a receipt for WGO membership, grid shape,
    // totems, native enable/disable, or story side effects. Capture/proof uses
    // bounded component queries; historical lifetime checks never rediscover
    // components. Newly attached uncached roots are noticed by the next full
    // capture/proof, not by that cheaper historical check.
    internal sealed class WorldZoneSnapshotState
    {
        internal const int MaxHierarchyDepth = 64;
        private const ulong HashOffset = 14695981039346656037UL, HashPrime = 1099511628211UL;
        private static readonly FieldInfo RegistryField = typeof(WorldZone).GetField(
            "_all_zones", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo MembersField = typeof(WorldZone).GetField(
            "_wgos", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo CacheField = typeof(WorldZone).GetField(
            "_colliders", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private readonly Transform root;
        private readonly List<WorldZone> registry;
        private readonly Row[] rows;
        private readonly List<ComponentSet> componentSets = new List<ComponentSet>();
        private readonly List<ColliderInfo> colliders = new List<ColliderInfo>();
        private readonly Dictionary<GameObject, ComponentSet> setsByObject =
            new Dictionary<GameObject, ComponentSet>(Identity<GameObject>.Instance);
        private readonly Dictionary<Collider2D, ColliderInfo> byCollider =
            new Dictionary<Collider2D, ColliderInfo>(Identity<Collider2D>.Instance);
        private readonly Path rootPath;
        private int componentProofCount;
        private bool lifetimeValid = true;
        internal IList<ZoneNavWorldZoneSnapshot> Snapshot { get; }

        private WorldZoneSnapshotState(Transform worldRoot)
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("ZoneNav WorldZone record coverage is unavailable.");
            root = worldRoot;
            if (root == null || RegistryField == null || CacheField == null ||
                RegistryField.FieldType != typeof(List<WorldZone>) || CacheField.FieldType != typeof(List<Collider2D>))
                throw new InvalidOperationException("Native WorldZone fields/root unavailable.");
            rootPath = new Path(root, root);
            registry = RegistryField.GetValue(null) as List<WorldZone>;
            if (registry == null || registry.Count > ZoneNavSnapshotCodec.MaxWorldZones)
                throw new InvalidOperationException("Native WorldZone registry incomplete or excessive.");
            WorldZone[] zones = registry.ToArray();
            if (zones.Length > ZoneNavSnapshotCodec.MaxWorldZones) throw new InvalidOperationException("WorldZone registry grew.");
            rows = new Row[zones.Length];
            var snapshot = new List<ZoneNavWorldZoneSnapshot>(rows.Length);
            int total = 0;
            int memberTotal = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                WorldZone zone = zones[i];
                if (zone == null || zone.id == null) throw new InvalidOperationException("Dead WorldZone or absent ID.");
                GameObject gameObject = zone.gameObject;
                if (gameObject == null) throw new InvalidOperationException("WorldZone object unavailable.");
                var path = new Path(gameObject.transform, root);
                var cache = CacheField.GetValue(zone) as List<Collider2D>;
                if (cache == null || cache.Count > ZoneNavSnapshotCodec.MaxWorldZoneCollidersPerZone)
                    throw new InvalidOperationException("WorldZone collider cache uninitialized or excessive.");
                Collider2D[] cached = cache.ToArray();
                ComponentSet rootSet = GetComponentSet(gameObject);
                Collider2D[] roots = rootSet.Items;
                if (cached.Length > ZoneNavSnapshotCodec.MaxWorldZoneCollidersPerZone - roots.Length ||
                    total > ZoneNavSnapshotCodec.MaxWorldZoneColliders - cached.Length - roots.Length)
                    throw new InvalidOperationException("WorldZone collider projection exceeds bounds.");
                total += cached.Length + roots.Length;
                var cachedValues = new bool[cached.Length];
                var rootValues = new bool[roots.Length];
                ulong hash = path.AddHash(HashOffset);
                hash = AddNumber(hash, (uint)cached.Length);
                for (int j = 0; j < cached.Length; j++)
                {
                    ColliderInfo collider = GetCollider(cached[j]);
                    cachedValues[j] = collider.InitialEnabled;
                    hash = collider.AddHash(hash);
                }
                hash = AddNumber(hash, (uint)roots.Length);
                for (int j = 0; j < roots.Length; j++)
                {
                    ColliderInfo collider = GetCollider(roots[j]);
                    rootValues[j] = collider.InitialEnabled;
                    hash = collider.AddHash(hash);
                }
                rows[i] = new Row(zone, gameObject, path, zone.id, cache, cached, rootSet, hash);
                long[] members = CaptureMembers(zone);
                // A bound never stops the snapshot: an over-bound zone is sent without its list.
                if (members.Length > ZoneNavSnapshotCodec.MaxWorldZoneMembersPerZone ||
                    memberTotal + members.Length > ZoneNavSnapshotCodec.MaxWorldZoneMembers)
                {
                    LogOmittedMembers(zone.id, members.Length);
                    members = null;
                }
                else memberTotal += members.Length;
                snapshot.Add(new ZoneNavWorldZoneSnapshot(zone.id, hash, cachedValues, rootValues, members));
            }
            Snapshot = snapshot.AsReadOnly();
        }

        internal static bool TryCapture(Transform worldRoot, out WorldZoneSnapshotState state)
        {
            state = null;
            if (!EnsureRecordTypeCoverage()) return false;
            try
            {
                var candidate = new WorldZoneSnapshotState(worldRoot);
                if (!EnsureRecordTypeCoverage() || !candidate.IsStillCurrent() || !EnsureRecordTypeCoverage()) return false;
                state = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool EnsureRecordTypeCoverage() =>
            Ownership.StateFieldRecordGuard.EnsureCoverage(
                Ownership.StateFieldManifest.ZoneNavWorldZonePayloadId, typeof(ZoneNavWorldZoneSnapshot));

        internal bool IsSchemaCurrent() => EnsureRecordTypeCoverage();

        // Zones in the same row order as the snapshot's WorldZones list.
        internal IList<WorldZone> RowZones()
        {
            var zones = new List<WorldZone>(rows.Length);
            foreach (Row row in rows) zones.Add(row.Zone);
            return zones;
        }

        private static readonly HashSet<string> omissionsLogged = new HashSet<string>(StringComparer.Ordinal);

        // Once per zone and count for this process: the host omitted the list.
        private static void LogOmittedMembers(string zoneId, int count)
        {
            if (!omissionsLogged.Add(zoneId + ":" + count)) return;
            CoopMod.Logger.LogInfo("[ZoneNav] WorldZone " + zoneId + " member list omitted from the snapshot: " +
                count + " members exceed a bound; receivers keep their own membership for it.");
        }

        // Sorted unique WGO unique ids of the zone's live members. Null and
        // removed entries are skipped, as native Recalculate drops them. A
        // duplicate id or an unreadable list fails the capture (no frame). The
        // size bounds are applied by the caller, which omits the list instead.
        private static long[] CaptureMembers(WorldZone zone)
        {
            var wgos = MembersField == null ? null : MembersField.GetValue(zone) as List<WorldGameObject>;
            if (wgos == null) throw new InvalidOperationException("WorldZone member list unavailable.");
            var ids = new List<long>(wgos.Count);
            foreach (WorldGameObject wgo in wgos)
            {
                if (wgo == null || wgo.is_removed) continue;
                if (wgo.unique_id <= 0) throw new InvalidOperationException("WorldZone member identity unavailable.");
                ids.Add(wgo.unique_id);
            }
            ids.Sort();
            for (int i = 1; i < ids.Count; i++)
                if (ids[i] == ids[i - 1]) throw new InvalidOperationException("WorldZone member duplicated.");
            return ids.ToArray();
        }

        private ComponentSet GetComponentSet(GameObject gameObject)
        {
            if (setsByObject.TryGetValue(gameObject, out var existing)) return existing;
            Collider2D[] items = gameObject.GetComponents<Collider2D>();
            // Unity allocates GetComponents' result before its size can be checked.
            // Cap proof-only sibling components as well as transmitted write sets.
            if (items == null || items.Length > ZoneNavSnapshotCodec.MaxWorldZoneCollidersPerZone ||
                componentProofCount > ZoneNavSnapshotCodec.MaxWorldZoneColliders - items.Length)
                throw new InvalidOperationException("Collider component proof exceeds bounds.");
            componentProofCount += items.Length;
            var seen = new HashSet<Collider2D>(Identity<Collider2D>.Instance);
            foreach (Collider2D item in items)
                if (item == null || !seen.Add(item) || !ReferenceEquals(item.gameObject, gameObject))
                    throw new InvalidOperationException("Collider component owner/order unavailable.");
            var set = new ComponentSet(gameObject, items);
            setsByObject.Add(gameObject, set);
            componentSets.Add(set);
            return set;
        }

        private ColliderInfo GetCollider(Collider2D collider)
        {
            if (collider == null) throw new InvalidOperationException("Native collider unavailable.");
            if (byCollider.TryGetValue(collider, out var existing)) return existing;
            GameObject gameObject = collider.gameObject;
            if (gameObject == null) throw new InvalidOperationException("Native collider object unavailable.");
            ComponentSet set = GetComponentSet(gameObject);
            int ordinal = -1;
            for (int i = 0; i < set.Items.Length; i++)
                if (ReferenceEquals(set.Items[i], collider)) { ordinal = i; break; }
            if (ordinal < 0) throw new InvalidOperationException("Cached collider is detached from its object.");
            var info = new ColliderInfo(collider, gameObject, new Path(gameObject.transform, root), ordinal,
                collider.GetType().FullName, collider.enabled);
            colliders.Add(info);
            byCollider.Add(collider, info);
            return info;
        }

        internal bool IsLifetimeCurrent()
        {
            if (!lifetimeValid) return false;
            try
            {
                if (!PassiveCurrent()) return Invalidate();
                foreach (Row row in rows)
                    if (!ReferenceEquals(row.Zone.gameObject, row.GameObject) ||
                        !ReferenceEquals(row.GameObject.transform, row.Path.Leaf)) return Invalidate();
                foreach (ColliderInfo collider in colliders)
                    if (!ReferenceEquals(collider.Collider.gameObject, collider.GameObject) ||
                        !ReferenceEquals(collider.GameObject.transform, collider.Path.Leaf)) return Invalidate();
                // Closing registry/cache/path proof follows all object getters.
                return PassiveCurrent() || Invalidate();
            }
            catch (Exception) { return Invalidate(); }
        }

        private bool PassiveCurrent()
        {
            if (root == null || !rootPath.IsCurrent() || !ReferenceEquals(RegistryField.GetValue(null), registry) ||
                registry.Count != rows.Length) return false;
            for (int i = 0; i < rows.Length; i++)
            {
                Row row = rows[i];
                if (row.Zone == null || row.GameObject == null || !ReferenceEquals(registry[i], row.Zone) ||
                    !string.Equals(row.Zone.id, row.Id, StringComparison.Ordinal) || !row.Path.IsCurrent() ||
                    !ReferenceEquals(CacheField.GetValue(row.Zone), row.Cache) || row.Cache.Count != row.Cached.Length) return false;
                for (int j = 0; j < row.Cached.Length; j++)
                    if (row.Cached[j] == null || !ReferenceEquals(row.Cache[j], row.Cached[j])) return false;
            }
            foreach (ColliderInfo collider in colliders)
                if (collider.Collider == null || collider.GameObject == null || !collider.Path.IsCurrent()) return false;
            return ReferenceEquals(RegistryField.GetValue(null), registry) && registry.Count == rows.Length;
        }

        internal bool IsLayoutCurrent()
        {
            if (!EnsureRecordTypeCoverage() || !IsLifetimeCurrent()) return false;
            try
            {
                foreach (ComponentSet set in componentSets)
                {
                    Collider2D[] current = set.GameObject.GetComponents<Collider2D>();
                    if (current == null || current.Length != set.Items.Length) return Invalidate();
                    for (int i = 0; i < current.Length; i++)
                        if (current[i] == null || !ReferenceEquals(current[i], set.Items[i]) ||
                            !ReferenceEquals(current[i].gameObject, set.GameObject)) return Invalidate();
                }
                return EnsureRecordTypeCoverage() && IsLifetimeCurrent();
            }
            catch (Exception) { return Invalidate(); }
        }

        internal bool IsStillCurrent()
        {
            if (!EnsureRecordTypeCoverage() || !IsLayoutCurrent()) return false;
            try
            {
                foreach (ColliderInfo collider in colliders)
                    if (collider.Collider.enabled != collider.InitialEnabled) return false;
                // Every component query precedes the scalar reads. The closing
                // passive identity/cache fence must not query components again
                // after values have been proved. Native getters are treated as
                // passive; this is not an atomic lock against arbitrary reentry.
                return EnsureRecordTypeCoverage() && IsLifetimeCurrent();
            }
            catch (Exception) { return false; }
        }

        internal bool TryPrepare(IList<ZoneNavWorldZoneSnapshot> incoming, out WorldZoneSnapshotProjection projection)
        {
            projection = null;
            if (!EnsureRecordTypeCoverage() || incoming == null || incoming.Count != rows.Length || !IsStillCurrent()) return false;
            try
            {
                var desired = new Dictionary<Collider2D, bool>(Identity<Collider2D>.Instance);
                var targets = new List<WorldZoneColliderTarget>(colliders.Count);
                for (int i = 0; i < rows.Length; i++)
                {
                    Row row = rows[i];
                    ZoneNavWorldZoneSnapshot offer = incoming[i];
                    if (offer == null || !string.Equals(offer.Id, row.Id, StringComparison.Ordinal) ||
                        offer.LayoutHash != row.LayoutHash || offer.CachedColliders == null || offer.RootColliders == null ||
                        offer.CachedColliders.Count != row.Cached.Length || offer.RootColliders.Count != row.RootSet.Items.Length) return false;
                    if (!AddTargets(row.Cached, offer.CachedColliders, desired, targets) ||
                        !AddTargets(row.RootSet.Items, offer.RootColliders, desired, targets)) return false;
                }
                var expected = new bool[targets.Count];
                for (int i = 0; i < targets.Count; i++) expected[i] = byCollider[targets[i].Collider].InitialEnabled;
                var candidate = new WorldZoneSnapshotProjection(this, targets, expected);
                if (!EnsureRecordTypeCoverage() || !IsStillCurrent() || !candidate.IsComplete() || !EnsureRecordTypeCoverage()) return false;
                projection = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool AddTargets(Collider2D[] native, IList<bool> offered, Dictionary<Collider2D, bool> desired,
            List<WorldZoneColliderTarget> targets)
        {
            for (int i = 0; i < native.Length; i++)
            {
                if (desired.TryGetValue(native[i], out bool existing))
                {
                    if (existing != offered[i]) return false;
                }
                else
                {
                    desired.Add(native[i], offered[i]);
                    targets.Add(new WorldZoneColliderTarget(native[i], offered[i]));
                }
            }
            return true;
        }

        private bool Invalidate() { lifetimeValid = false; return false; }

        private sealed class Row
        {
            internal readonly WorldZone Zone;
            internal readonly GameObject GameObject;
            internal readonly Path Path;
            internal readonly string Id;
            internal readonly List<Collider2D> Cache;
            internal readonly Collider2D[] Cached;
            internal readonly ComponentSet RootSet;
            internal readonly ulong LayoutHash;
            internal Row(WorldZone zone, GameObject gameObject, Path path, string id, List<Collider2D> cache,
                Collider2D[] cached, ComponentSet rootSet, ulong layoutHash)
            { Zone = zone; GameObject = gameObject; Path = path; Id = id; Cache = cache; Cached = cached; RootSet = rootSet; LayoutHash = layoutHash; }
        }

        private sealed class ComponentSet
        {
            internal readonly GameObject GameObject;
            internal readonly Collider2D[] Items;
            internal ComponentSet(GameObject gameObject, Collider2D[] items) { GameObject = gameObject; Items = items; }
        }

        private sealed class ColliderInfo
        {
            internal readonly Collider2D Collider;
            internal readonly GameObject GameObject;
            internal readonly Path Path;
            internal readonly int Ordinal;
            internal readonly string TypeName;
            internal readonly bool InitialEnabled;
            internal ColliderInfo(Collider2D collider, GameObject gameObject, Path path, int ordinal, string typeName, bool enabled)
            { Collider = collider; GameObject = gameObject; Path = path; Ordinal = ordinal; TypeName = typeName; InitialEnabled = enabled; }
            internal ulong AddHash(ulong hash) => AddString(AddNumber(Path.AddHash(hash), (uint)Ordinal), TypeName);
        }

        private sealed class Path
        {
            private readonly Transform[] nodes, parents;
            private readonly string[] names;
            private readonly int[] siblings;
            internal Transform Leaf => nodes[0];
            internal Path(Transform leaf, Transform root)
            {
                var path = new List<Transform>();
                Transform current = leaf;
                while (true)
                {
                    if (current == null || path.Count >= MaxHierarchyDepth || path.Contains(current))
                        throw new InvalidOperationException("WorldZone hierarchy is missing, cyclic, or too deep.");
                    path.Add(current);
                    if (ReferenceEquals(current, root)) break;
                    current = current.parent;
                }
                nodes = path.ToArray(); parents = new Transform[nodes.Length]; names = new string[nodes.Length]; siblings = new int[nodes.Length];
                for (int i = 0; i < nodes.Length; i++)
                {
                    parents[i] = nodes[i].parent; names[i] = nodes[i].name; siblings[i] = nodes[i].GetSiblingIndex();
                    if (names[i] == null || names[i].Length > ZoneNavSnapshotCodec.MaxStringBytes || siblings[i] < 0)
                        throw new InvalidOperationException("WorldZone hierarchy identity exceeds bounds.");
                    if (i + 1 < nodes.Length && !ReferenceEquals(parents[i], nodes[i + 1]))
                        throw new InvalidOperationException("WorldZone hierarchy changed during traversal.");
                }
                if (!IsCurrent()) throw new InvalidOperationException("WorldZone hierarchy changed during capture.");
            }
            internal bool IsCurrent()
            {
                for (int i = 0; i < nodes.Length; i++)
                    if (nodes[i] == null || !ReferenceEquals(nodes[i].parent, parents[i]) ||
                        !string.Equals(nodes[i].name, names[i], StringComparison.Ordinal) || nodes[i].GetSiblingIndex() != siblings[i]) return false;
                return true;
            }
            internal ulong AddHash(ulong hash)
            {
                hash = AddNumber(hash, (uint)(nodes.Length - 1));
                // The supplied root is a local anchor, not part of a portable relative key.
                for (int i = nodes.Length - 2; i >= 0; i--) hash = AddString(AddNumber(hash, (uint)siblings[i]), names[i]);
                return hash;
            }
        }

        private static ulong AddNumber(ulong hash, uint value)
        {
            for (int i = 0; i < 4; i++) { hash = (hash ^ (byte)value) * HashPrime; value >>= 8; }
            return hash;
        }
        private static ulong AddString(ulong hash, string value)
        {
            hash = AddNumber(hash, (uint)value.Length);
            foreach (char character in value)
            { hash = (hash ^ (byte)character) * HashPrime; hash = (hash ^ (byte)(character >> 8)) * HashPrime; }
            return hash;
        }

        private sealed class Identity<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly Identity<T> Instance = new Identity<T>();
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) => RuntimeHelpers.GetHashCode(value);
        }
    }

    internal sealed class WorldZoneColliderTarget
    {
        internal readonly Collider2D Collider;
        internal readonly bool Enabled;
        internal WorldZoneColliderTarget(Collider2D collider, bool enabled) { Collider = collider; Enabled = enabled; }
    }

    internal sealed class WorldZoneSnapshotProjection
    {
        private readonly WorldZoneSnapshotState owner;
        private readonly bool[] expected;
        private bool valid = true;
        internal IList<WorldZoneColliderTarget> Targets { get; }
        // Zones in row order, for the membership install. TryPrepare has
        // already matched each offer to the row at its index.
        internal IList<WorldZone> Zones => owner.RowZones();
        internal WorldZoneSnapshotProjection(WorldZoneSnapshotState owner, IList<WorldZoneColliderTarget> targets, bool[] expected)
        {
            if (owner == null || !owner.IsSchemaCurrent())
                throw new InvalidOperationException("ZoneNav WorldZone record coverage is unavailable.");
            this.owner = owner; this.expected = (bool[])expected.Clone(); Targets = new List<WorldZoneColliderTarget>(targets).AsReadOnly();
        }
        internal bool IsCurrent()
        {
            if (!valid || !owner.IsSchemaCurrent()) return false;
            try
            {
                // Per-target checks retain exact captured owners/identities and
                // staged bits without allocating component queries. Newly added
                // or reordered uncached components require IsComplete at the
                // enclosing phase boundaries; original targets never retarget.
                if (!owner.IsSchemaCurrent() || !owner.IsLifetimeCurrent()) return Invalidate();
                for (int i = 0; i < Targets.Count; i++)
                    if (Targets[i].Collider.enabled != expected[i]) return Invalidate();
                return (owner.IsSchemaCurrent() && owner.IsLifetimeCurrent()) || Invalidate();
            }
            catch (Exception) { return Invalidate(); }
        }
        internal bool IsComplete()
        {
            if (!valid || !owner.IsSchemaCurrent()) return false;
            try
            {
                // Current component discovery precedes final staged bit proof.
                return (owner.IsSchemaCurrent() && owner.IsLayoutCurrent() && IsCurrent() && owner.IsSchemaCurrent()) || Invalidate();
            }
            catch (Exception) { return Invalidate(); }
        }
        internal bool TryExpect(WorldZoneColliderTarget target)
        {
            if (target == null || !IsCurrent()) return false;
            for (int i = 0; i < Targets.Count; i++)
                if (ReferenceEquals(Targets[i], target)) { expected[i] = target.Enabled; return true; }
            return false;
        }
        private bool Invalidate() { valid = false; return false; }
    }
}
