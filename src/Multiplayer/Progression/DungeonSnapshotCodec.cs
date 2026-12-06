using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Detached immutable native object record; it is not a live object identity.</summary>
    internal sealed class DungeonObjectSnapshot
    {
        public string Name { get; }
        public float X { get; }
        public float Y { get; }
        public byte Type { get; }
        public bool MobAlive { get; }

        public DungeonObjectSnapshot(string name, float x, float y, byte type, bool mobAlive)
        {
            Name = name; X = x; Y = y; Type = type;
            // Vanilla's alive property only applies to mobs. WGO rows have
            // exactly one wire representation, without invoking that property.
            MobAlive = type == 1 || mobAlive;
        }
    }

    /// <summary>One complete saved floor, preserving native object order and duplicates.</summary>
    internal sealed class DungeonFloorSnapshot
    {
        private readonly DungeonObjectSnapshot[] objects;
        public bool IsEmpty { get; }
        public string PresetName { get; }
        public int Seed { get; }
        public int RandomCallsCount { get; }
        public bool IsCompleted { get; }
        public int Count => objects.Length;

        public DungeonFloorSnapshot(bool isEmpty, string presetName, int seed, int randomCallsCount,
            bool isCompleted, IList<DungeonObjectSnapshot> source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            IsEmpty = isEmpty; PresetName = presetName; Seed = seed;
            RandomCallsCount = randomCallsCount; IsCompleted = isCompleted;
            objects = new DungeonObjectSnapshot[source.Count];
            for (int index = 0; index < objects.Length; index++) objects[index] = source[index];
        }

        public DungeonObjectSnapshot GetObject(int index) => objects[index];
    }

    /// <summary>
    /// Complete saved-dungeon registry, not a generated floor or entry permission.
    /// Both the save's public seed and the native registry's independent seed are
    /// retained, including their -1 sentinel. The caller authenticates the host.
    /// </summary>
    internal sealed class DungeonRegistrySnapshot
    {
        private readonly DungeonFloorSnapshot[] floors;
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong Sequence { get; }
        public int GlobalSeed { get; }
        public int SavedGlobalSeed { get; }
        public int Count => floors.Length;

        internal DungeonRegistrySnapshot(ulong lobbyId, ulong hostSteamId, ulong epoch, ulong sequence,
            int globalSeed, int savedGlobalSeed, IList<DungeonFloorSnapshot> source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            LobbyId = lobbyId; HostSteamId = hostSteamId; Epoch = epoch; Sequence = sequence;
            GlobalSeed = globalSeed; SavedGlobalSeed = savedGlobalSeed;
            floors = new DungeonFloorSnapshot[source.Count];
            for (int index = 0; index < floors.Length; index++) floors[index] = source[index];
        }

        public DungeonFloorSnapshot GetFloor(int index) => floors[index];
    }

    /// <summary>
    /// Bounded complete-registry grammar. Namespace and every field are validated
    /// before publication; oversize input is rejected, never truncated. Strings
    /// are ushort-length strict UTF-8; all numbers are little endian.
    /// </summary>
    internal static class DungeonSnapshotCodec
    {
        public const uint Magic = 0x474E4447; // ASCII GDNG, little endian.
        public const byte PayloadVersion = 2;
        public const int HeaderBytes = 47;
        public const int MaxFloors = 256;
        public const int MaxObjectsPerFloor = 4096;
        public const int MaxObjectsTotal = 16384;
        public const int MaxNameBytes = 256;
        public const int MaxPayloadBytes = 512 * 1024;
        private const int FloorBytesWithoutNameOrObjects = 14;
        private const int ObjectBytesWithoutName = 12;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() => DungeonSnapshotWireVocabulary.EnsureAllCoverage();

        public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,
            int globalSeed, int savedGlobalSeed, IList<DungeonFloorSnapshot> floors, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || lobby == 0 || host == 0 || epoch == 0 || sequence == 0 ||
                globalSeed < -1 || savedGlobalSeed < -1 || floors == null) return false;
            try
            {
                int floorCount = floors.Count;
                if (floorCount < 0 || floorCount > MaxFloors) return false;
                var frozen = new DungeonFloorSnapshot[floorCount];
                int payloadBytes = HeaderBytes, totalObjects = 0;
                for (int floorIndex = 0; floorIndex < frozen.Length; floorIndex++)
                {
                    if (!EnsureWireFieldCoverage()) return false;
                    // Snapshot rows already froze their object collections.
                    // Freeze the remaining outer references before serializing.
                    var floor = floors[floorIndex];
                    if (!IsValidFloor(floor) || floor.Count > MaxObjectsTotal - totalObjects ||
                        !TryNameByteCount(floor.PresetName, out int nameBytes)) return false;
                    totalObjects += floor.Count;
                    if (!TryAddSize(ref payloadBytes, FloorBytesWithoutNameOrObjects + nameBytes)) return false;
                    for (int objectIndex = 0; objectIndex < floor.Count; objectIndex++)
                    {
                        if (!EnsureWireFieldCoverage()) return false;
                        var row = floor.GetObject(objectIndex);
                        if (!IsValidObject(row) || !TryNameByteCount(row.Name, out nameBytes) ||
                            !TryAddSize(ref payloadBytes, ObjectBytesWithoutName + nameBytes)) return false;
                    }
                    frozen[floorIndex] = floor;
                }
                if (!EnsureWireFieldCoverage()) return false;

                using (var stream = new MemoryStream(payloadBytes))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Magic); writer.Write(PayloadVersion);
                    writer.Write(lobby); writer.Write(host); writer.Write(epoch); writer.Write(sequence);
                    writer.Write(globalSeed); writer.Write(savedGlobalSeed); writer.Write((ushort)frozen.Length);
                    foreach (var floor in frozen)
                    {
                        writer.Write(floor.IsEmpty ? (byte)1 : (byte)0);
                        WriteName(writer, floor.PresetName);
                        writer.Write(floor.Seed); writer.Write(floor.RandomCallsCount);
                        writer.Write(floor.IsCompleted ? (byte)1 : (byte)0);
                        writer.Write((ushort)floor.Count);
                        for (int index = 0; index < floor.Count; index++)
                        {
                            var row = floor.GetObject(index);
                            WriteName(writer, row.Name); writer.Write(row.X); writer.Write(row.Y);
                            writer.Write(row.Type); writer.Write(row.MobAlive ? (byte)1 : (byte)0);
                        }
                    }
                    writer.Flush();
                    if (stream.Length != payloadBytes || !EnsureWireFieldCoverage()) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception)
            {
                // Caller collection changes and invalid UTF-16 are failures,
                // not partial snapshots or replacement-decoded names.
                payload = null;
                return false;
            }
        }

        public static bool TryDecode(byte[] payload, ulong expectedLobby, ulong expectedHost,
            ulong expectedEpoch, out DungeonRegistrySnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < HeaderBytes || payload.Length > MaxPayloadBytes ||
                expectedLobby == 0 || expectedHost == 0 || expectedEpoch == 0) return false;
            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32() != Magic || reader.ReadByte() != PayloadVersion) return false;
                    ulong lobby = reader.ReadUInt64(), host = reader.ReadUInt64(), epoch = reader.ReadUInt64();
                    // Authenticate the namespace before any nested allocations.
                    if (lobby != expectedLobby || host != expectedHost || epoch != expectedEpoch) return false;
                    ulong sequence = reader.ReadUInt64();
                    int globalSeed = reader.ReadInt32(), savedGlobalSeed = reader.ReadInt32();
                    int count = reader.ReadUInt16();
                    if (sequence == 0 || globalSeed < -1 || savedGlobalSeed < -1 || count > MaxFloors ||
                        count > Remaining(stream) / FloorBytesWithoutNameOrObjects) return false;
                    var floors = new DungeonFloorSnapshot[count];
                    int totalObjects = 0;
                    for (int floorIndex = 0; floorIndex < count; floorIndex++)
                    {
                        if (!EnsureWireFieldCoverage()) return false;
                        if (Remaining(stream) < FloorBytesWithoutNameOrObjects) return false;
                        byte empty = reader.ReadByte();
                        if (empty > 1 || !TryReadName(reader, out string preset)) return false;
                        int seed = reader.ReadInt32(), calls = reader.ReadInt32();
                        byte completed = reader.ReadByte();
                        int objectCount = reader.ReadUInt16();
                        if (seed < -1 || calls < 0 || completed > 1 ||
                            (empty == 0 && (preset.Length == 0 || seed < 0)) ||
                            objectCount > MaxObjectsPerFloor || objectCount > MaxObjectsTotal - totalObjects ||
                            objectCount > Remaining(stream) / ObjectBytesWithoutName) return false;
                        totalObjects += objectCount;
                        var objects = new DungeonObjectSnapshot[objectCount];
                        for (int objectIndex = 0; objectIndex < objects.Length; objectIndex++)
                        {
                            if (!EnsureWireFieldCoverage()) return false;
                            if (Remaining(stream) < ObjectBytesWithoutName ||
                                !TryReadName(reader, out string name)) return false;
                            float x = reader.ReadSingle(), y = reader.ReadSingle();
                            byte type = reader.ReadByte(), alive = reader.ReadByte();
                            if (!Finite(x) || !Finite(y) || type > 1 || alive > 1 ||
                                (type == 1 && alive != 1)) return false;
                            objects[objectIndex] = new DungeonObjectSnapshot(name, x, y, type, alive == 1);
                        }
                        floors[floorIndex] = new DungeonFloorSnapshot(empty == 1, preset, seed, calls,
                            completed == 1, objects);
                    }
                    if (stream.Position != stream.Length || !EnsureWireFieldCoverage()) return false;
                    var candidate = new DungeonRegistrySnapshot(lobby, host, epoch, sequence,
                        globalSeed, savedGlobalSeed, floors);
                    if (!EnsureWireFieldCoverage()) return false;
                    snapshot = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        private static bool IsValidFloor(DungeonFloorSnapshot floor) =>
            floor != null && floor.PresetName != null && floor.Seed >= -1 && floor.RandomCallsCount >= 0 &&
            (floor.IsEmpty || (floor.PresetName.Length != 0 && floor.Seed >= 0)) &&
            floor.Count <= MaxObjectsPerFloor;

        private static bool IsValidObject(DungeonObjectSnapshot row) =>
            row != null && row.Name != null && Finite(row.X) && Finite(row.Y) && row.Type <= 1 &&
            (row.Type != 1 || row.MobAlive);

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsValidName(string name)
        {
            try { return TryNameByteCount(name, out _); }
            catch (Exception) { return false; }
        }

        private static bool TryNameByteCount(string name, out int length)
        {
            length = 0;
            if (name == null || name.Length > MaxNameBytes) return false;
            length = StrictUtf8.GetByteCount(name);
            return length <= MaxNameBytes;
        }

        private static bool TryAddSize(ref int total, int bytes)
        {
            if (bytes > MaxPayloadBytes - total) return false;
            total += bytes;
            return true;
        }

        private static void WriteName(BinaryWriter writer, string name)
        {
            byte[] bytes = StrictUtf8.GetBytes(name);
            writer.Write((ushort)bytes.Length); writer.Write(bytes);
        }

        private static bool TryReadName(BinaryReader reader, out string name)
        {
            name = null;
            if (Remaining(reader.BaseStream) < sizeof(ushort)) return false;
            int length = reader.ReadUInt16();
            if (length > MaxNameBytes || length > Remaining(reader.BaseStream)) return false;
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) return false;
            name = StrictUtf8.GetString(bytes);
            return true;
        }

        private static long Remaining(Stream stream) => stream.Length - stream.Position;
    }
}
