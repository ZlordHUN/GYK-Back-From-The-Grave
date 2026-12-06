using System;
using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Which step of an entry a frame is. Wire values, opcode 135.</summary>
    internal enum DungeonEntryKind : byte
    {
        /// <summary>Guest to host: "may I enter this floor, which I hold as this reference".</summary>
        Request = 1,

        /// <summary>Host to guest: the answer to one request. Code 0 is approval, otherwise a refusal.</summary>
        Decision = 2,

        /// <summary>Guest to host: the approved guest is on the floor now.</summary>
        Entered = 3,

        /// <summary>Guest to host: the guest left the floor, died, or gave up. Code is the reason.</summary>
        Left = 4,

        /// <summary>Host to members: admitted occupants plus authoritative holder tenure for each occupied floor.</summary>
        Occupancy = 5,

        /// <summary>
        /// Guest to host: the floor row the sender drew (adoption) or saved (update). Frame
        /// version 2; the other kinds stay on version 1.
        /// </summary>
        FloorRow = 6,

        /// <summary>
        /// The holder to the host, and the host to the floor's other occupants: the live state of
        /// the floor the sender holds (mobs and ground drops, quantized). Frame version 3. The host
        /// relays it unchanged and keeps the latest per floor.
        /// </summary>
        FloorLive = 7
    }

    /// <summary>A bounded reason a frame was refused, so a diagnostic names the rule and nothing else.</summary>
    internal enum DungeonEntryCodecFailure : byte
    {
        None = 0,
        WrongLength = 1,
        UnsupportedVersion = 2,
        UnknownKind = 3,
        MissingLobby = 4,
        MissingSessionEpoch = 5,
        MissingActor = 6,
        MissingAttempt = 7,
        LevelOutOfRange = 8,
        InvalidCode = 9,
        InvalidReference = 10,
        UnexpectedField = 11,
        TooManyOccupants = 12,
        InvalidOccupant = 13,
        DuplicateOccupant = 14,
        InvalidFloorRow = 15,
        InvalidFloorLive = 16,
        InvalidOccupancyAuthority = 17
    }

    /// <summary>One admitted occupant and the host's authority record for its floor.</summary>
    internal readonly struct DungeonEntryOccupant
    {
        internal DungeonEntryOccupant(ulong steamId, int level, ulong holderSteamId, ulong holderGeneration)
        {
            SteamId = steamId; Level = level; HolderSteamId = holderSteamId; HolderGeneration = holderGeneration;
        }

        internal ulong SteamId { get; }
        internal int Level { get; }
        internal ulong HolderSteamId { get; }
        internal ulong HolderGeneration { get; }
    }

    /// <summary>
    /// One guest floor row as the holder sends it: the native row fields and every saved
    /// object in row order. Built only by <see cref="TryCreate"/>, which applies the same
    /// bounds the decoder applies, so a frame never carries a row the host would refuse.
    /// </summary>
    internal sealed class DungeonEntryFloorRow
    {
        internal const int MaxNameBytes = 256;

        private DungeonEntryFloorRow(int level, string presetName, int seed, int randomCalls, bool isCompleted,
            DungeonEntryObjectFact[] objects, DungeonFloorReference reference)
        {
            Level = level; PresetName = presetName; Seed = seed; RandomCalls = randomCalls;
            IsCompleted = isCompleted; objectFacts = objects; Reference = reference;
        }

        private readonly DungeonEntryObjectFact[] objectFacts;

        internal int Level { get; }
        internal string PresetName { get; }
        internal int Seed { get; }
        internal int RandomCalls { get; }
        internal bool IsCompleted { get; }

        /// <summary>The native row is empty when no preset name is saved; the name is saved with the first save.</summary>
        internal bool IsEmpty => PresetName.Length == 0;

        /// <summary>The canonical identity of this row: level, seed, random calls and the object digest.</summary>
        internal DungeonFloorReference Reference { get; }

        internal int ObjectCount => objectFacts.Length;

        internal DungeonEntryObjectFact GetObject(int index) => objectFacts[index];

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool IsValidName(string name, out int bytes)
        {
            bytes = 0;
            if (name == null) return false;
            try { bytes = StrictUtf8.GetByteCount(name); }
            catch (EncoderFallbackException) { return false; }
            return bytes <= MaxNameBytes;
        }

        internal static bool TryCreate(int level, string presetName, int seed, int randomCalls, bool isCompleted,
            IList<DungeonEntryObjectFact> objects, out DungeonEntryFloorRow row)
        {
            row = null;
            int nameBytes;
            if (!IsValidName(presetName, out nameBytes) || objects == null ||
                !DungeonFloorReference.IsLevelValid(level) || seed < -1 || randomCalls < 0 ||
                (presetName.Length != 0 && seed < 0) || objects.Count > DungeonFloorReference.MaxObjectsPerFloor)
                return false;
            var copy = new DungeonEntryObjectFact[objects.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                DungeonEntryObjectFact item = objects[i];
                int bytes;
                if (!IsValidName(item.Name, out bytes) || float.IsNaN(item.X) || float.IsInfinity(item.X) ||
                    float.IsNaN(item.Y) || float.IsInfinity(item.Y) || item.Type > 1 ||
                    (item.Type == 1 && !item.Alive)) return false;
                copy[i] = item;
            }
            DungeonFloorReference reference;
            if (!DungeonFloorReference.TryCreate(level, seed, randomCalls, copy, out reference)) return false;
            row = new DungeonEntryFloorRow(level, presetName, seed, randomCalls, isCompleted, copy, reference);
            return true;
        }

        // Exact byte count of this row on the wire, after the header.
        internal int TailBytes()
        {
            int nameBytes = StrictUtf8.GetByteCount(PresetName);
            int total = DungeonEntryCodec.FloorRowFixedTailBytes + nameBytes;
            foreach (DungeonEntryObjectFact item in objectFacts)
                total += DungeonEntryCodec.FloorRowObjectFixedBytes + StrictUtf8.GetByteCount(item.Name);
            return total;
        }
    }

    /// <summary>
    /// One live mob on a floor, as the holder sends it. Its slot key is the spawner's quantized
    /// coordinates and the mob's index in that spawner's list. Positions are quantized the way
    /// IntVector2 quantizes them. Hit points are the native float.
    /// </summary>
    internal sealed class DungeonLiveMob
    {
        internal DungeonLiveMob(int spawnerX, int spawnerY, int slot, string objId, int x, int y, float hp, bool alive)
        {
            SpawnerX = spawnerX; SpawnerY = spawnerY; Slot = slot; ObjId = objId;
            X = x; Y = y; Hp = hp; Alive = alive;
        }

        internal int SpawnerX { get; }
        internal int SpawnerY { get; }
        internal int Slot { get; }
        /// <summary>The species (WorldGameObject.obj_id).</summary>
        internal string ObjId { get; }
        internal int X { get; }
        internal int Y { get; }
        internal float Hp { get; }
        internal bool Alive { get; }
    }

    /// <summary>
    /// One ground drop on a floor: a bounded drop key, the item id, the stack count, the quantized
    /// position, and the member it is reserved to (0 for none).
    /// </summary>
    internal sealed class DungeonLiveDrop
    {
        internal DungeonLiveDrop(string key, string itemId, int count, int x, int y, ulong reservedTo)
        {
            Key = key; ItemId = itemId; Count = count; X = x; Y = y; ReservedTo = reservedTo;
        }

        internal string Key { get; }
        internal string ItemId { get; }
        internal int Count { get; }
        internal int X { get; }
        internal int Y { get; }
        internal ulong ReservedTo { get; }
    }

    /// <summary>
    /// One occupant of a floor and the position the holder sees its avatar at, in the floor's own
    /// quantized coordinates. The host's floor reach check reads it (decision DX).
    /// </summary>
    internal sealed class DungeonLiveOccupant
    {
        internal DungeonLiveOccupant(ulong steamId, int x, int y)
        {
            SteamId = steamId; X = x; Y = y;
        }

        internal ulong SteamId { get; }
        internal int X { get; }
        internal int Y { get; }
    }

    /// <summary>
    /// The live state of one floor as its holder sends it: the floor reference, the holder's
    /// sequence number, and every live mob and ground drop. Built only by <see cref="TryCreate"/>,
    /// which applies the bounds below, so a snapshot is refused whole and never cut.
    /// The bounds are chosen, not measured (DUNGEON_SAVED_STATE.md, "Live floor snapshot").
    /// </summary>
    internal sealed class DungeonFloorLiveSnapshot
    {
        internal const int MaxMobsPerFloor = 512;
        internal const int MaxDropsPerFloor = 256;
        // The occupants of one floor with a position in the snapshot (decision DX). Four players, with headroom.
        internal const int MaxOccupantsPerFloor = 8;
        // The slot index is the mob's place in its spawner's list, 0 to 255.
        internal const int MaxSlotIndex = 255;
        internal const int MaxDropKeyBytes = 32;
        internal const int MaxStackCount = 65535;
        // The snapshot body bound, the same as a floor row's.
        internal const int MaxBodyBytes = 512 * 1024;
        // Sequence (8), seed (4), random calls (4), object count (4), digest (32), mob count (2), drop count (2),
        // occupant count (2).
        internal const int FixedTailBytes = 8 + 4 + 4 + 4 + DungeonFloorReference.DigestBytes + 2 + 2 + 2;
        // Per mob, without its species name: spawner x and y (8), slot (2), x and y (8), hp (4), alive (1).
        internal const int MobFixedBytes = 23;
        // Per drop, without its two names: count (4), x and y (8), reserved member (8).
        internal const int DropFixedBytes = 20;
        // Per occupant, without anything else: steam id (8), x (4) and y (4).
        internal const int OccupantFixedBytes = 16;

        private readonly DungeonLiveMob[] mobs;
        private readonly DungeonLiveDrop[] drops;
        private readonly DungeonLiveOccupant[] occupants;

        private DungeonFloorLiveSnapshot(int level, ulong sequence, DungeonFloorReference reference,
            DungeonLiveMob[] mobList, DungeonLiveDrop[] dropList, DungeonLiveOccupant[] occupantList)
        {
            Level = level; Sequence = sequence; Reference = reference; mobs = mobList; drops = dropList;
            occupants = occupantList;
        }

        internal int Level { get; }
        internal ulong Sequence { get; }
        internal DungeonFloorReference Reference { get; }
        internal int MobCount => mobs.Length;
        internal int DropCount => drops.Length;
        internal int OccupantCount => occupants.Length;
        internal DungeonLiveMob GetMob(int index) => mobs[index];
        internal DungeonLiveDrop GetDrop(int index) => drops[index];
        internal DungeonLiveOccupant GetOccupant(int index) => occupants[index];

        internal static bool TryCreate(int level, ulong sequence, DungeonFloorReference reference,
            IList<DungeonLiveMob> mobList, IList<DungeonLiveDrop> dropList, out DungeonFloorLiveSnapshot snapshot)
        {
            return TryCreate(level, sequence, reference, mobList, dropList, new List<DungeonLiveOccupant>(), out snapshot);
        }

        internal static bool TryCreate(int level, ulong sequence, DungeonFloorReference reference,
            IList<DungeonLiveMob> mobList, IList<DungeonLiveDrop> dropList, IList<DungeonLiveOccupant> occupantList,
            out DungeonFloorLiveSnapshot snapshot)
        {
            snapshot = null;
            if (!DungeonFloorReference.IsLevelValid(level) || sequence == 0 || reference == null ||
                reference.Level != level || mobList == null || dropList == null || occupantList == null ||
                mobList.Count > MaxMobsPerFloor || dropList.Count > MaxDropsPerFloor ||
                occupantList.Count > MaxOccupantsPerFloor) return false;
            // A slot key (spawner and slot) and a drop key name one object each, so a repeat is refused.
            var slotKeys = new HashSet<string>();
            var mobCopy = new DungeonLiveMob[mobList.Count];
            for (int i = 0; i < mobCopy.Length; i++)
            {
                DungeonLiveMob item = mobList[i];
                if (item == null || !IsMobValid(item)) return false;
                if (!slotKeys.Add(item.SpawnerX + ":" + item.SpawnerY + ":" + item.Slot)) return false;
                mobCopy[i] = item;
            }
            var dropKeys = new HashSet<string>(StringComparer.Ordinal);
            var dropCopy = new DungeonLiveDrop[dropList.Count];
            for (int i = 0; i < dropCopy.Length; i++)
            {
                DungeonLiveDrop item = dropList[i];
                if (item == null || !IsDropValid(item) || !dropKeys.Add(item.Key)) return false;
                dropCopy[i] = item;
            }
            var occupantKeys = new HashSet<ulong>();
            var occupantCopy = new DungeonLiveOccupant[occupantList.Count];
            for (int i = 0; i < occupantCopy.Length; i++)
            {
                DungeonLiveOccupant item = occupantList[i];
                if (item == null || item.SteamId == 0UL || !occupantKeys.Add(item.SteamId)) return false;
                occupantCopy[i] = item;
            }
            var built = new DungeonFloorLiveSnapshot(level, sequence, reference, mobCopy, dropCopy, occupantCopy);
            if (DungeonEntryCodec.HeaderBytes + built.TailBytes() > MaxBodyBytes) return false;
            snapshot = built;
            return true;
        }

        internal static bool IsMobValid(DungeonLiveMob item)
        {
            int bytes;
            return item.Slot >= 0 && item.Slot <= MaxSlotIndex && item.ObjId != null &&
                DungeonEntryFloorRow.IsValidName(item.ObjId, out bytes) && bytes > 0 &&
                !float.IsNaN(item.Hp) && !float.IsInfinity(item.Hp) && item.Hp >= 0f;
        }

        internal static bool IsDropValid(DungeonLiveDrop item)
        {
            int keyBytes, itemBytes;
            return item.Key != null && item.ItemId != null &&
                DungeonEntryFloorRow.IsValidName(item.Key, out keyBytes) && keyBytes > 0 && keyBytes <= MaxDropKeyBytes &&
                DungeonEntryFloorRow.IsValidName(item.ItemId, out itemBytes) && itemBytes > 0 &&
                item.Count >= 1 && item.Count <= MaxStackCount;
        }

        // Exact byte count of the tail on the wire, after the header.
        internal int TailBytes()
        {
            int total = FixedTailBytes;
            int bytes;
            foreach (DungeonLiveMob item in mobs)
            {
                DungeonEntryFloorRow.IsValidName(item.ObjId, out bytes);
                total += MobFixedBytes + 2 + bytes;
            }
            foreach (DungeonLiveDrop item in drops)
            {
                DungeonEntryFloorRow.IsValidName(item.Key, out bytes);
                total += DropFixedBytes + 2 + bytes;
                DungeonEntryFloorRow.IsValidName(item.ItemId, out bytes);
                total += 2 + bytes;
            }
            total += occupants.Length * OccupantFixedBytes;
            return total;
        }
    }

    /// <summary>
    /// One valid entry frame. Frames are built only by the factories below, and
    /// the decoder applies the same rules, so a caller never holds a half-checked frame.
    /// </summary>
    internal sealed class DungeonEntryFrame
    {
        private static readonly IList<DungeonEntryOccupant> NoOccupants = new DungeonEntryOccupant[0];

        private DungeonEntryFrame(DungeonEntryKind kind, ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, int level, byte code, DungeonFloorReference reference, IList<DungeonEntryOccupant> occupants)
        {
            Kind = kind; LobbyId = lobbyId; SessionEpoch = sessionEpoch; ActorSteamId = actorSteamId;
            Attempt = attempt; Level = level; Code = code; Reference = reference; Occupants = occupants;
        }

        internal DungeonEntryKind Kind { get; }
        internal ulong LobbyId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong ActorSteamId { get; }
        internal uint Attempt { get; }
        internal int Level { get; }
        internal ulong OccupancyRevision { get; private set; }

        /// <summary>Refusal reason for a decision (0 is approval), or leave reason for a leave; else 0.</summary>
        internal byte Code { get; }

        /// <summary>The guest's floor reference; only on a request.</summary>
        internal DungeonFloorReference Reference { get; }

        /// <summary>The admitted occupants; only on an occupancy frame.</summary>
        internal IList<DungeonEntryOccupant> Occupants { get; }

        /// <summary>The floor row this frame carries; only on a floor-row frame.</summary>
        internal DungeonEntryFloorRow FloorRow { get; private set; }

        /// <summary>The live floor state this frame carries; only on a live frame.</summary>
        internal DungeonFloorLiveSnapshot FloorLive { get; private set; }

        /// <summary>Whether this frame is bound to exactly this lobby and session epoch.</summary>
        internal bool IsBoundTo(ulong lobbyId, ulong sessionEpoch) =>
            lobbyId != 0 && sessionEpoch != 0 && LobbyId == lobbyId && SessionEpoch == sessionEpoch;

        internal static bool TryCreateRequest(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, DungeonFloorReference reference, out DungeonEntryFrame frame)
        {
            frame = null;
            if (reference == null) return false;
            return TryBuild(DungeonEntryKind.Request, lobbyId, sessionEpoch, actorSteamId, attempt,
                reference.Level, 0, reference, null, out frame);
        }

        internal static bool TryCreateDecision(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, int level, DungeonEntryRefusal refusal, out DungeonEntryFrame frame)
        {
            return TryBuild(DungeonEntryKind.Decision, lobbyId, sessionEpoch, actorSteamId, attempt,
                level, (byte)refusal, null, null, out frame);
        }

        internal static bool TryCreateEntered(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, int level, out DungeonEntryFrame frame)
        {
            return TryBuild(DungeonEntryKind.Entered, lobbyId, sessionEpoch, actorSteamId, attempt,
                level, 0, null, null, out frame);
        }

        internal static bool TryCreateLeft(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, int level, DungeonEntryLeaveReason reason, out DungeonEntryFrame frame)
        {
            return TryBuild(DungeonEntryKind.Left, lobbyId, sessionEpoch, actorSteamId, attempt,
                level, (byte)reason, null, null, out frame);
        }

        internal static bool TryCreateFloorRow(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            uint attempt, DungeonEntryFloorRow row, out DungeonEntryFrame frame)
        {
            frame = null;
            if (row == null || !TryBuild(DungeonEntryKind.FloorRow, lobbyId, sessionEpoch, actorSteamId, attempt,
                row.Level, 0, null, null, out DungeonEntryFrame built)) return false;
            built.FloorRow = row;
            frame = built;
            return true;
        }

        internal static bool TryCreateFloorLive(ulong lobbyId, ulong sessionEpoch, ulong actorSteamId,
            DungeonFloorLiveSnapshot live, out DungeonEntryFrame frame)
        {
            frame = null;
            if (live == null || !TryBuild(DungeonEntryKind.FloorLive, lobbyId, sessionEpoch, actorSteamId, 0,
                live.Level, 0, null, null, out DungeonEntryFrame built)) return false;
            built.FloorLive = live;
            frame = built;
            return true;
        }

        internal static bool TryCreateOccupancy(ulong lobbyId, ulong sessionEpoch, ulong occupancyRevision,
            IList<DungeonEntryOccupant> occupants, out DungeonEntryFrame frame)
        {
            frame = null;
            if (occupancyRevision == 0UL || !TryBuild(DungeonEntryKind.Occupancy, lobbyId, sessionEpoch,
                0, 0, 0, 0, null, occupants ?? NoOccupants, out DungeonEntryFrame built)) return false;
            built.OccupancyRevision = occupancyRevision;
            frame = built;
            return true;
        }

        internal static bool TryBuild(DungeonEntryKind kind, ulong lobbyId, ulong sessionEpoch,
            ulong actorSteamId, uint attempt, int level, byte code, DungeonFloorReference reference,
            IList<DungeonEntryOccupant> occupants, out DungeonEntryFrame frame)
        {
            frame = null;
            if (DungeonEntryCodec.Validate(kind, lobbyId, sessionEpoch, actorSteamId, attempt, level, code,
                reference, occupants) != DungeonEntryCodecFailure.None) return false;
            IList<DungeonEntryOccupant> copy = null;
            if (occupants != null)
            {
                var list = new DungeonEntryOccupant[occupants.Count];
                for (int i = 0; i < list.Length; i++) list[i] = occupants[i];
                copy = list;
            }
            frame = new DungeonEntryFrame(kind, lobbyId, sessionEpoch, actorSteamId, attempt, level, code,
                reference, copy);
            return true;
        }
    }

    /// <summary>
    /// The binary body of one entry frame, after its opcode byte. Little-endian.
    /// Header, exactly 32 bytes: version (1), kind (1), level (1, zero on
    /// occupancy), code (1), attempt (4), lobby (8), session epoch (8), actor (8).
    /// Version 1 carries kinds 1 to 4. Kind 5 (occupancy) is version 4 and adds a host snapshot revision (8),
    /// count (2), and 25-byte rows (occupant id 8, level 1, holder id 8, holder generation 8). Kind 6 (floor row)
    /// is version 2. Kind 7 (live floor) is version 3. No other kind uses those versions.
    /// Tail by kind: a request adds seed (4, signed, at least -1), random calls (4),
    /// object count (4) and the 32-byte digest; an occupancy adds a count (2) and
    /// that many 25-byte authority rows. A floor row adds seed (4, signed),
    /// random calls (4), completed (1), preset name (2 length, UTF-8), object count (2)
    /// and that many objects: name (2 length, UTF-8), X (4 float), Y (4 float), type (1),
    /// alive (1). A live floor adds sequence (8), seed (4, signed), random calls (4), object count (4),
    /// the 32-byte digest, mob count (2) and that many mobs: spawner x and y (4 each, signed), slot (2),
    /// species (2 length, UTF-8), x and y (4 each, signed), hit points (4 float), alive (1); then drop
    /// count (2) and that many drops: drop key (2 length, UTF-8), item id (2 length, UTF-8), count (4),
    /// x and y (4 each, signed), reserved member (8). Other kinds have no tail.
    /// </summary>
    internal static class DungeonEntryCodec
    {
        internal const byte Version = 1;
        internal const byte FloorRowVersion = 2;
        internal const byte LiveVersion = 3;
        internal const byte OccupancyVersion = 4;
        internal const int HeaderBytes = 32;
        internal const int RequestTailBytes = 4 + 4 + 4 + DungeonFloorReference.DigestBytes;
        internal const int MaxOccupants = 64;
        internal const int OccupantBytes = 8 + 1 + 8 + 8;
        internal const int MaxRequestBytes = HeaderBytes + RequestTailBytes;
        internal const int MaxBodyBytes = HeaderBytes + 8 + 2 + MaxOccupants * OccupantBytes;
        // Fixed part of a floor-row tail: seed, random calls, completed, preset length, object count.
        internal const int FloorRowFixedTailBytes = 4 + 4 + 1 + 2 + 2;
        // Fixed part of one floor-row object: name length, X, Y, type, alive.
        internal const int FloorRowObjectFixedBytes = 2 + 4 + 4 + 1 + 1;
        // The snapshot payload bound (DungeonSnapshotCodec.MaxPayloadBytes): a floor row is never larger.
        internal const int MaxFloorRowBodyBytes = 512 * 1024;
        // The largest body any entry kind may carry; the transport checks this bound.
        internal const int MaxWireBodyBytes = MaxBodyBytes > MaxFloorRowBodyBytes ? MaxBodyBytes : MaxFloorRowBodyBytes;

        internal static byte VersionFor(DungeonEntryKind kind) =>
            kind == DungeonEntryKind.FloorRow ? FloorRowVersion
            : kind == DungeonEntryKind.FloorLive ? LiveVersion
            : kind == DungeonEntryKind.Occupancy ? OccupancyVersion : Version;

        internal static DungeonEntryCodecFailure Validate(DungeonEntryKind kind, ulong lobbyId, ulong sessionEpoch,
            ulong actorSteamId, uint attempt, int level, byte code, DungeonFloorReference reference,
            IList<DungeonEntryOccupant> occupants)
        {
            if (lobbyId == 0) return DungeonEntryCodecFailure.MissingLobby;
            if (sessionEpoch == 0) return DungeonEntryCodecFailure.MissingSessionEpoch;
            switch (kind)
            {
                case DungeonEntryKind.Request:
                case DungeonEntryKind.Decision:
                case DungeonEntryKind.Entered:
                case DungeonEntryKind.Left:
                case DungeonEntryKind.FloorRow:
                    if (actorSteamId == 0) return DungeonEntryCodecFailure.MissingActor;
                    if (attempt == 0) return DungeonEntryCodecFailure.MissingAttempt;
                    if (!DungeonFloorReference.IsLevelValid(level)) return DungeonEntryCodecFailure.LevelOutOfRange;
                    break;
                case DungeonEntryKind.FloorLive:
                    // A live frame names its holder and floor only. Its state is in the tail.
                    if (actorSteamId == 0) return DungeonEntryCodecFailure.MissingActor;
                    if (attempt != 0 || code != 0) return DungeonEntryCodecFailure.UnexpectedField;
                    if (!DungeonFloorReference.IsLevelValid(level)) return DungeonEntryCodecFailure.LevelOutOfRange;
                    if (reference != null || (occupants != null && occupants.Count != 0))
                        return DungeonEntryCodecFailure.UnexpectedField;
                    return DungeonEntryCodecFailure.None;
                case DungeonEntryKind.Occupancy:
                    if (actorSteamId != 0 || attempt != 0 || level != 0 || code != 0)
                        return DungeonEntryCodecFailure.UnexpectedField;
                    return ValidateOccupants(occupants);
                default:
                    return DungeonEntryCodecFailure.UnknownKind;
            }

            bool hasReference = kind == DungeonEntryKind.Request;
            if (hasReference != (reference != null) || (occupants != null && occupants.Count != 0))
                return DungeonEntryCodecFailure.UnexpectedField;
            if (hasReference && reference.Level != level) return DungeonEntryCodecFailure.InvalidReference;
            switch (kind)
            {
                case DungeonEntryKind.Request:
                case DungeonEntryKind.Entered:
                case DungeonEntryKind.FloorRow:
                    return code == 0 ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.InvalidCode;
                case DungeonEntryKind.Decision:
                    return code <= (byte)DungeonEntryRefusal.AlreadyPending
                        ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.InvalidCode;
                default:
                    return code >= (byte)DungeonEntryLeaveReason.Exit && code <= (byte)DungeonEntryLeaveReason.Abandoned
                        ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.InvalidCode;
            }
        }

        private static DungeonEntryCodecFailure ValidateOccupants(IList<DungeonEntryOccupant> occupants)
        {
            if (occupants == null) return DungeonEntryCodecFailure.None;
            if (occupants.Count > MaxOccupants) return DungeonEntryCodecFailure.TooManyOccupants;
            var seen = new Dictionary<int, HashSet<ulong>>();
            var holders = new Dictionary<int, ulong>();
            var generations = new Dictionary<int, ulong>();
            int previousLevel = 0;
            for (int i = 0; i < occupants.Count; i++)
            {
                DungeonEntryOccupant item = occupants[i];
                if (item.SteamId == 0 || !DungeonFloorReference.IsLevelValid(item.Level) ||
                    item.HolderSteamId == 0UL || item.HolderGeneration == 0UL || item.Level < previousLevel)
                    return DungeonEntryCodecFailure.InvalidOccupant;
                previousLevel = item.Level;
                if (!seen.TryGetValue(item.Level, out HashSet<ulong> floorMembers))
                {
                    floorMembers = new HashSet<ulong>();
                    seen.Add(item.Level, floorMembers);
                    holders.Add(item.Level, item.HolderSteamId);
                    generations.Add(item.Level, item.HolderGeneration);
                }
                else if (holders[item.Level] != item.HolderSteamId || generations[item.Level] != item.HolderGeneration)
                {
                    return DungeonEntryCodecFailure.InvalidOccupancyAuthority;
                }
                // A player may stand on several floors in the ledger, but the frame is unique per pair.
                if (!floorMembers.Add(item.SteamId))
                    return DungeonEntryCodecFailure.DuplicateOccupant;
            }
            foreach (KeyValuePair<int, HashSet<ulong>> floor in seen)
                if (!floor.Value.Contains(holders[floor.Key])) return DungeonEntryCodecFailure.InvalidOccupancyAuthority;
            return DungeonEntryCodecFailure.None;
        }

        internal static bool TryEncode(DungeonEntryFrame frame, out byte[] body)
        {
            body = null;
            if (frame == null) return false;
            if (frame.Kind == DungeonEntryKind.Occupancy &&
                (frame.OccupancyRevision == 0UL || frame.Occupants == null ||
                 ValidateOccupants(frame.Occupants) != DungeonEntryCodecFailure.None)) return false;
            int tail;
            if (frame.Kind == DungeonEntryKind.FloorRow)
            {
                if (frame.FloorRow == null) return false;
                tail = frame.FloorRow.TailBytes();
                if (HeaderBytes + tail > MaxFloorRowBodyBytes) return false;
            }
            else if (frame.Kind == DungeonEntryKind.FloorLive)
            {
                if (frame.FloorLive == null) return false;
                tail = frame.FloorLive.TailBytes();
                if (HeaderBytes + tail > DungeonFloorLiveSnapshot.MaxBodyBytes) return false;
            }
            else
            {
                tail = frame.Kind == DungeonEntryKind.Request ? RequestTailBytes
                    : frame.Kind == DungeonEntryKind.Occupancy ? 8 + 2 + frame.Occupants.Count * OccupantBytes : 0;
            }
            var bytes = new byte[HeaderBytes + tail];
            bytes[0] = VersionFor(frame.Kind);
            bytes[1] = (byte)frame.Kind;
            bytes[2] = (byte)frame.Level;
            bytes[3] = frame.Code;
            PutU32(bytes, 4, frame.Attempt);
            PutU64(bytes, 8, frame.LobbyId);
            PutU64(bytes, 16, frame.SessionEpoch);
            PutU64(bytes, 24, frame.ActorSteamId);
            int at = HeaderBytes;
            if (frame.Kind == DungeonEntryKind.Request)
            {
                PutU32(bytes, at, (uint)frame.Reference.Seed);
                PutU32(bytes, at + 4, (uint)frame.Reference.RandomCalls);
                PutU32(bytes, at + 8, (uint)frame.Reference.ObjectCount);
                Buffer.BlockCopy(frame.Reference.Digest, 0, bytes, at + 12, DungeonFloorReference.DigestBytes);
            }
            else if (frame.Kind == DungeonEntryKind.Occupancy)
            {
                PutU64(bytes, at, frame.OccupancyRevision);
                bytes[at + 8] = (byte)frame.Occupants.Count;
                bytes[at + 9] = (byte)(frame.Occupants.Count >> 8);
                at += 10;
                for (int i = 0; i < frame.Occupants.Count; i++, at += OccupantBytes)
                {
                    PutU64(bytes, at, frame.Occupants[i].SteamId);
                    bytes[at + 8] = (byte)frame.Occupants[i].Level;
                    PutU64(bytes, at + 9, frame.Occupants[i].HolderSteamId);
                    PutU64(bytes, at + 17, frame.Occupants[i].HolderGeneration);
                }
            }
            else if (frame.Kind == DungeonEntryKind.FloorRow)
            {
                DungeonEntryFloorRow row = frame.FloorRow;
                PutU32(bytes, at, (uint)row.Seed);
                PutU32(bytes, at + 4, (uint)row.RandomCalls);
                bytes[at + 8] = row.IsCompleted ? (byte)1 : (byte)0;
                at += 9;
                at = PutName(bytes, at, row.PresetName);
                PutU16(bytes, at, row.ObjectCount);
                at += 2;
                for (int i = 0; i < row.ObjectCount; i++)
                {
                    DungeonEntryObjectFact item = row.GetObject(i);
                    at = PutName(bytes, at, item.Name);
                    PutU32(bytes, at, BitConverter.ToUInt32(BitConverter.GetBytes(item.X), 0));
                    PutU32(bytes, at + 4, BitConverter.ToUInt32(BitConverter.GetBytes(item.Y), 0));
                    bytes[at + 8] = item.Type;
                    bytes[at + 9] = item.Alive ? (byte)1 : (byte)0;
                    at += 10;
                }
            }
            else if (frame.Kind == DungeonEntryKind.FloorLive)
            {
                PutFloorLive(bytes, HeaderBytes, frame.FloorLive);
            }
            body = bytes;
            return true;
        }

        internal static DungeonEntryCodecFailure TryDecode(byte[] body, out DungeonEntryFrame frame)
        {
            frame = null;
            if (body == null || body.Length < HeaderBytes || body.Length > MaxWireBodyBytes)
                return DungeonEntryCodecFailure.WrongLength;
            if (body[0] != Version && body[0] != FloorRowVersion && body[0] != LiveVersion &&
                body[0] != OccupancyVersion)
                return DungeonEntryCodecFailure.UnsupportedVersion;
            if (body[1] < (byte)DungeonEntryKind.Request || body[1] > (byte)DungeonEntryKind.FloorLive)
                return DungeonEntryCodecFailure.UnknownKind;
            var kind = (DungeonEntryKind)body[1];
            if (body[0] != VersionFor(kind)) return DungeonEntryCodecFailure.UnsupportedVersion;
            int level = body[2];
            byte code = body[3];
            uint attempt = GetU32(body, 4);
            ulong lobby = GetU64(body, 8), epoch = GetU64(body, 16), actor = GetU64(body, 24);

            DungeonFloorReference reference = null;
            IList<DungeonEntryOccupant> occupants = null;
            DungeonEntryFloorRow floorRow = null;
            DungeonFloorLiveSnapshot live = null;
            ulong occupancyRevision = 0UL;
            if (kind == DungeonEntryKind.Request)
            {
                if (body.Length != MaxRequestBytes) return DungeonEntryCodecFailure.WrongLength;
                var digest = new byte[DungeonFloorReference.DigestBytes];
                Buffer.BlockCopy(body, HeaderBytes + 12, digest, 0, digest.Length);
                if (!DungeonFloorReference.TryFromWire(level, (int)GetU32(body, HeaderBytes),
                    (int)GetU32(body, HeaderBytes + 4), (int)GetU32(body, HeaderBytes + 8), digest, out reference))
                    return DungeonEntryCodecFailure.InvalidReference;
            }
            else if (kind == DungeonEntryKind.Occupancy)
            {
                if (body.Length < HeaderBytes + 10) return DungeonEntryCodecFailure.WrongLength;
                occupancyRevision = GetU64(body, HeaderBytes);
                int count = body[HeaderBytes + 8] | (body[HeaderBytes + 9] << 8);
                if (count > MaxOccupants) return DungeonEntryCodecFailure.TooManyOccupants;
                if (body.Length != HeaderBytes + 10 + count * OccupantBytes) return DungeonEntryCodecFailure.WrongLength;
                var list = new DungeonEntryOccupant[count];
                int at = HeaderBytes + 10;
                for (int i = 0; i < count; i++, at += OccupantBytes)
                    list[i] = new DungeonEntryOccupant(GetU64(body, at), body[at + 8], GetU64(body, at + 9),
                        GetU64(body, at + 17));
                occupants = list;
            }
            else if (kind == DungeonEntryKind.FloorRow)
            {
                if (body.Length < HeaderBytes + FloorRowFixedTailBytes) return DungeonEntryCodecFailure.WrongLength;
                DungeonEntryCodecFailure rowFailure = DecodeFloorRow(body, level, out floorRow);
                if (rowFailure != DungeonEntryCodecFailure.None) return rowFailure;
            }
            else if (kind == DungeonEntryKind.FloorLive)
            {
                DungeonEntryCodecFailure liveFailure = DecodeFloorLive(body, level, out live);
                if (liveFailure != DungeonEntryCodecFailure.None) return liveFailure;
            }
            else if (body.Length != HeaderBytes)
            {
                return DungeonEntryCodecFailure.WrongLength;
            }

            DungeonEntryCodecFailure failure = Validate(kind, lobby, epoch, actor, attempt, level, code,
                reference, occupants);
            if (failure != DungeonEntryCodecFailure.None) return failure;
            if (kind == DungeonEntryKind.Occupancy)
            {
                DungeonEntryFrame occupancyFrame;
                if (!DungeonEntryFrame.TryCreateOccupancy(lobby, epoch, occupancyRevision, occupants, out occupancyFrame))
                    return DungeonEntryCodecFailure.InvalidOccupancyAuthority;
                frame = occupancyFrame;
                return DungeonEntryCodecFailure.None;
            }
            if (kind == DungeonEntryKind.FloorLive)
            {
                DungeonEntryFrame liveFrame;
                if (!DungeonEntryFrame.TryCreateFloorLive(lobby, epoch, actor, live, out liveFrame))
                    return DungeonEntryCodecFailure.InvalidFloorLive;
                frame = liveFrame;
                return DungeonEntryCodecFailure.None;
            }
            if (kind == DungeonEntryKind.FloorRow)
            {
                DungeonEntryFrame built;
                if (!DungeonEntryFrame.TryCreateFloorRow(lobby, epoch, actor, attempt, floorRow, out built))
                    return DungeonEntryCodecFailure.InvalidFloorRow;
                frame = built;
                return DungeonEntryCodecFailure.None;
            }
            return DungeonEntryFrame.TryBuild(kind, lobby, epoch, actor, attempt, level, code,
                reference, occupants, out frame)
                ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.UnexpectedField;
        }

        // Reads one floor row tail. Every length and count is checked against the body before it is read.
        private static DungeonEntryCodecFailure DecodeFloorRow(byte[] body, int level, out DungeonEntryFloorRow row)
        {
            row = null;
            int at = HeaderBytes;
            int seed = (int)GetU32(body, at), calls = (int)GetU32(body, at + 4);
            byte completed = body[at + 8];
            at += 9;
            string preset;
            if (!TryGetName(body, ref at, out preset)) return DungeonEntryCodecFailure.InvalidFloorRow;
            if (at + 2 > body.Length) return DungeonEntryCodecFailure.WrongLength;
            int count = body[at] | (body[at + 1] << 8);
            at += 2;
            if (count > DungeonFloorReference.MaxObjectsPerFloor) return DungeonEntryCodecFailure.InvalidFloorRow;
            var objects = new DungeonEntryObjectFact[count];
            for (int i = 0; i < count; i++)
            {
                string name;
                if (!TryGetName(body, ref at, out name)) return DungeonEntryCodecFailure.InvalidFloorRow;
                if (at + 10 > body.Length) return DungeonEntryCodecFailure.WrongLength;
                float x = BitConverter.ToSingle(BitConverter.GetBytes(GetU32(body, at)), 0);
                float y = BitConverter.ToSingle(BitConverter.GetBytes(GetU32(body, at + 4)), 0);
                byte type = body[at + 8], alive = body[at + 9];
                if (alive > 1) return DungeonEntryCodecFailure.InvalidFloorRow;
                objects[i] = new DungeonEntryObjectFact(name, x, y, type, alive == 1);
                at += 10;
            }
            if (at != body.Length) return DungeonEntryCodecFailure.WrongLength;
            if (completed > 1) return DungeonEntryCodecFailure.InvalidFloorRow;
            return DungeonEntryFloorRow.TryCreate(level, preset, seed, calls, completed == 1, objects, out row)
                ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.InvalidFloorRow;
        }

        // Reads one live floor tail. Every count, length and field is checked against the body before it is read.
        private static DungeonEntryCodecFailure DecodeFloorLive(byte[] body, int level, out DungeonFloorLiveSnapshot live)
        {
            live = null;
            if (body.Length < HeaderBytes + DungeonFloorLiveSnapshot.FixedTailBytes) return DungeonEntryCodecFailure.WrongLength;
            int at = HeaderBytes;
            ulong sequence = GetU64(body, at);
            int seed = (int)GetU32(body, at + 8), calls = (int)GetU32(body, at + 12), objectCount = (int)GetU32(body, at + 16);
            var digest = new byte[DungeonFloorReference.DigestBytes];
            Buffer.BlockCopy(body, at + 20, digest, 0, digest.Length);
            at += 8 + 12 + digest.Length;
            DungeonFloorReference reference;
            if (!DungeonFloorReference.TryFromWire(level, seed, calls, objectCount, digest, out reference))
                return DungeonEntryCodecFailure.InvalidFloorLive;
            int mobCount = body[at] | (body[at + 1] << 8);
            at += 2;
            if (mobCount > DungeonFloorLiveSnapshot.MaxMobsPerFloor) return DungeonEntryCodecFailure.InvalidFloorLive;
            var mobs = new DungeonLiveMob[mobCount];
            for (int i = 0; i < mobCount; i++)
            {
                if (at + 10 > body.Length) return DungeonEntryCodecFailure.WrongLength;
                int spawnerX = (int)GetU32(body, at), spawnerY = (int)GetU32(body, at + 4);
                int slot = body[at + 8] | (body[at + 9] << 8);
                at += 10;
                string objId;
                if (!TryGetName(body, ref at, out objId)) return DungeonEntryCodecFailure.InvalidFloorLive;
                if (at + 13 > body.Length) return DungeonEntryCodecFailure.WrongLength;
                int x = (int)GetU32(body, at), y = (int)GetU32(body, at + 4);
                float hp = BitConverter.ToSingle(BitConverter.GetBytes(GetU32(body, at + 8)), 0);
                byte alive = body[at + 12];
                at += 13;
                if (alive > 1) return DungeonEntryCodecFailure.InvalidFloorLive;
                mobs[i] = new DungeonLiveMob(spawnerX, spawnerY, slot, objId, x, y, hp, alive == 1);
            }
            if (at + 2 > body.Length) return DungeonEntryCodecFailure.WrongLength;
            int dropCount = body[at] | (body[at + 1] << 8);
            at += 2;
            if (dropCount > DungeonFloorLiveSnapshot.MaxDropsPerFloor) return DungeonEntryCodecFailure.InvalidFloorLive;
            var drops = new DungeonLiveDrop[dropCount];
            for (int i = 0; i < dropCount; i++)
            {
                string key, itemId;
                if (!TryGetName(body, ref at, out key)) return DungeonEntryCodecFailure.InvalidFloorLive;
                if (!TryGetName(body, ref at, out itemId)) return DungeonEntryCodecFailure.InvalidFloorLive;
                if (at + 20 > body.Length) return DungeonEntryCodecFailure.WrongLength;
                int count = (int)GetU32(body, at), x = (int)GetU32(body, at + 4), y = (int)GetU32(body, at + 8);
                ulong reserved = GetU64(body, at + 12);
                at += 20;
                drops[i] = new DungeonLiveDrop(key, itemId, count, x, y, reserved);
            }
            if (at + 2 > body.Length) return DungeonEntryCodecFailure.WrongLength;
            int occupantCount = body[at] | (body[at + 1] << 8);
            at += 2;
            if (occupantCount > DungeonFloorLiveSnapshot.MaxOccupantsPerFloor) return DungeonEntryCodecFailure.InvalidFloorLive;
            var occupantList = new DungeonLiveOccupant[occupantCount];
            for (int i = 0; i < occupantCount; i++)
            {
                if (at + DungeonFloorLiveSnapshot.OccupantFixedBytes > body.Length) return DungeonEntryCodecFailure.WrongLength;
                ulong steamId = GetU64(body, at);
                int x = (int)GetU32(body, at + 8), y = (int)GetU32(body, at + 12);
                at += DungeonFloorLiveSnapshot.OccupantFixedBytes;
                occupantList[i] = new DungeonLiveOccupant(steamId, x, y);
            }
            if (at != body.Length) return DungeonEntryCodecFailure.WrongLength;
            return DungeonFloorLiveSnapshot.TryCreate(level, sequence, reference, mobs, drops, occupantList, out live)
                ? DungeonEntryCodecFailure.None : DungeonEntryCodecFailure.InvalidFloorLive;
        }

        private static void PutFloorLive(byte[] bytes, int at, DungeonFloorLiveSnapshot live)
        {
            PutU64(bytes, at, live.Sequence);
            PutU32(bytes, at + 8, (uint)live.Reference.Seed);
            PutU32(bytes, at + 12, (uint)live.Reference.RandomCalls);
            PutU32(bytes, at + 16, (uint)live.Reference.ObjectCount);
            Buffer.BlockCopy(live.Reference.Digest, 0, bytes, at + 20, DungeonFloorReference.DigestBytes);
            at += 8 + 12 + DungeonFloorReference.DigestBytes;
            PutU16(bytes, at, live.MobCount);
            at += 2;
            for (int i = 0; i < live.MobCount; i++)
            {
                DungeonLiveMob item = live.GetMob(i);
                PutU32(bytes, at, (uint)item.SpawnerX);
                PutU32(bytes, at + 4, (uint)item.SpawnerY);
                PutU16(bytes, at + 8, item.Slot);
                at = PutName(bytes, at + 10, item.ObjId);
                PutU32(bytes, at, (uint)item.X);
                PutU32(bytes, at + 4, (uint)item.Y);
                PutU32(bytes, at + 8, BitConverter.ToUInt32(BitConverter.GetBytes(item.Hp), 0));
                bytes[at + 12] = item.Alive ? (byte)1 : (byte)0;
                at += 13;
            }
            PutU16(bytes, at, live.DropCount);
            at += 2;
            for (int i = 0; i < live.DropCount; i++)
            {
                DungeonLiveDrop item = live.GetDrop(i);
                at = PutName(bytes, at, item.Key);
                at = PutName(bytes, at, item.ItemId);
                PutU32(bytes, at, (uint)item.Count);
                PutU32(bytes, at + 4, (uint)item.X);
                PutU32(bytes, at + 8, (uint)item.Y);
                PutU64(bytes, at + 12, item.ReservedTo);
                at += 20;
            }
            PutU16(bytes, at, live.OccupantCount);
            at += 2;
            for (int i = 0; i < live.OccupantCount; i++)
            {
                DungeonLiveOccupant item = live.GetOccupant(i);
                PutU64(bytes, at, item.SteamId);
                PutU32(bytes, at + 8, (uint)item.X);
                PutU32(bytes, at + 12, (uint)item.Y);
                at += DungeonFloorLiveSnapshot.OccupantFixedBytes;
            }
        }

        private static bool TryGetName(byte[] body, ref int at, out string name)
        {
            name = null;
            if (at + 2 > body.Length) return false;
            int length = body[at] | (body[at + 1] << 8);
            at += 2;
            if (length > DungeonEntryFloorRow.MaxNameBytes || at + length > body.Length) return false;
            try { name = new UTF8Encoding(false, true).GetString(body, at, length); }
            catch (DecoderFallbackException) { return false; }
            at += length;
            return true;
        }

        private static int PutName(byte[] bytes, int at, string name)
        {
            byte[] encoded = new UTF8Encoding(false, true).GetBytes(name);
            PutU16(bytes, at, encoded.Length);
            Buffer.BlockCopy(encoded, 0, bytes, at + 2, encoded.Length);
            return at + 2 + encoded.Length;
        }

        private static void PutU16(byte[] bytes, int at, int value)
        {
            bytes[at] = (byte)value;
            bytes[at + 1] = (byte)(value >> 8);
        }

        private static void PutU32(byte[] bytes, int at, uint value)
        {
            for (int i = 0; i < 4; i++) bytes[at + i] = (byte)(value >> (8 * i));
        }

        private static void PutU64(byte[] bytes, int at, ulong value)
        {
            for (int i = 0; i < 8; i++) bytes[at + i] = (byte)(value >> (8 * i));
        }

        private static uint GetU32(byte[] bytes, int at)
        {
            uint value = 0;
            for (int i = 3; i >= 0; i--) value = (value << 8) | bytes[at + i];
            return value;
        }

        private static ulong GetU64(byte[] bytes, int at)
        {
            ulong value = 0;
            for (int i = 7; i >= 0; i--) value = (value << 8) | bytes[at + i];
            return value;
        }
    }
}
