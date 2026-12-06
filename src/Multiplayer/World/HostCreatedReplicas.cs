using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A receiver's record of the exact object it installed for one host-issued creation
    /// generation of a unique id. A craft baseline row names a station the host created in
    /// this session by that generation, and the row is admissible only for the object the
    /// host's own frame installed under the id for it. A generation this machine merely
    /// holds, an older one, or one a removal retired never stands in for that install.
    /// </summary>
    internal sealed class HostCreatedReplicas
    {
        private const int SweepFloor = 1024;

        private sealed class Pin
        {
            internal readonly uint Generation;
            // Weak: a destroyed replica is not kept alive by its record.
            internal readonly WeakReference<WorldGameObject> Installed;

            internal Pin(uint generation, WorldGameObject installed)
            {
                Generation = generation;
                Installed = new WeakReference<WorldGameObject>(installed);
            }
        }

        private readonly Dictionary<long, Pin> byUniqueId = new Dictionary<long, Pin>();
        private int sweptAt;

        // Binds a generation to the object a host-attested install registered under the id. The
        // base generation belongs to every saved object and is no creation, so it is never bound.
        internal void Note(long uniqueId, uint generation, WorldGameObject installed)
        {
            if (uniqueId <= 0L || generation <= 1U || ReferenceEquals(installed, null)) return;
            byUniqueId[uniqueId] = new Pin(generation, installed);
            // The table stays near the count of live replicas. Sweeping only at twice the size of
            // the last sweep keeps the work per note constant.
            if (byUniqueId.Count >= Math.Max(SweepFloor, sweptAt * 2)) DropCollected();
        }

        // The object installed for exactly the generation held now, or null: another
        // generation, a generation only noted, or a replica since collected.
        internal WorldGameObject InstalledFor(long uniqueId, uint liveGeneration)
        {
            if (uniqueId <= 0L || !byUniqueId.TryGetValue(uniqueId, out Pin pin) ||
                pin.Generation != liveGeneration) return null;
            return pin.Installed.TryGetTarget(out WorldGameObject installed) ? installed : null;
        }

        internal void Clear()
        {
            byUniqueId.Clear();
            sweptAt = 0;
        }

        // The records held now, live replicas and those not yet swept alike.
        internal int Count => byUniqueId.Count;

        /// <summary>
        /// A baseline row's creation generation is agreement only when the receiver holds that
        /// same live generation, retains no removal at or above it, and the candidate is the
        /// exact object installed for it.
        /// </summary>
        internal static bool AdmitsGeneration(uint offeredGeneration, NativeWgoIncarnationEvidence held,
            WorldGameObject candidate)
        {
            return offeredGeneration > 1U && held.HasLiveIncarnation && held.LiveIncarnation == offeredGeneration &&
                !(held.HasRemovedIncarnation && held.RemovedIncarnation >= offeredGeneration) &&
                !ReferenceEquals(held.InstalledReplica, null) && ReferenceEquals(held.InstalledReplica, candidate);
        }

        private void DropCollected()
        {
            List<long> dead = null;
            foreach (KeyValuePair<long, Pin> pair in byUniqueId)
                if (!pair.Value.Installed.TryGetTarget(out _)) (dead ?? (dead = new List<long>())).Add(pair.Key);
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) byUniqueId.Remove(dead[i]);
            sweptAt = byUniqueId.Count;
        }
    }
}
