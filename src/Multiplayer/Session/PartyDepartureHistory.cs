using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-authored, session-scoped departure heads for the party currently
    /// published by a <see cref="PartyPublishedHeadChain"/>. The retained
    /// character table is campaign data; this small history is only the host's
    /// authenticated view of when retained owners left this session.
    /// </summary>
    public sealed class PartyDepartureHistory
    {
        private readonly SortedDictionary<ulong, ulong> removedAt =
            new SortedDictionary<ulong, ulong>();
        private ulong[] lastInstalledRoster;
        private ulong lastInstalledHead;

        /// <summary>The maximum removal records a baseline can carry.</summary>
        public const int Capacity = PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords;

        /// <summary>Number of departure records currently retained.</summary>
        public int Count => removedAt.Count;

        /// <summary>
        /// Build the sorted removal snapshot for a candidate accepted head without
        /// changing this history. Every active owner must have a retained record;
        /// otherwise the roster is incomplete and no leave can be inferred.
        /// </summary>
        public bool TryPreview(ulong headRevision,
            IList<PartyCheckpointMember> retained,
            IList<ulong> roster,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            return TryBuild(headRevision, retained, roster, allowOlderPreview: true,
                out removals, out _, out _);
        }

        /// <summary>
        /// Commit the same candidate described by <see cref="TryPreview"/> and
        /// remember its roster only after the candidate has been accepted.
        /// A same-head candidate may keep or widen the roster; it cannot narrow it.
        /// </summary>
        public bool Commit(ulong headRevision,
            IList<PartyCheckpointMember> retained,
            IList<ulong> roster)
        {
            if (!TryBuild(headRevision, retained, roster, allowOlderPreview: false,
                    out _, out SortedDictionary<ulong, ulong> next,
                    out ulong[] copiedRoster))
                return false;
            removedAt.Clear();
            foreach (KeyValuePair<ulong, ulong> item in next)
                removedAt.Add(item.Key, item.Value);
            lastInstalledRoster = copiedRoster;
            lastInstalledHead = headRevision;
            return true;
        }

        /// <summary>Copy the exact sorted removal history without exposing storage.</summary>
        public bool TryCopySnapshot(out KeyValuePair<ulong, ulong>[] removals)
        {
            return TryCopySnapshot(ulong.MaxValue, out removals);
        }

        /// <summary>Copy removal claims made no later than the requested head.</summary>
        public bool TryCopySnapshot(ulong headRevision,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            if (removedAt.Count > Capacity) return false;
            int count = 0;
            foreach (KeyValuePair<ulong, ulong> item in removedAt)
                if (item.Value <= headRevision) count++;
            var copy = new KeyValuePair<ulong, ulong>[count];
            int index = 0;
            foreach (KeyValuePair<ulong, ulong> item in removedAt)
                if (item.Value <= headRevision) copy[index++] = item;
            removals = copy;
            return true;
        }

        internal void Reset()
        {
            removedAt.Clear();
            lastInstalledRoster = null;
            lastInstalledHead = 0UL;
        }

        private bool TryBuild(ulong headRevision,
            IList<PartyCheckpointMember> retained,
            IList<ulong> roster,
            bool allowOlderPreview,
            out KeyValuePair<ulong, ulong>[] removals,
            out SortedDictionary<ulong, ulong> next,
            out ulong[] copiedRoster)
        {
            removals = null;
            next = null;
            copiedRoster = null;
            if (headRevision == 0UL || retained == null || roster == null ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(roster.Count) ||
                retained.Count > PartyCheckpointLoadPolicy.MaxRetainedMembers ||
                removedAt.Count > Capacity)
                return false;

            var active = new ulong[roster.Count];
            for (int index = 0; index < active.Length; index++)
            {
                ulong actor = roster[index];
                if (actor == 0UL || (index > 0 && actor <= roster[index - 1]))
                    return false;
                active[index] = actor;
            }
            if (lastInstalledHead != 0UL)
            {
                if (headRevision < lastInstalledHead)
                    return allowOlderPreview && TryCopySnapshot(headRevision,
                        out removals);
                if (headRevision == lastInstalledHead &&
                    !IsSameOrWider(lastInstalledRoster, active))
                    return false;
            }

            var retainedIds = new SortedSet<ulong>();
            for (int index = 0; index < retained.Count; index++)
            {
                PartyCheckpointMember member = retained[index];
                if (member == null || member.SteamId == 0UL ||
                    !retainedIds.Add(member.SteamId))
                    return false;
            }
            for (int index = 0; index < active.Length; index++)
                if (!retainedIds.Contains(active[index])) return false;

            var merged = new SortedDictionary<ulong, ulong>();
            foreach (KeyValuePair<ulong, ulong> item in removedAt)
            {
                // A history from a newer head is not a claim for this older view.
                if (item.Value <= headRevision) merged[item.Key] = item.Value;
            }

            if (lastInstalledRoster != null)
            {
                for (int index = 0; index < lastInstalledRoster.Length; index++)
                {
                    ulong actor = lastInstalledRoster[index];
                    if (Array.BinarySearch(active, actor) >= 0) continue;
                    if (!retainedIds.Contains(actor)) return false;
                    // Leaving again after a return moves the timestamp to this head.
                    merged[actor] = headRevision;
                }
            }

            foreach (ulong actor in retainedIds)
            {
                if (Array.BinarySearch(active, actor) >= 0 || merged.ContainsKey(actor))
                    continue;
                merged.Add(actor, headRevision);
            }
            if (merged.Count > Capacity) return false;

            var snapshot = new KeyValuePair<ulong, ulong>[merged.Count];
            int write = 0;
            foreach (KeyValuePair<ulong, ulong> item in merged)
                snapshot[write++] = item;
            removals = snapshot;
            next = merged;
            copiedRoster = active;
            return true;
        }

        private static bool IsSameOrWider(ulong[] previous, ulong[] current)
        {
            if (previous == null) return true;
            int currentIndex = 0;
            for (int index = 0; index < previous.Length; index++)
            {
                while (currentIndex < current.Length &&
                    current[currentIndex] < previous[index]) currentIndex++;
                if (currentIndex >= current.Length ||
                    current[currentIndex] != previous[index]) return false;
                currentIndex++;
            }
            return true;
        }
    }
}
