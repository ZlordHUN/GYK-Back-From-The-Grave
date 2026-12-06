using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One reference-counted set of shared containers that this game holds out of its own inventory snapshots
    /// (part a of the craft slice). Placement holds (<see cref="ZoneTakeHoldTable"/>) and craft holds
    /// (<c>CraftContainerHoldTable</c>) both write here, so the one bound snapshot probe
    /// (<c>InventorySync.BindZoneTakeHeldProbe</c>) answers for both. Pure: no game types.
    /// </summary>
    internal sealed class SharedContainerHoldRegistry
    {
        /// <summary>The registry the production tables share. Tests make their own instances.</summary>
        internal static readonly SharedContainerHoldRegistry Production = new SharedContainerHoldRegistry();

        private readonly Dictionary<long, int> counts = new Dictionary<long, int>();

        internal int Count => counts.Count;

        internal void Add(long containerUniqueId)
        {
            counts.TryGetValue(containerUniqueId, out int count);
            counts[containerUniqueId] = count + 1;
        }

        internal void Release(long containerUniqueId)
        {
            if (!counts.TryGetValue(containerUniqueId, out int count)) return;
            if (count <= 1) counts.Remove(containerUniqueId);
            else counts[containerUniqueId] = count - 1;
        }

        internal bool IsHeld(long containerUniqueId) => counts.ContainsKey(containerUniqueId);
    }
}
