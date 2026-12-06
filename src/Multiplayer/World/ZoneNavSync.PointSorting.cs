using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        // Retain only intent and original ownership, never a child array or a
        // native script continuation. A fresh accepted enable/snapshot retries
        // presentation from the current subtree without replaying SetActive.
        private readonly Dictionary<GameObject, PendingPointSort> pendingPointSorts =
            new Dictionary<GameObject, PendingPointSort>();

        private sealed class PendingPointSort
        {
            internal ZoneEventTarget Native;
            internal ZoneSnapshotContext Context;
            internal List<GDPoint> Registry;
            internal GDPoint Point;
            internal GameObject Target;
            internal string Tag;

            internal bool IsCurrent() => Native != null && Native.IsCurrent() &&
                Context != null && Context.IsCurrent() && Point != null && Target != null &&
                ReferenceEquals(Point.gameObject, Target) &&
                string.Equals(Point.gd_tag, Tag, StringComparison.Ordinal) &&
                Registry != null && ReferenceEquals(WorldMap.gd_points, Registry) &&
                Registry.Count <= ZoneNavSnapshotCodec.MaxGDPoints && Registry.Contains(Point);
        }

        private void PrunePendingPointSorts()
        {
            if (pendingPointSorts.Count == 0) return;
            var stale = new List<GameObject>();
            foreach (var pending in pendingPointSorts)
                if (!pending.Value.IsCurrent()) stale.Add(pending.Key);
            foreach (var target in stale) pendingPointSorts.Remove(target);
        }

        private void ForgetPendingPointSort(GameObject target)
        {
            if (!ReferenceEquals(target, null)) pendingPointSorts.Remove(target);
        }

        private bool HasPendingPointSort(GDPoint point, GameObject target)
        {
            if (target == null || !pendingPointSorts.TryGetValue(target, out var pending)) return false;
            if (ReferenceEquals(pending.Point, point) && pending.IsCurrent()) return true;
            pendingPointSorts.Remove(target);
            return false;
        }

        private bool BeginPointSort(GDPoint point, GameObject target, ZoneSnapshotContext context)
        {
            if (point == null || target == null) return false;
            var pending = new PendingPointSort
            {
                Native = new ZoneEventTarget(), Context = context, Registry = WorldMap.gd_points,
                Point = point, Target = target, Tag = point.gd_tag
            };
            if (!pending.IsCurrent()) return false;
            if (pendingPointSorts.Count >= ZoneNavSnapshotCodec.MaxGDPoints && !pendingPointSorts.ContainsKey(target))
            {
                WarnZoneSnapshot("GDPoint sorting journal reached its finite point limit; enable presentation remains pending.");
                return false;
            }
            // A newer accepted operation on this target supersedes any older
            // attempt, even when the resulting activeSelf bit is unchanged.
            pendingPointSorts[target] = pending;
            return true;
        }

        private bool CompletePointSort(GameObject target, Func<bool> projectionCurrent)
        {
            if (target == null || !pendingPointSorts.TryGetValue(target, out var pending)) return false;
            bool valid = true;
            bool Current()
            {
                if (!valid) return false;
                // This is passive: authenticate the incoming operation around
                // the helper, not via a Steam query for every child component.
                if (GlobalRemoteApplyActive || !pending.IsCurrent() || !target.activeSelf ||
                    !pendingPointSorts.TryGetValue(target, out var current) || !ReferenceEquals(current, pending) ||
                    projectionCurrent == null || !projectionCurrent() || !pending.IsCurrent() || !target.activeSelf)
                { valid = false; return false; }
                return true;
            }
            try
            {
                if (GDPointSortRefresh.TryRefresh(target, Current) && Current())
                {
                    pendingPointSorts.Remove(target);
                    return true;
                }
            }
            catch (Exception) { }
            WarnZoneSnapshot("GDPoint child sorting deferred; a fresh accepted enable or snapshot may retry presentation without replaying activation.");
            return false;
        }
    }
}
