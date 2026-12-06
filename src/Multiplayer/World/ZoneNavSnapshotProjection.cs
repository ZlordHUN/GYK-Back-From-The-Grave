using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Staged proof of one prepared known-zone list and the activeSelf bits of
    /// every captured GDPoint, including untouched fallback extras, plus the
    /// complete prepared WorldZone collider bits. This does
    /// not certify effective hierarchy visibility, zone scripts, achievements,
    /// WorldZone membership/totems, teleport controls, or an applied-baseline receipt.
    /// Native callbacks are invoked by the adapter, never by this proof.
    /// </summary>
    internal sealed class ZoneNavSnapshotProjection
    {
        private readonly ZoneNavSnapshotState native;
        private readonly string[] preparedZones;
        private readonly GameObject[] gameObjects;
        private readonly bool[] expectedEnabled;
        private readonly HashSet<ZoneNavPointTarget> targets;
        private readonly WorldZoneSnapshotProjection worldZones;
        // Row-ordered world zones for the membership install; never a new capture.
        internal WorldZoneSnapshotProjection WorldZones => worldZones;
        private string[] expectedZones;
        private bool valid = true;
        private bool knownZonesPublished;

        internal ZoneNavSnapshotProjection(ZoneNavSnapshotState native, ZoneNavSnapshotPlan plan,
            string[] originalZones, GameObject[] gameObjects, bool[] originalEnabled)
        {
            if (native == null || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage is unavailable.");
            this.native = native;
            expectedZones = (string[])originalZones.Clone();
            preparedZones = new string[plan.KnownZones.Count];
            plan.KnownZones.CopyTo(preparedZones, 0);
            this.gameObjects = (GameObject[])gameObjects.Clone();
            expectedEnabled = (bool[])originalEnabled.Clone();
            targets = new HashSet<ZoneNavPointTarget>(plan.Points);
            worldZones = plan.WorldZones;
        }

        /// <summary>
        /// No Steam query, native lookup/setter, definition resolution or UI call.
        /// An observed mismatch permanently invalidates this proof; restoring
        /// values later cannot make this same application attempt current again.
        /// </summary>
        public bool IsCurrent()
        {
            if (!valid || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return false;
            try
            {
                if (worldZones == null || !worldZones.IsCurrent() ||
                    !native.IsLifetimeCurrent() || native.Zones.Count != expectedZones.Length)
                    return Invalidate();
                for (int i = 0; i < expectedZones.Length; i++)
                    if (!string.Equals(native.Zones[i], expectedZones[i], StringComparison.Ordinal))
                        return Invalidate();
                for (int i = 0; i < gameObjects.Length; i++)
                    if (gameObjects[i] == null || gameObjects[i].activeSelf != expectedEnabled[i])
                        return Invalidate();
                return ZoneNavSnapshotCodec.EnsureWireFieldCoverage();
            }
            catch (Exception) { return Invalidate(); }
        }

        // Rediscover component topology at application phase/receipt boundaries,
        // not once per changed collider or child sorter. Within a phase, exact
        // captured references/cache/hierarchy and all staged bits remain checked.
        public bool IsComplete()
        {
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || !IsCurrent() || !worldZones.IsComplete() ||
                !IsCurrent() || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return Invalidate();
            return true;
        }

        /// <summary>
        /// Publish only the prepared ordered known-zone union. All capacity and
        /// expectation storage was allocated before the adapter's final guard;
        /// the publication itself has no allocation or callback boundary.
        /// </summary>
        public bool PublishKnownZones()
        {
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || knownZonesPublished || !IsCurrent()) return false;
            if (native.Zones.Capacity < preparedZones.Length) return Invalidate();
            native.Zones.Clear();
            native.Zones.AddRange(preparedZones);
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return Invalidate();
            expectedZones = preparedZones;
            knownZonesPublished = true;
            return true;
        }

        /// <summary>
        /// Advance the expected bits for exactly one prepared target. The caller
        /// must immediately perform that target's SetActive, with no intervening
        /// guard/callback, then check IsCurrent before any next native operation.
        /// Repeated ordinal references and distinct points sharing a GameObject
        /// must advance together; conflicting prepared writes already reject.
        /// </summary>
        public bool TryExpectPoint(ZoneNavPointTarget target)
        {
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || !knownZonesPublished || target == null || !targets.Contains(target) || !IsCurrent()) return false;
            bool found = false;
            for (int i = 0; i < gameObjects.Length; i++)
            {
                if (!ReferenceEquals(gameObjects[i], target.GameObject)) continue;
                expectedEnabled[i] = target.Enabled;
                found = true;
            }
            // Plans minted by native.TryPrepare always refer to a captured
            // object. Fail closed if an invalid internal plan violates that.
            return found || Invalidate();
        }

        private bool Invalidate()
        {
            valid = false;
            return false;
        }
    }
}
