using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One shared container's identity and item counts at one moment (the crafter's before and after).</summary>
    internal sealed class CraftContainerSnapshot
    {
        public string ObjId = string.Empty;
        public Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>
    /// The game-side bindings the craft container delta needs and the portable tests cannot reach: the host's store, the
    /// shared containers of a station's zone, a container's counts and the zone of an object. The game binds them once
    /// the world sync starts (the same pattern as InventorySync.BindZoneTakeHeldProbe). With nothing bound every step
    /// refuses or does nothing, so no change is sent and none is applied.
    /// </summary>
    internal static class CraftContainerDeltaHooks
    {
        /// <summary>The host's container store. It also restores a refused change on the crafter's copies.</summary>
        internal static ICraftContainerStore Store;
        /// <summary>The admitted shared containers in a station's zone (the station included when it is one).</summary>
        internal static Func<long, IList<long>> SharedContainersOf;
        /// <summary>One container's object id and counts now, or null when it cannot be seen.</summary>
        internal static Func<long, CraftContainerSnapshot> Capture;
        /// <summary>The zone id of one object, or null.</summary>
        internal static Func<long, string> ZoneOf;

        internal static bool IsBound => Store != null && SharedContainersOf != null && Capture != null && ZoneOf != null;

        internal static void Clear()
        {
            Store = null;
            SharedContainersOf = null;
            Capture = null;
            ZoneOf = null;
        }

        /// <summary>Restores the exact inverse of a refused change on the crafter's local copies.</summary>
        internal static bool RestoreLocal(IList<CraftContainerEntry> inverse)
        {
            if (Store == null) return false;
            return CraftContainerDeltaHostCore.ApplyAll(Store, inverse);
        }
    }
}
