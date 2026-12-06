using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Portable part of the receiver's membership install. It turns the host's
    // sorted member ids into one list per zone, resolved on this machine. It
    // calls no native method, so it cannot run a callback or add a component.
    internal sealed class WorldZoneMembershipPlan<T> where T : class
    {
        private readonly List<IList<T>> members;

        // Member ids this receiver does not hold. Each is skipped once.
        internal int Skipped { get; }

        internal IList<IList<T>> Members => members;

        private WorldZoneMembershipPlan(List<IList<T>> members, int skipped)
        {
            this.members = members;
            Skipped = skipped;
        }

        // zoneMemberIds is in zone-row order. Each zone's ids must be strictly
        // ascending and positive, and no id may appear in two zones. A null list
        // marks an omitted zone: its row is null and the receiver keeps its own
        // membership. Any other malformed input is refused whole.
        internal static bool TryBuild(IList<IList<long>> zoneMemberIds, Func<long, T> resolve,
            out WorldZoneMembershipPlan<T> plan)
        {
            plan = null;
            if (zoneMemberIds == null || resolve == null) return false;
            var owners = new HashSet<long>();
            var rows = new List<IList<T>>(zoneMemberIds.Count);
            int skipped = 0;
            foreach (IList<long> ids in zoneMemberIds)
            {
                if (ids == null) { rows.Add(null); continue; }
                var row = new List<T>(ids.Count);
                long previous = 0;
                foreach (long id in ids)
                {
                    if (id <= previous || !owners.Add(id)) return false;
                    previous = id;
                    T wgo = resolve(id);
                    if (wgo == null) { skipped++; continue; }
                    row.Add(wgo);
                }
                rows.Add(row);
            }
            plan = new WorldZoneMembershipPlan<T>(rows, skipped);
            return true;
        }
    }
}
