using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The live point event carries only a tag. Resolve it without the native
    // active-ancestor lookup, and retain a bounded exact registry proof before
    // the caller performs any callback-capable authorization or native work.
    // World/save/session ownership remains the enclosing receiver's concern.
    internal sealed class GDPointEventTarget
    {
        internal readonly GDPoint Point;
        internal readonly GameObject GameObject;

        private readonly List<GDPoint> registry;
        private readonly GDPoint[] points;
        private readonly GameObject[] objects;
        private readonly string[] tags;
        private bool valid = true;

        private GDPointEventTarget(List<GDPoint> registry, GDPoint[] points,
            GameObject[] objects, string[] tags, GDPoint point, GameObject gameObject)
        {
            this.registry = registry;
            this.points = points;
            this.objects = objects;
            this.tags = tags;
            Point = point;
            GameObject = gameObject;
        }

        internal static bool TryCapture(string tag, out GDPointEventTarget target)
        {
            target = null;
            try
            {
                if (string.IsNullOrEmpty(tag)) return false;
                List<GDPoint> registry = WorldMap.gd_points;
                if (registry == null || registry.Count < 1 || registry.Count > ZoneNavSnapshotCodec.MaxGDPoints) return false;
                GDPoint[] points = registry.ToArray();
                if (points.Length < 1 || points.Length > ZoneNavSnapshotCodec.MaxGDPoints) return false;
                var objects = new GameObject[points.Length];
                var tags = new string[points.Length];
                GDPoint selected = null;
                GameObject selectedObject = null;
                for (int i = 0; i < points.Length; i++)
                {
                    GDPoint point = points[i];
                    if (point == null) return false;
                    objects[i] = point.gameObject;
                    tags[i] = point.gd_tag;
                    if (objects[i] == null) return false;
                    if (!string.Equals(tags[i], tag, StringComparison.Ordinal)) continue;
                    if (!ReferenceEquals(selected, null) && !ReferenceEquals(selected, point)) return false;
                    selected = point;
                    selectedObject = objects[i];
                }
                if (selected == null || selectedObject == null) return false;
                for (int i = 0; i < points.Length; i++)
                    if (ReferenceEquals(objects[i], selectedObject) && !ReferenceEquals(points[i], selected)) return false;

                var captured = new GDPointEventTarget(registry, points, objects, tags, selected, selectedObject);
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
                if (!ReferenceEquals(WorldMap.gd_points, registry) || registry.Count != points.Length) return Invalidate();
                for (int i = 0; i < points.Length; i++)
                    if (points[i] == null || objects[i] == null || !ReferenceEquals(registry[i], points[i]) ||
                        !ReferenceEquals(points[i].gameObject, objects[i]) ||
                        !string.Equals(points[i].gd_tag, tags[i], StringComparison.Ordinal)) return Invalidate();
                // Recheck passive registry facts after all native object reads:
                // a late getter must not replace/retag an earlier row unnoticed.
                // No second gameObject query here; this is not an atomic lock
                // against arbitrary native reentrancy or concurrent mutation.
                if (!ReferenceEquals(WorldMap.gd_points, registry) || registry.Count != points.Length) return Invalidate();
                for (int i = 0; i < points.Length; i++)
                    if (points[i] == null || objects[i] == null || !ReferenceEquals(registry[i], points[i]) ||
                        !string.Equals(points[i].gd_tag, tags[i], StringComparison.Ordinal)) return Invalidate();
                if (!ReferenceEquals(WorldMap.gd_points, registry) || registry.Count != points.Length) return Invalidate();
                return true;
            }
            catch (Exception) { return Invalidate(); }
        }

        private bool Invalidate() { valid = false; return false; }
    }
}
