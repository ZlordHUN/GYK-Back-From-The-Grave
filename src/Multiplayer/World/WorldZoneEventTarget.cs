using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Live WorldZone events contain an ID, not an instance. Capture one unique
    // current native zone and its actual ordered collider write sets without
    // the native active-ancestor lookup or any enabled-state reads. World/save/
    // session ownership remains the enclosing receiver's concern.
    internal sealed class WorldZoneEventTarget
    {
        internal const int MaxWorldZones = 1024;
        internal const int MaxColliders = 4096;
        internal readonly WorldZone Zone;
        internal readonly GameObject GameObject;

        private static readonly FieldInfo RegistryField = typeof(WorldZone).GetField(
            "_all_zones", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo CollidersField = typeof(WorldZone).GetField(
            "_colliders", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private readonly List<WorldZone> registry;
        private readonly WorldZone[] zones;
        private readonly GameObject[] objects;
        private readonly string[] ids;
        private readonly List<Collider2D> colliderRegistry;
        private readonly Collider2D[] cachedColliders;
        private readonly Collider2D[] rootColliders;
        private bool valid = true;

        private WorldZoneEventTarget(List<WorldZone> registry, WorldZone[] zones,
            GameObject[] objects, string[] ids, WorldZone zone, GameObject gameObject,
            List<Collider2D> colliderRegistry, Collider2D[] cachedColliders, Collider2D[] rootColliders)
        {
            this.registry = registry;
            this.zones = zones;
            this.objects = objects;
            this.ids = ids;
            this.colliderRegistry = colliderRegistry;
            this.cachedColliders = cachedColliders;
            this.rootColliders = rootColliders;
            Zone = zone;
            GameObject = gameObject;
        }

        internal static bool TryCapture(string id, out WorldZoneEventTarget target)
        {
            target = null;
            try
            {
                if (string.IsNullOrEmpty(id) || RegistryField == null || CollidersField == null ||
                    RegistryField.FieldType != typeof(List<WorldZone>) ||
                    CollidersField.FieldType != typeof(List<Collider2D>)) return false;
                var registry = RegistryField.GetValue(null) as List<WorldZone>;
                if (registry == null || registry.Count < 1 || registry.Count > MaxWorldZones) return false;
                WorldZone[] zones = registry.ToArray();
                if (zones.Length < 1 || zones.Length > MaxWorldZones) return false;
                var objects = new GameObject[zones.Length];
                var ids = new string[zones.Length];
                WorldZone selected = null;
                GameObject selectedObject = null;
                for (int i = 0; i < zones.Length; i++)
                {
                    WorldZone zone = zones[i];
                    if (zone == null) return false;
                    objects[i] = zone.gameObject;
                    ids[i] = zone.id;
                    if (objects[i] == null) return false;
                    if (!string.Equals(ids[i], id, StringComparison.Ordinal)) continue;
                    if (!ReferenceEquals(selected, null) && !ReferenceEquals(selected, zone)) return false;
                    selected = zone;
                    selectedObject = objects[i];
                }
                if (selected == null || selectedObject == null) return false;
                for (int i = 0; i < zones.Length; i++)
                    if (ReferenceEquals(objects[i], selectedObject) && !ReferenceEquals(zones[i], selected)) return false;

                var colliderRegistry = CollidersField.GetValue(selected) as List<Collider2D>;
                // A null native cache is uninitialized, not an empty write set.
                if (colliderRegistry == null || colliderRegistry.Count > MaxColliders) return false;
                Collider2D[] cachedColliders = colliderRegistry.ToArray();
                if (cachedColliders.Length > MaxColliders || !AreLive(cachedColliders)) return false;
                // Native GetComponents allocates before its result can be capped.
                Collider2D[] rootColliders = selected.GetComponents<Collider2D>();
                if (rootColliders == null || rootColliders.Length > MaxColliders - cachedColliders.Length ||
                    !AreLive(rootColliders)) return false;

                var captured = new WorldZoneEventTarget(registry, zones, objects, ids, selected,
                    selectedObject, colliderRegistry, cachedColliders, rootColliders);
                if (!captured.IsCurrent()) return false;
                target = captured;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool IsCurrent()
        {
            if (!valid) return false;
            try
            {
                if (!RegistryIsCurrent()) return Invalidate();
                for (int i = 0; i < zones.Length; i++)
                    if (!ReferenceEquals(zones[i].gameObject, objects[i])) return Invalidate();
                if (!CachedCollidersAreCurrent()) return Invalidate();
                Collider2D[] currentRoots = Zone.GetComponents<Collider2D>();
                if (currentRoots == null || currentRoots.Length != rootColliders.Length) return Invalidate();
                for (int i = 0; i < rootColliders.Length; i++)
                    if (rootColliders[i] == null || !ReferenceEquals(currentRoots[i], rootColliders[i])) return Invalidate();

                // The final passive pass follows every callback-capable native
                // read. It catches registry/cache mutation by a late getter,
                // without another gameObject or component query. This is an
                // exact observed lifetime proof, not an atomic native scene lock.
                if (!RegistryIsCurrent() || !CachedCollidersAreCurrent()) return Invalidate();
                return true;
            }
            catch (Exception) { return Invalidate(); }
        }

        // Producer-only result proof: completing Enable/Disable must have left
        // BOTH native write sets at the requested value, including aliases.
        // Empty sets remain legitimate operations, not inferred no-ops. Complete
        // topology discovery precedes scalar reads; never query components after
        // those values were checked. This is not a membership/effect receipt.
        internal bool IsCurrentWithEnabledState(bool enabled)
        {
            if (!IsCurrent()) return false;
            try
            {
                foreach (Collider2D collider in cachedColliders)
                    if (collider.enabled != enabled) return false;
                foreach (Collider2D collider in rootColliders)
                    if (collider.enabled != enabled) return false;
                if (!RegistryIsCurrent() || !CachedCollidersAreCurrent() || !AreLive(rootColliders)) return Invalidate();
                return true;
            }
            catch (Exception) { return false; }
        }

        private bool RegistryIsCurrent()
        {
            if (!ReferenceEquals(RegistryField.GetValue(null), registry) || registry.Count != zones.Length) return false;
            for (int i = 0; i < zones.Length; i++)
                if (zones[i] == null || objects[i] == null || !ReferenceEquals(registry[i], zones[i]) ||
                    !string.Equals(zones[i].id, ids[i], StringComparison.Ordinal)) return false;
            return ReferenceEquals(RegistryField.GetValue(null), registry) && registry.Count == zones.Length;
        }

        private bool CachedCollidersAreCurrent()
        {
            if (!ReferenceEquals(CollidersField.GetValue(Zone), colliderRegistry) ||
                colliderRegistry.Count != cachedColliders.Length) return false;
            for (int i = 0; i < cachedColliders.Length; i++)
                if (cachedColliders[i] == null || !ReferenceEquals(colliderRegistry[i], cachedColliders[i])) return false;
            return true;
        }

        private static bool AreLive(Collider2D[] colliders)
        {
            for (int i = 0; i < colliders.Length; i++) if (colliders[i] == null) return false;
            return true;
        }

        private bool Invalidate() { valid = false; return false; }
    }
}
