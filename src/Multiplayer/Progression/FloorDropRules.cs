using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for drops on a shared floor (decisions 102 and 104, orchestrator note DX). A drop created on a
    // dungeon floor reaches only that floor's occupants. A drop from an enemy killed on the floor is reserved to
    // its killer. The host keeps a registry of floor drops it is not on, and a floor claim's reach is measured
    // against the latest snapshot, never against the request. No Unity, Steam or game types live here.

    /// <summary>What the host decides about the reservation a floor drop create names.</summary>
    internal enum FloorDropReservationVerdict : byte
    {
        /// <summary>A shared drop (no reservation), or a reservation the holder's verdict or own kill supports.</summary>
        Admit = 0,
        /// <summary>The holder's own kill: the creator is the holder and the reserved member is the creator.</summary>
        AdmitHolderOwnKill = 1,
        /// <summary>The creator is not the floor's holder, so it may not reserve a drop on that floor.</summary>
        RefuseNotHolder = 2,
        /// <summary>The reserved member is not the killer named by a relayed verdict for that floor slot.</summary>
        RefuseNoVerdict = 3
    }

    internal static class FloorDropReservationRule
    {
        /// <param name="creatorIsHolder">The creator is the floor's holder in the host's ledger.</param>
        /// <param name="creator">The creator's Steam id (the sender, authenticated by the transport).</param>
        /// <param name="reservedTo">The reserved member's Steam id, or 0 for a shared drop.</param>
        /// <param name="verdictNamesKiller">The host's record of a relayed verdict for that floor slot names <paramref name="reservedTo"/>.</param>
        internal static FloorDropReservationVerdict Decide(bool creatorIsHolder, ulong creator, ulong reservedTo,
            bool verdictNamesKiller)
        {
            if (reservedTo == 0UL) return FloorDropReservationVerdict.Admit;
            if (!creatorIsHolder || creator == 0UL) return FloorDropReservationVerdict.RefuseNotHolder;
            if (reservedTo == creator) return FloorDropReservationVerdict.AdmitHolderOwnKill;
            return verdictNamesKiller ? FloorDropReservationVerdict.Admit : FloorDropReservationVerdict.RefuseNoVerdict;
        }

        internal static bool IsAdmitted(FloorDropReservationVerdict verdict) =>
            verdict == FloorDropReservationVerdict.Admit || verdict == FloorDropReservationVerdict.AdmitHolderOwnKill;

        /// <summary>
        /// d-floor3. A reservation that is known stands: a snapshot's value never lowers it, and a known shared drop (0)
        /// takes the snapshot's value. The reservation ends only with the drop's canonical removal (decision 104).
        /// </summary>
        internal static ulong KeepKnown(ulong known, ulong fromSnapshot) => known != 0UL ? known : fromSnapshot;
    }

    /// <summary>
    /// d-floor3. The occupant's replay request is limited to one per member per floor per second, on the host (what it
    /// will send) and on the occupant (what it asks). A refused request changes nothing.
    /// </summary>
    internal sealed class FloorDropReplayLimiter
    {
        internal const double IntervalSeconds = 1.0;
        // Bounded: one entry per (member, floor). A full table refuses a new pair rather than evicting one.
        internal const int MaxEntries = 256;

        private readonly Dictionary<string, double> lastAdmitted = new Dictionary<string, double>(StringComparer.Ordinal);

        internal bool TryAdmit(ulong member, int level, double now)
        {
            if (member == 0UL) return false;
            string key = member.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + level;
            if (lastAdmitted.TryGetValue(key, out double last))
            {
                if (now - last < IntervalSeconds) return false;
            }
            else if (lastAdmitted.Count >= MaxEntries)
            {
                return false;
            }
            lastAdmitted[key] = now;
            return true;
        }

        internal void Clear() => lastAdmitted.Clear();
    }

    /// <summary>Why the host refused a floor drop replay request. None means the host replays the listed keys.</summary>
    internal enum FloorDropReplayRefusal : byte
    {
        None = 0,
        NotHost = 1,
        InvalidBody = 2,
        NotFromOccupant = 3,
        NotAdmitted = 4
    }

    /// <summary>
    /// d-floor3. The host replays floor drops only to an admitted occupant of that floor, and never to the host itself or
    /// to a non-occupant. The caller supplies every fact; the rate limit is checked after this rule.
    /// </summary>
    internal static class FloorDropReplayRule
    {
        // d-floor3 fix round: one replay sends at most this many creates and this many item JSON bytes.
        internal const int MaxCreatesPerReplay = DungeonFloorLiveSnapshot.MaxDropsPerFloor;
        internal const long MaxJsonBytesPerReplay = 1L * 1024 * 1024;

        /// <summary>
        /// The entries a replay sends: the named keys of this floor the registry holds with their item JSON, in request
        /// order, at most <see cref="MaxCreatesPerReplay"/> and <see cref="MaxJsonBytesPerReplay"/>. An entry whose JSON was
        /// withheld is never sent. A key that would overrun the byte budget is skipped; later keys may still fit.
        /// </summary>
        internal static List<FloorDropEntry> Select(FloorDropRegistry registry, int level, IList<string> keys)
        {
            var chosen = new List<FloorDropEntry>();
            if (registry == null || keys == null) return chosen;
            var named = new HashSet<string>(StringComparer.Ordinal);
            long json = 0L;
            foreach (string key in keys)
            {
                if (chosen.Count >= MaxCreatesPerReplay) break;
                if (string.IsNullOrEmpty(key) || !named.Add(key)) continue;
                if (!registry.TryGet(key, out FloorDropEntry entry) || entry.Level != level || entry.Source == null) continue;
                long bytes = FloorDropRegistry.JsonBytesOf(entry.Source.ItemJson);
                if (json + bytes > MaxJsonBytesPerReplay) continue;
                json += bytes;
                chosen.Add(entry);
            }
            return chosen;
        }

        internal static FloorDropReplayRefusal Decide(bool isHost, bool bodyValid, ulong sender, ulong host,
            bool senderIsOccupantOfLevel, bool senderAdmitted)
        {
            if (!isHost) return FloorDropReplayRefusal.NotHost;
            if (!bodyValid) return FloorDropReplayRefusal.InvalidBody;
            if (sender == 0UL || sender == host || !senderIsOccupantOfLevel) return FloorDropReplayRefusal.NotFromOccupant;
            if (!senderAdmitted) return FloorDropReplayRefusal.NotAdmitted;
            return FloorDropReplayRefusal.None;
        }
    }

    /// <summary>
    /// d-floor3. The occupant's own floor-drop bookkeeping, per floor level: which keys it has materialized, and the
    /// last snapshot that listed each. It decides what a snapshot asks for, and it is pure: the caller applies each result.
    /// A key is created once. A count follows a snapshot. A key is removed only when a snapshot newer than the last one
    /// that listed it no longer lists it.
    /// </summary>
    internal sealed class FloorDropMirrorBook
    {
        internal const int MaxKeysPerLevel = DungeonFloorLiveSnapshot.MaxDropsPerFloor;

        private struct Seen
        {
            internal ulong Holder;
            internal ulong Sequence;
        }

        private sealed class LevelState
        {
            internal readonly HashSet<string> Materialized = new HashSet<string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, Seen> LastListed = new Dictionary<string, Seen>(StringComparer.Ordinal);
        }

        /// <summary>One count change: the drop's new value (a decrease only, after a partial collect).</summary>
        internal struct CountChange
        {
            internal string Key;
            internal int Count;
        }

        /// <summary>What a snapshot asks the occupant to do. A refused plan changes nothing.</summary>
        internal sealed class Plan
        {
            internal bool Refused;
            internal readonly List<CountChange> Counts = new List<CountChange>();
            internal readonly List<string> Removals = new List<string>();
        }

        private readonly Dictionary<int, LevelState> levels = new Dictionary<int, LevelState>();

        internal bool IsMaterialized(int level, string key) =>
            levels.TryGetValue(level, out LevelState state) && state.Materialized.Contains(key ?? string.Empty);

        /// <summary>Marks a key created on this machine. False for a key already materialized (created once) or a full level.</summary>
        internal bool MarkMaterialized(int level, string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (!levels.TryGetValue(level, out LevelState state))
            {
                state = new LevelState();
                levels[level] = state;
            }
            if (state.Materialized.Contains(key) || state.Materialized.Count >= MaxKeysPerLevel) return false;
            state.Materialized.Add(key);
            return true;
        }

        /// <summary>Clears only local materialization evidence when Unity destroyed the exact mirror object.</summary>
        internal void ForgetMaterialized(int level, string key)
        {
            if (!string.IsNullOrEmpty(key) && levels.TryGetValue(level, out LevelState state))
                state.Materialized.Remove(key);
        }

        /// <summary>The listed keys this machine lacks and has never materialized: what a replay request names.</summary>
        internal List<string> Missing(int level, IList<DungeonLiveDrop> listed, Func<string, bool> hasLocalCopy)
        {
            var missing = new List<string>();
            if (listed == null || HasDuplicateKey(listed)) return missing;
            levels.TryGetValue(level, out LevelState state);
            foreach (DungeonLiveDrop drop in listed)
            {
                if (drop == null || string.IsNullOrEmpty(drop.Key)) continue;
                if (state != null && state.Materialized.Contains(drop.Key)) continue;
                if (hasLocalCopy != null && hasLocalCopy(drop.Key)) continue;
                if (missing.Count < MaxKeysPerLevel) missing.Add(drop.Key);
            }
            return missing;
        }

        /// <summary>
        /// Plans one admitted snapshot. It records each listed key, changes counts that fell (a partial collect elsewhere),
        /// and names the materialized keys a newer snapshot no longer lists. <paramref name="localValue"/> returns the
        /// local copy's value, or null when no copy exists.
        /// </summary>
        internal Plan Apply(int level, ulong holder, ulong sequence, IList<DungeonLiveDrop> listed, Func<string, int?> localValue)
        {
            var plan = new Plan();
            if (listed == null) return plan;
            if (HasDuplicateKey(listed)) { plan.Refused = true; return plan; }
            if (!levels.TryGetValue(level, out LevelState state))
            {
                state = new LevelState();
                levels[level] = state;
            }
            var listedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (DungeonLiveDrop drop in listed)
            {
                if (drop == null || string.IsNullOrEmpty(drop.Key)) continue;
                listedKeys.Add(drop.Key);
                state.LastListed[drop.Key] = new Seen { Holder = holder, Sequence = sequence };
                if (!state.Materialized.Contains(drop.Key) || localValue == null) continue;
                int? local = localValue(drop.Key);
                if (local.HasValue && drop.Count > 0 && drop.Count < local.Value)
                    plan.Counts.Add(new CountChange { Key = drop.Key, Count = drop.Count });
            }
            var gone = new List<string>();
            foreach (string key in state.Materialized)
            {
                if (listedKeys.Contains(key) || !state.LastListed.TryGetValue(key, out Seen seen)) continue;
                bool newer = seen.Holder != holder || sequence > seen.Sequence;
                if (newer) gone.Add(key);
            }
            foreach (string key in gone)
            {
                state.Materialized.Remove(key);
                state.LastListed.Remove(key);
                plan.Removals.Add(key);
            }
            // A key nobody materialized and this snapshot no longer lists is forgotten, so the record stays bounded.
            var unlisted = new List<string>();
            foreach (string key in state.LastListed.Keys)
                if (!listedKeys.Contains(key) && !state.Materialized.Contains(key)) unlisted.Add(key);
            foreach (string key in unlisted) state.LastListed.Remove(key);
            return plan;
        }

        /// <summary>Forgets every level this machine no longer occupies: a floor it left takes its drops with it.</summary>
        internal void ForgetLevelsNotOccupied(Func<int, bool> occupies)
        {
            var stale = new List<int>();
            foreach (KeyValuePair<int, LevelState> pair in levels)
                if (occupies == null || !occupies(pair.Key)) stale.Add(pair.Key);
            foreach (int level in stale) levels.Remove(level);
        }

        internal void Clear() => levels.Clear();

        private static bool HasDuplicateKey(IList<DungeonLiveDrop> listed)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (DungeonLiveDrop drop in listed)
            {
                if (drop == null || string.IsNullOrEmpty(drop.Key)) continue;
                if (!seen.Add(drop.Key)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// The host's record of verdicts the holder relayed (sub-types 23 and 24), keyed by floor slot. A reserved drop
    /// to another member is admitted only when the record names that member as the slot's killer.
    /// </summary>
    internal sealed class FloorKillRecord
    {
        // Bounded so a long session cannot grow it without limit (one entry per floor slot that was killed).
        internal const int MaxEntries = 4096;

        private readonly Dictionary<string, ulong> killers = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private readonly Dictionary<int, HashSet<string>> slotsByLevel = new Dictionary<int, HashSet<string>>();

        internal static string SlotKey(int level, int spawnerX, int spawnerY, int slot) =>
            level + ":" + spawnerX + ":" + spawnerY + ":" + slot;

        internal int Count => killers.Count;

        internal IEnumerable<int> Levels() => slotsByLevel.Keys;

        /// <summary>Records a lethal verdict's killer. False when the record is full or the killer is zero.</summary>
        internal bool RecordKill(int level, int spawnerX, int spawnerY, int slot, ulong killer)
        {
            if (killer == 0UL) return false;
            string key = SlotKey(level, spawnerX, spawnerY, slot);
            if (!killers.ContainsKey(key) && killers.Count >= MaxEntries) return false;
            killers[key] = killer;
            if (!slotsByLevel.TryGetValue(level, out HashSet<string> slots))
            {
                slots = new HashSet<string>(StringComparer.Ordinal);
                slotsByLevel.Add(level, slots);
            }
            slots.Add(key);
            return true;
        }

        internal bool NamesKiller(int level, int spawnerX, int spawnerY, int slot, ulong member) =>
            member != 0UL && killers.TryGetValue(SlotKey(level, spawnerX, spawnerY, slot), out ulong killer) &&
            killer == member;

        internal int ForgetLevels(IList<int> levels)
        {
            if (levels == null || levels.Count == 0) return 0;
            int removed = 0;
            foreach (int level in levels)
            {
                if (!slotsByLevel.TryGetValue(level, out HashSet<string> slots)) continue;
                foreach (string key in slots) if (killers.Remove(key)) removed++;
                slotsByLevel.Remove(level);
            }
            return removed;
        }

        internal void Clear()
        {
            killers.Clear();
            slotsByLevel.Clear();
        }
    }

    /// <summary>One floor drop the host knows of, from its create frame or the holder's latest snapshot.</summary>
    internal sealed class FloorDropEntry
    {
        internal FloorDropEntry(string netId, int level, string itemId, int value, int x, int y, ulong reservedTo)
        {
            NetId = netId; Level = level; ItemId = itemId; Value = value; X = x; Y = y; ReservedTo = reservedTo;
        }

        internal string NetId { get; }
        internal int Level { get; }
        internal string ItemId { get; }
        internal int Value { get; set; }
        // The drop's place on its floor, in the floor's quantized coordinates (the snapshot's own frame).
        internal int X { get; set; }
        internal int Y { get; set; }
        internal ulong ReservedTo { get; set; }
        /// <summary>d-floor3. The create frame as admitted (the item JSON included), so a replay sends the same item.</summary>
        internal FloorDropCreateFrame Source { get; set; }
        /// <summary>d-floor3 fix round. The item JSON was withheld by a byte cap: the entry keeps its metadata, is not replayable.</summary>
        internal bool JsonWithheld { get; set; }
        /// <summary>The bytes of retained item JSON this entry holds against the caps (UTF-16 chars times 2), 0 when none.</summary>
        internal long JsonBytes { get; set; }
        /// <summary>True once a snapshot has listed this drop. Only then can a snapshot remove it (the listing rule).</summary>
        internal bool Listed { get; set; }
        internal ulong ListedHolder { get; set; }
        internal ulong ListedSequence { get; set; }
    }

    /// <summary>
    /// The host's registry of floor drops on floors the host does not hold. It is fed by the floor drop create
    /// and kept current by the holder's live snapshot, and it is never a native object. Session memory only.
    /// d-floor3 fix round: the retained item JSON is capped at 4 MiB per floor and 16 MiB in all (UTF-16 chars times
    /// 2). An entry over a cap keeps its metadata and is not replayable. A snapshot removes only an entry it listed
    /// before, and only on a newer sequence or a new holder (the mirror book's rule).
    /// </summary>
    internal sealed class FloorDropRegistry
    {
        internal const int MaxEntries = 1024;
        // d-floor3. A floor holds at most as many drops as its snapshot may list.
        internal const int MaxEntriesPerFloor = DungeonFloorLiveSnapshot.MaxDropsPerFloor;
        internal const long MaxJsonBytesPerFloor = 4L * 1024 * 1024;
        internal const long MaxJsonBytesTotal = 16L * 1024 * 1024;

        private readonly Dictionary<string, FloorDropEntry> entries = new Dictionary<string, FloorDropEntry>(StringComparer.Ordinal);
        private readonly Dictionary<int, long> jsonBytesByLevel = new Dictionary<int, long>();
        private long jsonBytesTotal;

        internal int Count => entries.Count;

        /// <summary>The bytes a retained item JSON holds: UTF-16 chars times 2, as .NET holds them.</summary>
        internal static long JsonBytesOf(string json) => json == null ? 0L : (long)json.Length * 2L;

        /// <summary>Retained item JSON bytes of one floor, and of the whole registry.</summary>
        internal long JsonBytesOnLevel(int level) => jsonBytesByLevel.TryGetValue(level, out long bytes) ? bytes : 0L;
        internal long JsonBytesRetained => jsonBytesTotal;

        internal bool TryGet(string netId, out FloorDropEntry entry) =>
            entries.TryGetValue(netId ?? string.Empty, out entry);

        /// <summary>
        /// A new floor drop. A known net id is refused: a create never replaces a drop. Its item JSON is kept only while
        /// both caps hold; otherwise the entry keeps its metadata, with <see cref="FloorDropEntry.JsonWithheld"/> set.
        /// </summary>
        internal bool Admit(FloorDropEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.NetId) || entries.ContainsKey(entry.NetId) ||
                entries.Count >= MaxEntries || CountOnLevel(entry.Level) >= MaxEntriesPerFloor) return false;
            long bytes = entry.Source == null ? 0L : JsonBytesOf(entry.Source.ItemJson);
            if (bytes > 0L && (JsonBytesOnLevel(entry.Level) + bytes > MaxJsonBytesPerFloor ||
                               jsonBytesTotal + bytes > MaxJsonBytesTotal))
            {
                entry.Source = null;
                entry.JsonWithheld = true;
                bytes = 0L;
            }
            entry.JsonBytes = bytes;
            entries.Add(entry.NetId, entry);
            if (bytes > 0L)
            {
                jsonBytesByLevel[entry.Level] = JsonBytesOnLevel(entry.Level) + bytes;
                jsonBytesTotal += bytes;
            }
            return true;
        }

        /// <summary>d-floor3. The registry entries of one floor, for a replay. Read only.</summary>
        internal List<FloorDropEntry> OnLevel(int level)
        {
            var list = new List<FloorDropEntry>();
            foreach (FloorDropEntry entry in entries.Values)
                if (entry.Level == level) list.Add(entry);
            return list;
        }

        private int CountOnLevel(int level)
        {
            int count = 0;
            foreach (FloorDropEntry entry in entries.Values)
                if (entry.Level == level) count++;
            return count;
        }

        // Takes an entry out and releases its retained JSON bytes.
        private void Forget(FloorDropEntry entry)
        {
            entries.Remove(entry.NetId);
            if (entry.JsonBytes <= 0L) return;
            jsonBytesByLevel[entry.Level] = JsonBytesOnLevel(entry.Level) - entry.JsonBytes;
            if (jsonBytesByLevel[entry.Level] <= 0L) jsonBytesByLevel.Remove(entry.Level);
            jsonBytesTotal -= entry.JsonBytes;
            entry.JsonBytes = 0L;
        }

        internal bool Remove(string netId)
        {
            if (!entries.TryGetValue(netId ?? string.Empty, out FloorDropEntry entry)) return false;
            Forget(entry);
            return true;
        }

        /// <summary>P2D-S10. The distinct floors this registry holds an entry of. Read only.</summary>
        internal List<int> Levels()
        {
            var levels = new HashSet<int>();
            foreach (FloorDropEntry entry in entries.Values) levels.Add(entry.Level);
            return new List<int>(levels);
        }

        /// <summary>
        /// P2D-S10. Forgets every entry of one floor and releases the item JSON it retained, so the floor's next party starts
        /// with an empty floor under the same caps. Returns how many entries went. The caller decides that nobody stands on
        /// the floor (<see cref="FloorDropForgetRule"/>); this method never looks at occupancy.
        /// </summary>
        internal int RemoveLevel(int level)
        {
            var doomed = new List<FloorDropEntry>();
            foreach (FloorDropEntry entry in entries.Values)
                if (entry.Level == level) doomed.Add(entry);
            foreach (FloorDropEntry entry in doomed) Forget(entry);
            return doomed.Count;
        }

        /// <summary>
        /// d-wgo7c. A granted partial collect takes its count out of the registry entry, which keeps the remainder under the
        /// same net id. It applies only to the collector that holds the exact grant, for the item, with count + remaining equal
        /// to the value the registry names, and a positive remainder.
        /// </summary>
        internal bool TryPartialCollect(string netId, ulong collector, ulong grantedTo, string itemId, int count, int remaining)
        {
            if (collector == 0UL || grantedTo != collector || count <= 0 || remaining <= 0 ||
                !entries.TryGetValue(netId ?? string.Empty, out FloorDropEntry entry)) return false;
            if (entry.ItemId != itemId || (long)count + remaining != entry.Value) return false;
            entry.Value = remaining;
            return true;
        }

        /// <summary>
        /// A granted collect takes the registry drop out (decisions 102 and 104, note DX). It applies only when the
        /// collector holds the live grant for that drop, for the item and value the registry names.
        /// </summary>
        internal bool TryCollect(string netId, ulong collector, ulong grantedTo, string itemId, int value)
        {
            if (collector == 0UL || grantedTo != collector || !entries.TryGetValue(netId ?? string.Empty, out FloorDropEntry entry))
                return false;
            if (entry.ItemId != itemId || entry.Value != value) return false;
            Forget(entry);
            return true;
        }

        /// <summary>
        /// Applies the holder's snapshot for one floor. Listed drops take its place and reservation (a known reservation
        /// stands). A drop is removed only when it was listed before, and this snapshot does not list it and is newer:
        /// a higher sequence, or a different holder. A drop no snapshot has listed yet is never removed here; the
        /// collect path removes it (d-floor3 fix round).
        /// </summary>
        internal void ApplySnapshot(int level, ulong holder, ulong sequence, IList<DungeonLiveDrop> snapshotDrops)
        {
            if (snapshotDrops == null) return;
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (DungeonLiveDrop drop in snapshotDrops)
            {
                if (drop == null) continue;
                listed.Add(drop.Key);
                if (entries.TryGetValue(drop.Key, out FloorDropEntry known) && known.Level == level)
                {
                    known.X = drop.X;
                    known.Y = drop.Y;
                    // d-floor3: a snapshot never lowers a known reservation to 0 (FloorDropReservationRule.KeepKnown).
                    known.ReservedTo = FloorDropReservationRule.KeepKnown(known.ReservedTo, drop.ReservedTo);
                    known.Listed = true;
                    known.ListedHolder = holder;
                    known.ListedSequence = sequence;
                }
            }
            var gone = new List<FloorDropEntry>();
            foreach (FloorDropEntry entry in entries.Values)
            {
                if (entry.Level != level || listed.Contains(entry.NetId)) continue;
                if (entry.Listed && (entry.ListedHolder != holder || sequence > entry.ListedSequence)) gone.Add(entry);
            }
            foreach (FloorDropEntry entry in gone) Forget(entry);
        }

        internal void Clear()
        {
            entries.Clear();
            jsonBytesByLevel.Clear();
            jsonBytesTotal = 0L;
        }
    }

    /// <summary>What one forget removed, per table. All zero when nothing was forgotten.</summary>
    internal readonly struct FloorDropForgetResult
    {
        internal FloorDropForgetResult(int entries, int levels, int reservations, int snapshots, int killRecords)
        {
            Entries = entries; Levels = levels; Reservations = reservations; Snapshots = snapshots;
            KillRecords = killRecords;
        }

        /// <summary>Registry entries removed.</summary>
        internal int Entries { get; }
        /// <summary>Drop-to-floor map rows removed.</summary>
        internal int Levels { get; }
        /// <summary>Reservation rows removed.</summary>
        internal int Reservations { get; }
        /// <summary>Latest floor snapshots removed.</summary>
        internal int Snapshots { get; }
        internal int KillRecords { get; }
        internal int Total => Entries + Levels + Reservations + Snapshots + KillRecords;
    }

    /// <summary>
    /// P2D-S10. The host forgets the floor drops of a floor nobody occupies. Floor drops live only as long as their floor is
    /// loaded: the native unload marks them collected and sends no collect (TextureDrawer.cs:234-238), so the host's
    /// registry, its drop-to-floor map, its reservation map and its latest snapshot of an empty floor describe drops that no
    /// longer exist. Left in place they count against the 256 per floor and the 1024 in all, until a new floor drop is
    /// refused and a member's drop cannot be claimed. Pure: the caller supplies the occupancy, and the host's ledger is the
    /// only source of it (a member's mirror is never asked).
    /// </summary>
    internal static class FloorDropForgetRule
    {
        /// <summary>Every floor named by a host drop table or floor-kill verifier table.</summary>
        internal static List<int> KnownLevels(FloorDropRegistry registry, IDictionary<string, int> dropLevels,
            IDictionary<int, DungeonFloorLiveSnapshot> snapshots, FloorKillRecord floorKills = null)
        {
            var known = new HashSet<int>();
            if (registry != null) foreach (int level in registry.Levels()) known.Add(level);
            if (dropLevels != null) foreach (int level in dropLevels.Values) known.Add(level);
            if (snapshots != null) foreach (int level in snapshots.Keys) known.Add(level);
            if (floorKills != null) foreach (int level in floorKills.Levels()) known.Add(level);
            return new List<int>(known);
        }

        /// <summary>
        /// The floors to forget, each once: those with no occupant in the host's ledger that the host does not itself have
        /// loaded (the ledger may trail the native load by a moment). Without a way to read occupancy nothing is forgotten.
        /// </summary>
        /// <param name="occupied">True when the host's ledger records an occupant on the floor (an approved entry counts).</param>
        /// <param name="loadedHere">True when this machine has the floor loaded now.</param>
        internal static List<int> UnoccupiedLevels(IEnumerable<int> known, Func<int, bool> occupied, Func<int, bool> loadedHere)
        {
            var levels = new List<int>();
            if (known == null || occupied == null) return levels;
            var seen = new HashSet<int>();
            foreach (int level in known)
            {
                if (!seen.Add(level)) continue;
                if (occupied(level) || (loadedHere != null && loadedHere(level))) continue;
                levels.Add(level);
            }
            return levels;
        }

        // The floor a drop belongs to: the level map first, else the registry entry. False when no table places it.
        private static bool TryLevelOf(string netId, FloorDropRegistry registry, IDictionary<string, int> dropLevels, out int level)
        {
            if (dropLevels != null && dropLevels.TryGetValue(netId, out level)) return true;
            if (registry != null && registry.TryGet(netId, out FloorDropEntry entry))
            {
                level = entry.Level;
                return true;
            }
            level = 0;
            return false;
        }

        /// <summary>
        /// Forgets the named floors in every table: the reservations first (a reservation finds its floor through the level
        /// map or the registry entry, so both must still be there), then the level map, the registry and the snapshots. A
        /// reservation no table can place on a floor is not touched.
        /// </summary>
        internal static FloorDropForgetResult Forget(IList<int> levels, FloorDropRegistry registry,
            IDictionary<string, int> dropLevels, IDictionary<string, ulong> reservations,
            IDictionary<int, DungeonFloorLiveSnapshot> snapshots, FloorKillRecord floorKills = null)
        {
            if (levels == null || levels.Count == 0) return default(FloorDropForgetResult);
            var doomed = new HashSet<int>(levels);
            int reservationRows = 0;
            if (reservations != null)
            {
                var gone = new List<string>();
                foreach (string netId in reservations.Keys)
                    if (TryLevelOf(netId, registry, dropLevels, out int level) && doomed.Contains(level)) gone.Add(netId);
                foreach (string netId in gone) if (reservations.Remove(netId)) reservationRows++;
            }
            int levelRows = 0;
            if (dropLevels != null)
            {
                var gone = new List<string>();
                foreach (KeyValuePair<string, int> pair in dropLevels)
                    if (doomed.Contains(pair.Value)) gone.Add(pair.Key);
                foreach (string netId in gone) if (dropLevels.Remove(netId)) levelRows++;
            }
            int entries = 0;
            if (registry != null)
                foreach (int level in doomed) entries += registry.RemoveLevel(level);
            int snapshotRows = 0;
            if (snapshots != null)
                foreach (int level in doomed) if (snapshots.Remove(level)) snapshotRows++;
            int killRecords = floorKills?.ForgetLevels(levels) ?? 0;
            return new FloorDropForgetResult(entries, levelRows, reservationRows, snapshotRows, killRecords);
        }
    }

    /// <summary>Which host table answers a claim: the host's own drop object, or the floor registry for a drop the host is not on.</summary>
    internal static class FloorClaimRoute
    {
        internal static bool UsesRegistry(bool hostObjectKnown, bool registryKnows) => !hostObjectKnown && registryKnows;
    }

    /// <summary>
    /// The killer of record for a floor death the holder granted or ran itself (decisions 102 and 104, note DX). A
    /// judged kill names its attacker; the holder's own native kill names the holder. Never the shared-hit map.
    /// </summary>
    internal static class FloorMobKillRule
    {
        internal static ulong Killer(bool judged, ulong judgedKiller, ulong holder)
        {
            if (judged) return judgedKiller;
            return holder;
        }
    }

    /// <summary>The reach of a floor claim, decided by the holder's snapshot (decision DX). The request is never read.</summary>
    internal static class FloorClaimReach
    {
        /// <summary>
        /// True only when the claimant has a position in the latest snapshot, the drop has a registry position, and
        /// the distance in the plane is within the claim bound. A claimant missing from the snapshot is refused.
        /// </summary>
        internal static bool Admits(bool claimantInSnapshot, int claimantX, int claimantY, bool dropKnown, int dropX, int dropY)
        {
            if (!claimantInSnapshot || !dropKnown) return false;
            return DropClaimPolicy.IsWithinClaimReach(true, claimantX, claimantY, dropX, dropY);
        }

        /// <summary>Finds the claimant's position in one snapshot. False when the snapshot does not list it.</summary>
        internal static bool TryFindOccupant(DungeonFloorLiveSnapshot snapshot, ulong steamId, out int x, out int y)
        {
            x = 0;
            y = 0;
            if (snapshot == null || steamId == 0UL) return false;
            for (int i = 0; i < snapshot.OccupantCount; i++)
            {
                DungeonLiveOccupant occupant = snapshot.GetOccupant(i);
                if (occupant.SteamId != steamId) continue;
                x = occupant.X;
                y = occupant.Y;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// d-wgo7c. The floor relay of a partial collect (decision 102, as sub-type 27 relays a floor drop): the floor's occupants,
    /// never the sender and never the host, which the winner names separately. A non-occupant is never a recipient.
    /// </summary>
    internal static class FloorPartialRelayRule
    {
        internal static List<ulong> Recipients(IList<ulong> occupantsOfFloor, ulong sender, ulong host) =>
            DungeonFloorLiveRelay.Recipients(occupantsOfFloor, sender, host);
    }
}
