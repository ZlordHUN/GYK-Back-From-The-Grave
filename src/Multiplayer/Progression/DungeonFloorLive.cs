using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for the live state of a floor (decision 97, slice d-floor2b2): the object
    // keys every machine computes the same way, the host's rule that admits a holder's
    // snapshot and relays it, the occupant's rule, and the relay recipients. No game, Unity
    // or Steam types live here. The holder's capture is in DungeonFloorLiveSync.cs, and the
    // send and receive loop is in DungeonEntrySync.cs. Nothing here applies state to a
    // native floor; the mirror that does that is a later slice.

    /// <summary>
    /// The key of one floor object, the same on every machine that runs the floor. Three kinds:
    /// a static object (level, placed-room ordinal, interior ordinal, species, quantized
    /// coordinates), a spawner (level, quantized coordinates) and a mob slot (its spawner and the
    /// mob's index in that spawner's list). Build keys only with <see cref="DungeonFloorKeys"/>.
    /// </summary>
    internal readonly struct DungeonFloorObjectKey : IEquatable<DungeonFloorObjectKey>
    {
        internal const byte StaticKind = 1;
        internal const byte SpawnerKind = 2;
        internal const byte MobSlotKind = 3;

        internal DungeonFloorObjectKey(byte kind, int level, int first, int second, int third, string name)
        {
            Kind = kind; Level = level; First = first; Second = second; Third = third; Name = name;
        }

        internal byte Kind { get; }
        internal int Level { get; }
        // Static: room ordinal. Spawner and mob slot: quantized x.
        internal int First { get; }
        // Static: interior ordinal. Spawner and mob slot: quantized y.
        internal int Second { get; }
        // Static: quantized x. Mob slot: slot index. Spawner: unused (0).
        internal int Third { get; }
        // Static: species. Otherwise empty.
        internal string Name { get; }

        public bool Equals(DungeonFloorObjectKey other) =>
            Kind == other.Kind && Level == other.Level && First == other.First && Second == other.Second &&
            Third == other.Third && string.Equals(Name, other.Name, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is DungeonFloorObjectKey other && Equals(other);

        public override int GetHashCode() => unchecked(((Kind * 31 + Level) * 31 + First) * 31 + Second) * 31 +
            Third + (Name == null ? 0 : StringComparer.Ordinal.GetHashCode(Name));

        public override string ToString() =>
            Kind + ":" + Level + ":" + First + ":" + Second + ":" + Third + ":" + (Name ?? "");
    }

    /// <summary>One static object of a room, as the room's interior list places it.</summary>
    internal readonly struct DungeonStaticPlacement
    {
        internal DungeonStaticPlacement(int interiorOrdinal, string objId, int x, int y)
        {
            InteriorOrdinal = interiorOrdinal; ObjId = objId; X = x; Y = y;
        }

        // The object's index in the room's interior list, before any chance roll skips it.
        internal int InteriorOrdinal { get; }
        internal string ObjId { get; }
        // Quantized coordinates.
        internal int X { get; }
        internal int Y { get; }
    }

    /// <summary>
    /// The key rules. Room order is the native order: the main walker's placed rooms, then each
    /// sub walker's placed rooms in list order (TextureDrawer.PlaceRooms). Interior order is the
    /// room's interior list (DungeonRoomInterior.DrawRoom). Both are data order, not timing.
    /// </summary>
    internal static class DungeonFloorKeys
    {
        // The largest mob slot index the key accepts. It matches DungeonFloorLiveSnapshot.MaxSlotIndex.
        internal const int MaxSlot = DungeonFloorLiveSnapshot.MaxSlotIndex;

        internal static bool TryStatic(int level, int roomOrdinal, int interiorOrdinal, string objId, int x, int y,
            out DungeonFloorObjectKey key)
        {
            key = default(DungeonFloorObjectKey);
            if (!DungeonFloorReference.IsLevelValid(level) || roomOrdinal < 0 || interiorOrdinal < 0 || string.IsNullOrEmpty(objId))
                return false;
            key = new DungeonFloorObjectKey(DungeonFloorObjectKey.StaticKind, level, roomOrdinal, interiorOrdinal, x, objId);
            return true;
        }

        internal static bool TrySpawner(int level, int x, int y, out DungeonFloorObjectKey key)
        {
            key = default(DungeonFloorObjectKey);
            if (!DungeonFloorReference.IsLevelValid(level)) return false;
            key = new DungeonFloorObjectKey(DungeonFloorObjectKey.SpawnerKind, level, x, y, 0, null);
            return true;
        }

        internal static bool TryMobSlot(DungeonFloorObjectKey spawner, int slot, out DungeonFloorObjectKey key)
        {
            key = default(DungeonFloorObjectKey);
            if (spawner.Kind != DungeonFloorObjectKey.SpawnerKind || slot < 0 || slot > MaxSlot) return false;
            key = new DungeonFloorObjectKey(DungeonFloorObjectKey.MobSlotKind, spawner.Level, spawner.First, spawner.Second, slot, null);
            return true;
        }

        /// <summary>
        /// The static keys of one floor. The outer list is the rooms in native order; each inner
        /// list holds that room's placed objects. Room ordinal is the outer index, so a skipped
        /// room or object keeps the ordinals of the others.
        /// </summary>
        internal static bool TryStaticKeys(int level, IList<IList<DungeonStaticPlacement>> roomsInNativeOrder,
            out List<DungeonFloorObjectKey> keys)
        {
            keys = null;
            if (roomsInNativeOrder == null) return false;
            var result = new List<DungeonFloorObjectKey>();
            for (int room = 0; room < roomsInNativeOrder.Count; room++)
            {
                IList<DungeonStaticPlacement> placed = roomsInNativeOrder[room];
                if (placed == null) return false;
                for (int i = 0; i < placed.Count; i++)
                {
                    DungeonStaticPlacement item = placed[i];
                    DungeonFloorObjectKey key;
                    if (!TryStatic(level, room, item.InteriorOrdinal, item.ObjId, item.X, item.Y, out key)) return false;
                    result.Add(key);
                }
            }
            keys = result;
            return true;
        }
    }

    /// <summary>
    /// The latest live snapshot per floor, in session-only memory. A record names the holder that
    /// sent it. A snapshot is newer when its holder differs from the recorded one (a handoff starts
    /// a new sequence base), or when its sequence is higher than the recorded one. Cleared with the session.
    /// </summary>
    internal sealed class DungeonFloorLiveBook
    {
        private sealed class Record
        {
            internal ulong Holder;
            internal DungeonFloorLiveSnapshot Snapshot;
        }

        private readonly Dictionary<int, Record> latest = new Dictionary<int, Record>();

        internal bool IsNewer(int level, ulong holder, ulong sequence)
        {
            Record record;
            if (!latest.TryGetValue(level, out record)) return true;
            if (record.Holder != holder) return true;
            return sequence > record.Snapshot.Sequence;
        }

        internal bool Admit(ulong holder, DungeonFloorLiveSnapshot snapshot)
        {
            if (snapshot == null || holder == 0 || !IsNewer(snapshot.Level, holder, snapshot.Sequence)) return false;
            latest[snapshot.Level] = new Record { Holder = holder, Snapshot = snapshot };
            return true;
        }

        internal bool TryGet(int level, out ulong holder, out DungeonFloorLiveSnapshot snapshot)
        {
            holder = 0;
            snapshot = null;
            Record record;
            if (!latest.TryGetValue(level, out record)) return false;
            holder = record.Holder;
            snapshot = record.Snapshot;
            return true;
        }

        internal void Clear() => latest.Clear();
    }

    /// <summary>Why the host refused a holder's live snapshot. None means admitted and relayed.</summary>
    internal enum DungeonFloorLiveRefusal : byte
    {
        None = 0,
        NotAdmitted = 1,
        WrongSession = 2,
        NotHolder = 3,
        InvalidSnapshot = 4,
        ReferenceUnavailable = 5,
        ReferenceMismatch = 6,
        NotNewer = 7
    }

    /// <summary>
    /// The host's rule for a holder's live snapshot. The sender must be admitted under the current
    /// session and must be the floor's holder (TryGetHolder, which is the host while it is on the
    /// floor). The snapshot's floor reference must equal the host's own reference for that level,
    /// and its sequence must be newer. The caller supplies every fact.
    /// </summary>
    internal static class DungeonFloorLiveHostRule
    {
        /// <param name="admitted">The sender is admitted under this session (the host itself counts as admitted).</param>
        /// <param name="sessionMatches">The frame is bound to the current lobby and session epoch.</param>
        /// <param name="actorMatches">The frame names the authenticated sender as its holder.</param>
        /// <param name="hasHolder">The ledger names a holder for the floor.</param>
        /// <param name="holder">The ledger's holder for the floor.</param>
        /// <param name="canonical">The host's own reference for the floor.</param>
        /// <param name="newer">The sequence is newer than the latest admitted for the floor (DungeonFloorLiveBook.IsNewer).</param>
        internal static DungeonFloorLiveRefusal Decide(bool admitted, bool sessionMatches, bool actorMatches,
            ulong sender, bool hasHolder, ulong holder, DungeonFloorReference canonical,
            DungeonFloorLiveSnapshot snapshot, bool newer)
        {
            if (!admitted) return DungeonFloorLiveRefusal.NotAdmitted;
            if (!sessionMatches) return DungeonFloorLiveRefusal.WrongSession;
            if (snapshot == null || !IsWithinBounds(snapshot)) return DungeonFloorLiveRefusal.InvalidSnapshot;
            if (sender == 0 || !actorMatches || !hasHolder || holder != sender) return DungeonFloorLiveRefusal.NotHolder;
            if (canonical == null || canonical.Level != snapshot.Level) return DungeonFloorLiveRefusal.ReferenceUnavailable;
            if (!snapshot.Reference.Equals(canonical)) return DungeonFloorLiveRefusal.ReferenceMismatch;
            if (!newer) return DungeonFloorLiveRefusal.NotNewer;
            return DungeonFloorLiveRefusal.None;
        }

        internal static bool IsWithinBounds(DungeonFloorLiveSnapshot snapshot) =>
            snapshot.MobCount <= DungeonFloorLiveSnapshot.MaxMobsPerFloor &&
            snapshot.DropCount <= DungeonFloorLiveSnapshot.MaxDropsPerFloor;
    }

    /// <summary>Why an occupant refused a relayed live snapshot. None means admitted.</summary>
    internal enum DungeonFloorLiveOccupantRefusal : byte
    {
        None = 0,
        NotFromHost = 1,
        WrongSession = 2,
        NotOnFloor = 3,
        InvalidSnapshot = 4,
        NotNewer = 5
    }

    /// <summary>
    /// The occupant's rule for a relayed live snapshot. Only the host relays, only in the current
    /// session, only for the floor the occupant stands on, and only when newer. Nothing is applied.
    /// </summary>
    internal static class DungeonFloorLiveOccupantRule
    {
        internal static DungeonFloorLiveOccupantRefusal Decide(bool fromHost, bool sessionMatches, bool onFloor,
            DungeonFloorLiveSnapshot snapshot, bool newer)
        {
            if (!fromHost) return DungeonFloorLiveOccupantRefusal.NotFromHost;
            if (!sessionMatches) return DungeonFloorLiveOccupantRefusal.WrongSession;
            if (!onFloor) return DungeonFloorLiveOccupantRefusal.NotOnFloor;
            if (snapshot == null || !DungeonFloorLiveHostRule.IsWithinBounds(snapshot))
                return DungeonFloorLiveOccupantRefusal.InvalidSnapshot;
            if (!newer) return DungeonFloorLiveOccupantRefusal.NotNewer;
            return DungeonFloorLiveOccupantRefusal.None;
        }
    }

    /// <summary>The host's relay list: a floor's occupants except the sender and the host, in ascending Steam id.</summary>
    internal static class DungeonFloorLiveRelay
    {
        internal static List<ulong> Recipients(IList<ulong> occupantsOfFloor, ulong sender, ulong host)
        {
            var list = new List<ulong>();
            if (occupantsOfFloor == null) return list;
            foreach (ulong steamId in occupantsOfFloor)
                if (steamId != 0 && steamId != sender && steamId != host && !list.Contains(steamId)) list.Add(steamId);
            list.Sort();
            return list;
        }
    }
}
