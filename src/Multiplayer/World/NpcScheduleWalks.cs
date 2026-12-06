using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pure rules for sharing the host's day-schedule NPC walks (decisions 84 and 85, slice d-npc1).
    /// The native timers run on the host only. The host sends one entry per schedule NPC: where it
    /// stands, whether it is active, and any walk in progress with its destination. The entry that
    /// starts a walk and the entries of the periodic table baseline share one frame. A guest decides
    /// each entry against its own records. Nothing here touches Unity, Steam or the game world.
    /// </summary>
    internal static class NpcScheduleWalkRules
    {
        /// <summary>Most schedule NPCs the host tracks. A further NPC is not shared and is logged once.</summary>
        internal const int MaxTrackedNpcs = 64;

        /// <summary>Longest identifier a schedule frame carries (matches the other SpawnSync frames).</summary>
        internal const int MaxNameChars = 256;

        /// <summary>Largest walk speed a frame may carry. The game's NPC walks use about 1.2.</summary>
        internal const float MaxWalkSpeed = 20f;

        /// <summary>Seconds between table baselines while members are present.</summary>
        internal const float BaselineIntervalSeconds = 10f;

        /// <summary>Seconds a published arrival waits for its finish event before it is sent anyway.</summary>
        internal const float ArrivalFallbackSeconds = 2f;

        /// <summary>Seconds between the host's looks at its walking NPCs for a walk that ended without arriving.</summary>
        internal const float EarlyEndCheckIntervalSeconds = 0.25f;

        private static readonly string[] ScheduleEventPrefixes = { "spawn_", "despawn_", "do_behavior_" };

        /// <summary>True for the timer events of the day schedule (spawn_, despawn_ and do_behavior_ with a name).</summary>
        internal static bool IsScheduleEvent(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return false;
            foreach (string prefix in ScheduleEventPrefixes)
            {
                if (eventId.Length > prefix.Length && eventId.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>True for a timer that fires now (a delayed copy is replayed later with delay zero).</summary>
        internal static bool IsImmediateDelay(float delay) => Math.Abs(delay) < 1e-5f;

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsWalkSpeed(float value) => IsFinite(value) && value > 0f && value <= MaxWalkSpeed;

        internal static bool IsNonNegativeSpeed(float value) => IsFinite(value) && value >= 0f && value <= MaxWalkSpeed;

        /// <summary>The host sends only in a live online session that has members, and never in single-player.</summary>
        internal static bool CanSend(bool online, bool syncEnabled, bool host, int remotePlayers) =>
            online && syncEnabled && host && remotePlayers > 0;

        /// <summary>A baseline is due when the table has entries and the interval has passed.</summary>
        internal static bool BaselineDue(float now, float lastSentAt, int entries) =>
            entries > 0 && now - lastSentAt >= BaselineIntervalSeconds;

        /// <summary>A name is usable when it is non-empty (unless empty is allowed) and within the bound.</summary>
        internal static bool IsUsableName(string name, bool allowEmpty) =>
            name != null && (allowEmpty || name.Length > 0) && name.Length <= MaxNameChars;

        /// <summary>
        /// True when a host walk the table still counts as running has ended without arriving: the NPC resolves
        /// on the host and is no longer in the walking (GoTo) state. An NPC that does not resolve, or that
        /// resolves to a different object than the table tracks, changes nothing.
        /// </summary>
        internal static bool WalkEndedEarly(bool tableWalking, bool npcResolved, bool npcInGoTo, bool pathRecoveryActive) =>
            tableWalking && npcResolved && !npcInGoTo && !pathRecoveryActive;

        /// <summary>True when the early-end look is due: the first look, or the interval has passed.</summary>
        internal static bool EarlyEndCheckDue(float now, float lastCheckedAt) =>
            now - lastCheckedAt >= EarlyEndCheckIntervalSeconds;

        /// <summary>
        /// What a guest does when the host says an NPC's walk ended early and the guest holds a lease for it.
        /// The row names no walk, so the guest acts on its own movement only when the NPC still runs the leased
        /// walk (its native state is GoTo: any other GoTo of the guest's own releases the lease) and no local
        /// scene owns it (intro, a mirrored cutscene or interaction). An NPC that left GoTo while the lease stayed
        /// (the guest's own curve move, follow or stop took its callback) has a stale lease: the record is
        /// dropped and the movement and the chunk flag are left to whatever now moves it.
        /// </summary>
        internal static NpcScheduleStopOutcome DecideStop(bool npcInGoTo, bool localSimulationOwnsMovement)
        {
            if (!npcInGoTo) return NpcScheduleStopOutcome.DropStaleLease;
            return localSimulationOwnsMovement ? NpcScheduleStopOutcome.LeaveWalk : NpcScheduleStopOutcome.StopAndPlace;
        }
    }

    /// <summary>What a guest does with a StopWalk decision once it looks at its own NPC.</summary>
    internal enum NpcScheduleStopOutcome : byte
    {
        /// <summary>A local scene owns the NPC: nothing changes; the walk ends by its own arrival or placement.</summary>
        LeaveWalk = 0,
        /// <summary>The NPC no longer runs the leased walk: drop the lease record only.</summary>
        DropStaleLease = 1,
        /// <summary>The NPC still runs the leased walk: end it and stand where the host stands.</summary>
        StopAndPlace = 2
    }

    /// <summary>
    /// One schedule NPC's state as the host sends it. A walk start carries Walking true, its
    /// destination, speed and sequence. A baseline row carries the same fields for each tracked NPC.
    /// </summary>
    internal struct NpcScheduleEntry
    {
        public long UniqueId;
        public string ObjId;
        public string CustomTag;
        public bool Active;
        public float X;
        public float Y;
        public bool Walking;
        public string Destination;
        public uint WalkSequence;
        public float Speed;
    }

    /// <summary>
    /// The body of the schedule frame. It follows the SpawnSync version byte, the sub-type byte and
    /// the sender's sequence. The decoder refuses an entry whose fields are out of bounds, whose walk
    /// is incomplete, or whose body has trailing bytes.
    /// </summary>
    internal static class NpcScheduleWireCodec
    {
        internal static void WriteEntry(BinaryWriter writer, NpcScheduleEntry entry)
        {
            writer.Write(entry.UniqueId);
            writer.Write(entry.ObjId ?? string.Empty);
            writer.Write(entry.CustomTag ?? string.Empty);
            writer.Write(entry.Active);
            writer.Write(entry.X);
            writer.Write(entry.Y);
            writer.Write(entry.Walking);
            writer.Write(entry.Destination ?? string.Empty);
            writer.Write(entry.WalkSequence);
            writer.Write(entry.Speed);
        }

        internal static bool TryReadEntry(BinaryReader reader, out NpcScheduleEntry entry)
        {
            entry = default(NpcScheduleEntry);
            if (reader == null) return false;
            long uid = reader.ReadInt64();
            string objId, tag, destination;
            if (!BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out objId) ||
                !BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out tag))
                return false;
            bool active = reader.ReadBoolean();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            bool walking = reader.ReadBoolean();
            if (!BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out destination))
                return false;
            uint walkSequence = reader.ReadUInt32();
            float speed = reader.ReadSingle();
            if (reader.BaseStream.Position != reader.BaseStream.Length) return false;
            if (uid == 0L || string.IsNullOrEmpty(objId) || string.IsNullOrEmpty(tag) ||
                !NpcScheduleWalkRules.IsFinite(x) || !NpcScheduleWalkRules.IsFinite(y))
                return false;
            if (walking)
            {
                if (string.IsNullOrEmpty(destination) || walkSequence == 0U || !NpcScheduleWalkRules.IsWalkSpeed(speed))
                    return false;
            }
            else if (destination.Length != 0 || walkSequence != 0U || !NpcScheduleWalkRules.IsNonNegativeSpeed(speed))
            {
                return false;
            }
            entry = new NpcScheduleEntry
            {
                UniqueId = uid, ObjId = objId, CustomTag = tag, Active = active, X = x, Y = y,
                Walking = walking, Destination = destination, WalkSequence = walkSequence, Speed = speed
            };
            return true;
        }
    }

    /// <summary>
    /// The host's bounded table of schedule NPCs. It is built at session start and kept in step with
    /// the walks: a walk begins with its destination and sequence, and its arrival ends it and waits
    /// for the finish event before the placement is published.
    /// </summary>
    internal sealed class NpcScheduleHostTable
    {
        internal enum TrackResult : byte
        {
            Tracked = 0,
            AlreadyTracked = 1,
            Full = 2,
            Invalid = 3
        }

        internal sealed class Entry
        {
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public bool Walking;
            public string Destination;
            public uint WalkSequence;
            public float Speed;
            public string FinishEvent;
            public bool ArrivalPending;
            public float ArrivalAt;
            /// <summary>
            /// The destination and finish event of a walk that ended early. A later arrival at that point (the
            /// mod's path recovery, or a script that sends the NPC on) still publishes its placement once.
            /// </summary>
            public string EndedEarlyDestination;
            public string EndedEarlyFinishEvent;

            /// <summary>True while an arrival at the destination still counts: a running walk, or one that ended early.</summary>
            public bool CanArrive => Walking || !string.IsNullOrEmpty(EndedEarlyDestination);
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();

        internal int Count => entries.Count;

        internal bool TryGet(long uniqueId, out Entry entry) => entries.TryGetValue(uniqueId, out entry);

        internal TrackResult Track(long uniqueId, string objId, string customTag)
        {
            if (uniqueId <= 0L || !NpcScheduleWalkRules.IsUsableName(objId, allowEmpty: false) ||
                !NpcScheduleWalkRules.IsUsableName(customTag, allowEmpty: false))
                return TrackResult.Invalid;
            if (entries.ContainsKey(uniqueId)) return TrackResult.AlreadyTracked;
            if (entries.Count >= NpcScheduleWalkRules.MaxTrackedNpcs) return TrackResult.Full;
            entries[uniqueId] = new Entry { UniqueId = uniqueId, ObjId = objId, CustomTag = customTag };
            return TrackResult.Tracked;
        }

        /// <summary>Starts a walk. A walk still in progress is replaced; its pending arrival is dropped.</summary>
        internal bool BeginWalk(long uniqueId, string destination, uint walkSequence, float speed, string finishEvent)
        {
            Entry entry;
            if (!entries.TryGetValue(uniqueId, out entry) || walkSequence == 0U ||
                !NpcScheduleWalkRules.IsUsableName(destination, allowEmpty: false) ||
                !NpcScheduleWalkRules.IsWalkSpeed(speed))
                return false;
            entry.Walking = true;
            entry.Destination = destination;
            entry.WalkSequence = walkSequence;
            entry.Speed = speed;
            entry.FinishEvent = finishEvent ?? string.Empty;
            entry.ArrivalPending = false;
            entry.ArrivalAt = 0f;
            entry.EndedEarlyDestination = string.Empty;
            entry.EndedEarlyFinishEvent = string.Empty;
            return true;
        }

        /// <summary>
        /// Ends a walk that reached its destination. The placement waits for the finish event. A walk that ended
        /// early arrives the same way, once, at the destination it ended on.
        /// </summary>
        internal bool EndWalk(long uniqueId, string destination, float now)
        {
            Entry entry;
            if (!entries.TryGetValue(uniqueId, out entry) || string.IsNullOrEmpty(destination)) return false;
            if (entry.Walking)
            {
                if (!string.Equals(entry.Destination, destination, StringComparison.Ordinal)) return false;
            }
            else
            {
                if (entry.ArrivalPending ||
                    !string.Equals(entry.EndedEarlyDestination, destination, StringComparison.Ordinal))
                    return false;
                entry.Destination = entry.EndedEarlyDestination;
                entry.FinishEvent = entry.EndedEarlyFinishEvent ?? string.Empty;
                entry.EndedEarlyDestination = string.Empty;
                entry.EndedEarlyFinishEvent = string.Empty;
            }
            entry.Walking = false;
            entry.ArrivalPending = true;
            entry.ArrivalAt = now;
            return true;
        }

        /// <summary>
        /// Ends a walk that stopped without arriving (a failed path, a stuck NPC, a stop, another movement). The
        /// entry rests: no walk, no destination, no pending arrival. False when the NPC is unknown, is not walking,
        /// or already arrived (its pending arrival is published by its own path and is not pre-empted). The walk's
        /// destination and finish event are kept, so a later arrival at that point still publishes (see EndWalk).
        /// </summary>
        internal bool TryEndWalkEarly(long uniqueId)
        {
            Entry entry;
            if (!entries.TryGetValue(uniqueId, out entry) || !entry.Walking || entry.ArrivalPending) return false;
            entry.EndedEarlyDestination = entry.Destination ?? string.Empty;
            entry.EndedEarlyFinishEvent = entry.FinishEvent ?? string.Empty;
            entry.Walking = false;
            entry.Destination = string.Empty;
            entry.WalkSequence = 0U;
            entry.Speed = 0f;
            entry.FinishEvent = string.Empty;
            entry.ArrivalAt = 0f;
            return true;
        }

        /// <summary>Clears a pending arrival once it is published. False when nothing was pending.</summary>
        internal bool TakeArrival(long uniqueId)
        {
            Entry entry;
            if (!entries.TryGetValue(uniqueId, out entry) || !entry.ArrivalPending) return false;
            entry.ArrivalPending = false;
            return true;
        }

        /// <summary>Entries whose arrival is pending and whose finish event is overdue.</summary>
        internal List<Entry> PendingArrivalsOverdue(float now)
        {
            var due = new List<Entry>();
            foreach (Entry entry in entries.Values)
            {
                if (entry.ArrivalPending && now - entry.ArrivalAt >= NpcScheduleWalkRules.ArrivalFallbackSeconds)
                    due.Add(entry);
            }
            return due;
        }

        internal List<Entry> Snapshot() => new List<Entry>(entries.Values);

        /// <summary>The entries whose walk is still running. The early-end check looks at these only.</summary>
        internal List<Entry> WalkingSnapshot()
        {
            var walking = new List<Entry>();
            foreach (Entry entry in entries.Values)
            {
                if (entry.Walking) walking.Add(entry);
            }
            return walking;
        }

        /// <summary>
        /// The rows of a periodic baseline. An entry with a pending arrival is left out: its placement is
        /// published by the arrival path, and a resting row must not pre-empt it.
        /// </summary>
        internal List<Entry> BaselineSnapshot()
        {
            var rows = new List<Entry>();
            foreach (Entry entry in entries.Values)
            {
                if (!entry.ArrivalPending) rows.Add(entry);
            }
            return rows;
        }

        internal void Clear() => entries.Clear();
    }

    /// <summary>What a guest does with one received entry.</summary>
    internal enum NpcScheduleGuestAction : byte
    {
        /// <summary>Nothing changes: a repeat, an older walk, or an NPC the guest cannot resolve yet.</summary>
        Ignore = 0,
        /// <summary>First sighting of a resting NPC: place it at the host's position.</summary>
        SnapOnly = 1,
        /// <summary>First sighting of a walking NPC: place it at the host's position, then walk.</summary>
        SnapAndWalk = 2,
        /// <summary>A newer walk for an NPC the guest has seen: walk from where it stands.</summary>
        WalkOnly = 3,
        /// <summary>The guest is at its bound of tracked NPCs and refuses a new one.</summary>
        RefuseFull = 4,
        /// <summary>
        /// A resting row for an NPC whose walk the guest still runs: the host's walk ended early. Stop the
        /// guest's walk and place the NPC where the host has it.
        /// </summary>
        StopWalk = 5
    }

    /// <summary>
    /// The guest's per-session records. For each NPC: the newest walk sequence applied, whether the
    /// NPC has been seen, and the presentation lease of the walk the guest runs.
    /// </summary>
    internal sealed class NpcScheduleGuestRecords
    {
        internal struct Lease
        {
            public string Destination;
            public uint WalkSequence;
        }

        private readonly Dictionary<long, uint> newestWalk = new Dictionary<long, uint>();
        private readonly HashSet<long> seen = new HashSet<long>();
        private readonly Dictionary<long, Lease> leases = new Dictionary<long, Lease>();

        internal int LeaseCount => leases.Count;

        internal bool HasLease(long uniqueId) => leases.ContainsKey(uniqueId);

        internal bool TryGetLease(long uniqueId, out Lease lease) =>
            leases.TryGetValue(uniqueId, out lease);

        internal bool IsCurrentWalkSequence(long uniqueId, uint walkSequence) =>
            newestWalk.TryGetValue(uniqueId, out uint newest) && newest == walkSequence;

        /// <summary>
        /// Decides one entry. A resting entry places a first-seen NPC; for an NPC whose walk the guest still
        /// runs (its lease is held) it stops that walk, because the host's walk ended early; otherwise it
        /// changes nothing. A walking entry starts a walk only when its sequence is newer than the newest one
        /// applied; an NPC seen for the first time is placed at the host's position first.
        /// </summary>
        internal NpcScheduleGuestAction DecideEntry(NpcScheduleEntry entry, bool resolved)
        {
            if (!resolved) return NpcScheduleGuestAction.Ignore;
            bool first = !seen.Contains(entry.UniqueId);
            if (first && seen.Count >= NpcScheduleWalkRules.MaxTrackedNpcs)
                return NpcScheduleGuestAction.RefuseFull;
            if (!entry.Walking)
            {
                if (!first)
                    return leases.ContainsKey(entry.UniqueId) ? NpcScheduleGuestAction.StopWalk : NpcScheduleGuestAction.Ignore;
                seen.Add(entry.UniqueId);
                return NpcScheduleGuestAction.SnapOnly;
            }
            uint newest;
            bool hasWalk = newestWalk.TryGetValue(entry.UniqueId, out newest);
            if (hasWalk && entry.WalkSequence <= newest)
            {
                if (first) seen.Add(entry.UniqueId);
                return first ? NpcScheduleGuestAction.SnapOnly : NpcScheduleGuestAction.Ignore;
            }
            if (!hasWalk && newestWalk.Count >= NpcScheduleWalkRules.MaxTrackedNpcs)
                return NpcScheduleGuestAction.RefuseFull;
            newestWalk[entry.UniqueId] = entry.WalkSequence;
            seen.Add(entry.UniqueId);
            return first ? NpcScheduleGuestAction.SnapAndWalk : NpcScheduleGuestAction.WalkOnly;
        }

        internal void BeginLease(long uniqueId, string destination, uint walkSequence)
        {
            leases[uniqueId] = new Lease { Destination = destination, WalkSequence = walkSequence };
        }

        /// <summary>Ends the lease of one walk. A lease of a newer walk is left in place.</summary>
        internal bool TryEndLease(long uniqueId, uint walkSequence)
        {
            Lease lease;
            if (!leases.TryGetValue(uniqueId, out lease) || lease.WalkSequence != walkSequence) return false;
            leases.Remove(uniqueId);
            return true;
        }

        /// <summary>Ends the lease of an NPC whatever its walk. Used when a guest route or a canonical placement replaces it.</summary>
        internal bool TryEndAnyLease(long uniqueId) => leases.Remove(uniqueId);

        internal void Clear()
        {
            newestWalk.Clear();
            seen.Clear();
            leases.Clear();
        }
    }
    /// <summary>
    /// The host's once-per-NPC record of a native walk that started outside a schedule timer window.
    /// The walk is not shared. The log line is written once for each NPC in each session.
    /// </summary>
    internal sealed class NpcScheduleMissedCaptureLog
    {
        private readonly HashSet<long> logged = new HashSet<long>();

        /// <summary>True the first time an NPC is seen for this session, and false after that.</summary>
        internal bool TryMark(long uniqueId) => uniqueId > 0L && logged.Add(uniqueId);

        internal int Count => logged.Count;

        internal void Clear() => logged.Clear();
    }
}
