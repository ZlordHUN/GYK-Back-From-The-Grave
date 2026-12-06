using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The slot book (decision 97, slice d-floor2b3): each floor mob gets one slot index per spawner, kept
    // for as long as the mob stays in that spawner's list. A slot is never the mob's list position, because
    // native death removes a mob from the list and shifts every later position. A mob the book has not seen
    // takes the lowest index no listed mob holds. A mob that leaves the list frees its index. An emptied list
    // restarts the indices. No Unity type lives here. Objects are compared by identity.
    internal sealed class DungeonSlotBook
    {
        internal static readonly DungeonSlotBook Shared = new DungeonSlotBook();

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class SpawnerSlots
        {
            internal readonly Dictionary<object, int> ByMob = new Dictionary<object, int>(ReferenceComparer.Instance);
        }

        // Keyed weakly by spawner, so a spawner that is destroyed takes its slots with it.
        private readonly ConditionalWeakTable<object, SpawnerSlots> spawners = new ConditionalWeakTable<object, SpawnerSlots>();

        private SpawnerSlots StateOf(object spawner) => spawners.GetValue(spawner, key => new SpawnerSlots());

        private static bool ContainsSame(IList<object> listed, object mob)
        {
            foreach (object item in listed)
                if (ReferenceEquals(item, mob)) return true;
            return false;
        }

        // Frees the index of every mob that is no longer listed, so an emptied or refilled list restarts.
        private static void Prune(SpawnerSlots state, IList<object> listed)
        {
            var present = new HashSet<object>(listed, ReferenceComparer.Instance);
            var gone = new List<object>();
            foreach (object mob in state.ByMob.Keys)
                if (!present.Contains(mob)) gone.Add(mob);
            foreach (object mob in gone) state.ByMob.Remove(mob);
        }

        /// <summary>
        /// The slot of one listed mob, for a capture. A known mob keeps its index. An unknown mob takes the
        /// lowest index no listed mob holds. False when the spawner would need an index above maxSlot: the
        /// capture is refused then, never wrapped.
        /// </summary>
        internal bool TrySlot(object spawner, IList<object> listed, object mob, int maxSlot, out int slot)
        {
            slot = -1;
            if (spawner == null || listed == null || mob == null || maxSlot < 0 || !ContainsSame(listed, mob)) return false;
            SpawnerSlots state = StateOf(spawner);
            Prune(state, listed);
            if (state.ByMob.TryGetValue(mob, out int known))
            {
                slot = known;
                return true;
            }
            var used = new HashSet<int>(state.ByMob.Values);
            for (int candidate = 0; candidate <= maxSlot; candidate++)
            {
                if (used.Contains(candidate)) continue;
                state.ByMob[mob] = candidate;
                slot = candidate;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Records a slot for a mob that is about to be linked to the spawner, when its slot is free and the
        /// mob holds no slot yet. Does not change the list.
        /// </summary>
        internal bool TryRecord(object spawner, IList<object> listed, object mob, int slot, int maxSlot)
        {
            if (spawner == null || listed == null || mob == null || slot < 0 || slot > maxSlot) return false;
            SpawnerSlots state = StateOf(spawner);
            Prune(state, listed);
            if (state.ByMob.ContainsKey(mob) || new HashSet<int>(state.ByMob.Values).Contains(slot)) return false;
            state.ByMob[mob] = slot;
            return true;
        }

        /// <summary>The recorded slot of a listed mob, if the book holds one.</summary>
        internal bool TryGet(object spawner, object mob, out int slot)
        {
            slot = -1;
            SpawnerSlots state;
            return spawner != null && mob != null && spawners.TryGetValue(spawner, out state) &&
                state.ByMob.TryGetValue(mob, out slot);
        }
    }
}
