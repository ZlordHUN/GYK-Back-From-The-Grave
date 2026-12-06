using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Runtime occupancy of independently scoped dungeon floors. Each admitted
    // player occupies floors by Steam id; a floor level is the only floor key.
    // This file has no game types. Callers pass the authenticated Steam id and
    // transport session. Every change applies only to that actor's own
    // occupancy. Nothing here saves, loads or unloads a floor; the transition
    // files ask MayUnloadFloor before they save or unload one.
    //
    // The host is the authority: it admits members, records entries it approves,
    // and sends the whole occupancy to members, who copy it with ApplyHostOccupancy.
    // The ledger is released per peer through PeerSessionReleaseHub.
    internal sealed class DungeonOccupancyLedger : IPeerSessionRecords
    {
        internal static readonly DungeonOccupancyLedger Shared = new DungeonOccupancyLedger();

        private readonly Dictionary<ulong, ulong> admittedSessions = new Dictionary<ulong, ulong>();
        private readonly Dictionary<int, HashSet<ulong>> occupants = new Dictionary<int, HashSet<ulong>>();
        // Per floor, the occupants in the order they arrived. A rejoin arrives again, at the end.
        private readonly Dictionary<int, List<ulong>> arrivals = new Dictionary<int, List<ulong>>();
        // Host-scoped monotonic tenure for each floor's current holder. A late snapshot from a holder's earlier
        // tenure stays distinguishable if the same Steam id becomes holder again.
        private sealed class HolderGenerationMark
        {
            internal ulong Holder;
            internal ulong Generation;
        }

        private readonly Dictionary<ulong, Dictionary<int, HolderGenerationMark>> holderGenerations =
            new Dictionary<ulong, Dictionary<int, HolderGenerationMark>>();
        private ulong lastHostOccupancyRevision;
        private ulong hostOccupancyAuthoritySteamId;
        private ulong hostOccupancySessionEpoch;

        internal readonly struct Actor
        {
            internal Actor(ulong steamId, ulong sessionId)
            {
                SteamId = steamId;
                SessionId = sessionId;
            }

            internal ulong SteamId { get; }
            internal ulong SessionId { get; }
        }

        /// <summary>One host snapshot row: an occupant plus the host's holder authority for that floor.</summary>
        internal readonly struct OccupancyEntry
        {
            internal OccupancyEntry(ulong steamId, int level, ulong holderSteamId, ulong holderGeneration)
            {
                SteamId = steamId;
                Level = level;
                HolderSteamId = holderSteamId;
                HolderGeneration = holderGeneration;
            }

            internal ulong SteamId { get; }
            internal int Level { get; }
            internal ulong HolderSteamId { get; }
            internal ulong HolderGeneration { get; }
        }

        /// <summary>Advances on every change to occupancy or admission. Lets the host notice a change to broadcast.</summary>
        internal ulong Revision { get; private set; }

        // Admission is recorded by the caller that has already authenticated
        // the player and session. A player admitted under another session is
        // refused rather than rebound.
        internal bool Admit(ulong steamId, ulong sessionId)
        {
            if (steamId == 0 || sessionId == 0) return false;
            if (admittedSessions.TryGetValue(steamId, out ulong current)) return current == sessionId;
            admittedSessions.Add(steamId, sessionId);
            Revision++;
            return true;
        }

        // Every admitted Steam id, in ascending order. Admission is not occupancy (see OccupantsOf).
        internal List<ulong> AdmittedSteamIds()
        {
            var ids = new List<ulong>(admittedSessions.Keys);
            ids.Sort();
            return ids;
        }

        internal bool IsAdmitted(Actor actor)
        {
            return actor.SteamId != 0 && actor.SessionId != 0 &&
                admittedSessions.TryGetValue(actor.SteamId, out ulong session) && session == actor.SessionId;
        }

        // Native loading runs one floor per machine. A floor that already has occupants
        // is not shared live here: each occupant draws its own copy. The holder (see
        // TryGetHolder) is the one that runs the party's copy of the floor.
        internal bool Enter(Actor actor, int floor)
        {
            if (!IsAdmitted(actor) || floor <= 0) return false;
            if (!occupants.TryGetValue(floor, out HashSet<ulong> set))
            {
                set = new HashSet<ulong>();
                occupants.Add(floor, set);
            }
            if (set.Add(actor.SteamId))
            {
                AddArrival(floor, actor.SteamId);
                Revision++;
                RefreshHolderGenerations();
            }
            return true;
        }

        // Removes only the authenticated actor from one floor.
        internal bool Exit(Actor actor, int floor)
        {
            if (!IsAdmitted(actor) || floor <= 0) return false;
            RemoveFrom(floor, actor.SteamId);
            return true;
        }

        // Death leaves every floor for the dying player only. Admission stays.
        internal bool Die(Actor actor)
        {
            if (!IsAdmitted(actor)) return false;
            RemoveEverywhere(actor.SteamId);
            return true;
        }

        // A disconnect ends the player's admission and occupancy for that session.
        // This is the runtime disconnect path: ReleasePeer calls it for an admitted peer.
        internal bool Disconnect(Actor actor)
        {
            if (!IsAdmitted(actor)) return false;
            RemoveEverywhere(actor.SteamId);
            admittedSessions.Remove(actor.SteamId);
            Revision++;
            return true;
        }

        // True when no occupant of this floor, other than the player who is
        // leaving it, is recorded on it. Occupants of other floors do not count.
        // A floor with no record may be saved and unloaded.
        internal bool MayUnloadFloor(int floor, ulong leavingSteamId)
        {
            if (!occupants.TryGetValue(floor, out HashSet<ulong> set)) return true;
            foreach (ulong steamId in set)
            {
                if (steamId != leavingSteamId) return false;
            }
            return true;
        }

        /// <summary>The occupants of one floor, in ascending Steam id. Empty when nobody stands on it.</summary>
        internal List<ulong> OccupantsOf(int floor)
        {
            var steamIds = new List<ulong>();
            if (occupants.TryGetValue(floor, out HashSet<ulong> set)) steamIds.AddRange(set);
            steamIds.Sort();
            return steamIds;
        }

        internal int Count(int floor)
        {
            return occupants.TryGetValue(floor, out HashSet<ulong> set) ? set.Count : 0;
        }

        internal bool IsOccupant(ulong steamId, int floor)
        {
            return occupants.TryGetValue(floor, out HashSet<ulong> set) && set.Contains(steamId);
        }

        /// <summary>
        /// True only after this member has copied a non-empty-revision occupancy snapshot from this host in this session.
        /// An empty local ledger before the first snapshot is unknown, not proof that a floor is empty.
        /// </summary>
        internal bool HasCurrentHostOccupancySnapshot(ulong hostSteamId, ulong sessionEpoch) =>
            hostSteamId != 0UL && sessionEpoch != 0UL &&
            hostOccupancyAuthoritySteamId == hostSteamId && hostOccupancySessionEpoch == sessionEpoch &&
            lastHostOccupancyRevision != 0UL;

        internal ulong CurrentHostOccupancyRevision(ulong hostSteamId, ulong sessionEpoch) =>
            hostOccupancyAuthoritySteamId == hostSteamId && hostOccupancySessionEpoch == sessionEpoch
                ? lastHostOccupancyRevision : 0UL;

        /// <summary>
        /// Death may save, unload, or respawn from a loaded floor only when the current host's occupancy is empty.
        /// The host reads its authoritative ledger. A member needs an authenticated current-host snapshot first.
        /// </summary>
        internal bool IsDeathFloorEmpty(int floor, ulong localActorSteamId, ulong hostSteamId, ulong sessionEpoch,
            bool localIsHost, ulong snapshotRevisionBeforeLeave = 0UL)
        {
            if (floor <= 0 || localActorSteamId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL) return false;
            if (localIsHost)
            {
                if (localActorSteamId != hostSteamId) return false;
            }
            else if (!HasCurrentHostOccupancySnapshot(hostSteamId, sessionEpoch) ||
                lastHostOccupancyRevision <= snapshotRevisionBeforeLeave)
            {
                return false;
            }
            return Count(floor) == 0;
        }

        /// <summary>
        /// The floor's holder: the host while the host is on the floor, otherwise the first
        /// earliest occupant still on the floor, in arrival order. A departure passes the role on,
        /// and a rejoin arrives again at the end. False when nobody is on the floor.
        /// </summary>
        internal bool TryGetHolder(int floor, ulong hostSteamId, out ulong holder)
        {
            return TryGetCurrentHolder(floor, hostSteamId, out holder);
        }

        /// <summary>
        /// The host's authoritative holder tenure for a floor. It advances only when that floor's actual holder changes,
        /// and it is advanced at each occupancy mutation so A→B→A cannot look like the original A tenure.
        /// </summary>
        internal ulong HolderGenerationOf(int floor, ulong hostSteamId)
        {
            if (floor <= 0 || hostSteamId == 0UL ||
                !TryGetCurrentHolder(floor, hostSteamId, out ulong holder)) return 0UL;
            if (hostOccupancyAuthoritySteamId == hostSteamId && hostOccupancySessionEpoch != 0UL)
            {
                // A member has no authority to infer a generation from its local view. Until a host snapshot installs
                // this exact holder, keep the chest lane closed for the floor.
                return holderGenerations.TryGetValue(hostSteamId, out Dictionary<int, HolderGenerationMark> mirrorFloors) &&
                    mirrorFloors.TryGetValue(floor, out HolderGenerationMark mirrorMark) && mirrorMark.Holder == holder
                    ? mirrorMark.Generation : 0UL;
            }
            if (!holderGenerations.TryGetValue(hostSteamId, out Dictionary<int, HolderGenerationMark> floors))
            {
                floors = new Dictionary<int, HolderGenerationMark>();
                holderGenerations.Add(hostSteamId, floors);
            }
            if (!floors.TryGetValue(floor, out HolderGenerationMark mark))
            {
                mark = new HolderGenerationMark { Holder = holder, Generation = 1UL };
                floors.Add(floor, mark);
            }
            else if (mark.Holder != holder)
            {
                mark.Holder = holder;
                mark.Generation = NextHolderGeneration(mark.Generation);
            }
            return mark.Generation;
        }

        private void AddArrival(int floor, ulong steamId)
        {
            List<ulong> order;
            if (!arrivals.TryGetValue(floor, out order))
            {
                order = new List<ulong>();
                arrivals.Add(floor, order);
            }
            order.Add(steamId);
        }

        private void RemoveArrival(int floor, ulong steamId)
        {
            List<ulong> order;
            if (!arrivals.TryGetValue(floor, out order)) return;
            order.Remove(steamId);
            if (order.Count == 0) arrivals.Remove(floor);
        }

        /// <summary>
        /// Every occupancy pair, ordered by floor and then by host arrival order. Each row carries the host's current
        /// holder and host-scoped tenure, so a member can install authority even if it missed earlier transitions.
        /// </summary>
        internal List<OccupancyEntry> Snapshot(ulong hostSteamId)
        {
            var entries = new List<OccupancyEntry>();
            var levels = new List<int>(occupants.Keys);
            levels.Sort();
            foreach (int level in levels)
            {
                if (!arrivals.TryGetValue(level, out List<ulong> order)) continue;
                if (!TryGetHolder(level, hostSteamId, out ulong holder)) continue;
                ulong generation = HolderGenerationOf(level, hostSteamId);
                if (generation == 0UL) continue;
                foreach (ulong steamId in order)
                    if (occupants[level].Contains(steamId))
                        entries.Add(new OccupancyEntry(steamId, level, holder, generation));
            }
            return entries;
        }

        /// <summary>
        /// A member's copy of the host's occupancy and holder authority. A newer host revision replaces the occupant
        /// order and installs the host's generations verbatim; a duplicate, stale or malformed snapshot changes nothing.
        /// </summary>
        internal bool BeginHostOccupancyMirror(ulong hostSteamId, ulong sessionEpoch)
        {
            if (hostSteamId == 0UL || sessionEpoch == 0UL) return false;
            if (hostOccupancyAuthoritySteamId == hostSteamId && hostOccupancySessionEpoch == sessionEpoch) return true;
            occupants.Clear();
            arrivals.Clear();
            holderGenerations.Clear();
            hostOccupancyAuthoritySteamId = hostSteamId;
            hostOccupancySessionEpoch = sessionEpoch;
            lastHostOccupancyRevision = 0UL;
            Revision++;
            return true;
        }

        internal void EndHostOccupancyMirror(ulong hostSteamId, ulong sessionEpoch)
        {
            if (hostOccupancyAuthoritySteamId != hostSteamId || hostOccupancySessionEpoch != sessionEpoch) return;
            occupants.Clear();
            arrivals.Clear();
            holderGenerations.Clear();
            hostOccupancyAuthoritySteamId = 0UL;
            hostOccupancySessionEpoch = 0UL;
            lastHostOccupancyRevision = 0UL;
            Revision++;
        }

        internal bool ApplyHostOccupancy(IList<OccupancyEntry> entries, ulong hostSteamId, ulong sessionEpoch,
            ulong snapshotRevision)
        {
            if (entries == null || hostSteamId == 0UL || sessionEpoch == 0UL || snapshotRevision == 0UL ||
                hostOccupancyAuthoritySteamId != hostSteamId || hostOccupancySessionEpoch != sessionEpoch ||
                snapshotRevision <= lastHostOccupancyRevision) return false;
            var next = new Dictionary<int, HashSet<ulong>>();
            var nextOrder = new Dictionary<int, List<ulong>>();
            var nextAuthority = new Dictionary<int, HolderGenerationMark>();
            int previousLevel = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                OccupancyEntry entry = entries[i];
                if (entry.SteamId == 0 || entry.Level <= 0 || entry.HolderSteamId == 0UL ||
                    entry.HolderGeneration == 0UL || entry.Level < previousLevel) return false;
                previousLevel = entry.Level;
                if (!next.TryGetValue(entry.Level, out HashSet<ulong> set))
                {
                    set = new HashSet<ulong>();
                    next.Add(entry.Level, set);
                    nextOrder.Add(entry.Level, new List<ulong>());
                    nextAuthority.Add(entry.Level, new HolderGenerationMark
                    {
                        Holder = entry.HolderSteamId,
                        Generation = entry.HolderGeneration
                    });
                }
                if (!set.Add(entry.SteamId)) return false;
                if (!nextAuthority.TryGetValue(entry.Level, out HolderGenerationMark authority) ||
                    authority.Holder != entry.HolderSteamId || authority.Generation != entry.HolderGeneration) return false;
                nextOrder[entry.Level].Add(entry.SteamId);
            }

            // The host holder is the host if it occupies the floor; otherwise the first row is the oldest arrival.
            foreach (KeyValuePair<int, List<ulong>> floor in nextOrder)
            {
                ulong expectedHolder = next[floor.Key].Contains(hostSteamId) ? hostSteamId : floor.Value[0];
                if (nextAuthority[floor.Key].Holder != expectedHolder) return false;
            }

            bool changed = !SameOccupancy(next) || !SameArrivalOrder(entries) ||
                !SameHostAuthority(hostSteamId, nextAuthority);
            occupants.Clear();
            arrivals.Clear();
            foreach (var pair in next) occupants.Add(pair.Key, pair.Value);
            foreach (KeyValuePair<int, List<ulong>> pair in nextOrder)
                arrivals.Add(pair.Key, pair.Value);

            // Do not synthesize a local generation here: the host may have passed the role through holders the
            // member never observed. Install the exact holder/generation values carried on the authenticated frame.
            holderGenerations.Clear();
            holderGenerations.Add(hostSteamId, nextAuthority);
            hostOccupancyAuthoritySteamId = hostSteamId;
            lastHostOccupancyRevision = snapshotRevision;
            if (changed) Revision++;
            return true;
        }

        private bool SameHostAuthority(ulong hostSteamId, Dictionary<int, HolderGenerationMark> next)
        {
            if (!holderGenerations.TryGetValue(hostSteamId, out Dictionary<int, HolderGenerationMark> current) ||
                current.Count != next.Count) return false;
            foreach (KeyValuePair<int, HolderGenerationMark> pair in next)
            {
                if (!current.TryGetValue(pair.Key, out HolderGenerationMark prior) ||
                    prior.Holder != pair.Value.Holder || prior.Generation != pair.Value.Generation) return false;
            }
            return true;
        }

        // IPeerSessionRecords: a departed peer loses its admission and every floor it stood on.
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0) return 0;
            int released = CountOccupancy(steamId);
            if (admittedSessions.TryGetValue(steamId, out ulong session) &&
                Disconnect(new Actor(steamId, session))) released++;
            else RemoveEverywhere(steamId);
            return released;
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            int released = admittedSessions.Count;
            foreach (var pair in occupants) released += pair.Value.Count;
            bool hadSessionState = holderGenerations.Count != 0 || hostOccupancyAuthoritySteamId != 0UL ||
                hostOccupancySessionEpoch != 0UL || lastHostOccupancyRevision != 0UL;
            if (released == 0 && !hadSessionState) return 0;
            admittedSessions.Clear();
            occupants.Clear();
            arrivals.Clear();
            holderGenerations.Clear();
            hostOccupancyAuthoritySteamId = 0UL;
            hostOccupancySessionEpoch = 0UL;
            lastHostOccupancyRevision = 0UL;
            Revision++;
            return released;
        }

        // Admissions carry no admission generation here, so a stale sweep cannot
        // name the key a predicate expects. Departed peers are released by
        // ReleasePeer, which the peer-release hub calls on every leave.
        public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            return 0;
        }

        private int CountOccupancy(ulong steamId)
        {
            int count = 0;
            foreach (var pair in occupants)
                if (pair.Value.Contains(steamId)) count++;
            return count;
        }

        private bool SameOccupancy(Dictionary<int, HashSet<ulong>> next)
        {
            if (next.Count != occupants.Count) return false;
            foreach (var pair in next)
            {
                if (!occupants.TryGetValue(pair.Key, out HashSet<ulong> current) ||
                    !current.SetEquals(pair.Value)) return false;
            }
            return true;
        }

        private bool SameArrivalOrder(IList<OccupancyEntry> entries)
        {
            var next = new Dictionary<int, List<ulong>>();
            for (int i = 0; i < entries.Count; i++)
            {
                OccupancyEntry entry = entries[i];
                if (!next.TryGetValue(entry.Level, out List<ulong> order))
                {
                    order = new List<ulong>();
                    next.Add(entry.Level, order);
                }
                order.Add(entry.SteamId);
            }
            if (next.Count != arrivals.Count) return false;
            foreach (KeyValuePair<int, List<ulong>> pair in next)
            {
                if (!arrivals.TryGetValue(pair.Key, out List<ulong> current) || current.Count != pair.Value.Count)
                    return false;
                for (int i = 0; i < current.Count; i++)
                    if (current[i] != pair.Value[i]) return false;
            }
            return true;
        }

        private void RemoveFrom(int floor, ulong steamId)
        {
            if (!occupants.TryGetValue(floor, out HashSet<ulong> set)) return;
            if (!set.Remove(steamId)) return;
            RemoveArrival(floor, steamId);
            if (set.Count == 0) occupants.Remove(floor);
            Revision++;
            RefreshHolderGenerations();
        }

        private void RemoveEverywhere(ulong steamId)
        {
            var emptied = new List<int>();
            bool changed = false;
            foreach (var pair in occupants)
            {
                if (pair.Value.Remove(steamId))
                {
                    changed = true;
                    RemoveArrival(pair.Key, steamId);
                }
                if (pair.Value.Count == 0) emptied.Add(pair.Key);
            }
            foreach (int floor in emptied) occupants.Remove(floor);
            if (changed)
            {
                Revision++;
                RefreshHolderGenerations();
            }
        }

        private bool TryGetCurrentHolder(int floor, ulong hostSteamId, out ulong holder)
        {
            holder = 0UL;
            if (floor <= 0) return false;
            if (IsOccupant(hostSteamId, floor))
            {
                holder = hostSteamId;
                return true;
            }
            if (!arrivals.TryGetValue(floor, out List<ulong> order) || order.Count == 0) return false;
            holder = order[0];
            return true;
        }

        private void RefreshHolderGenerations()
        {
            foreach (KeyValuePair<ulong, Dictionary<int, HolderGenerationMark>> host in holderGenerations)
            {
                if (host.Key == hostOccupancyAuthoritySteamId && hostOccupancySessionEpoch != 0UL) continue;
                foreach (KeyValuePair<int, HolderGenerationMark> floor in host.Value)
                {
                    TryGetCurrentHolder(floor.Key, host.Key, out ulong current);
                    if (floor.Value.Holder == current) continue;
                    floor.Value.Holder = current;
                    floor.Value.Generation = NextHolderGeneration(floor.Value.Generation);
                }
            }
        }

        private static ulong NextHolderGeneration(ulong current) =>
            current == ulong.MaxValue ? 0UL : current + 1UL;
    }
}
