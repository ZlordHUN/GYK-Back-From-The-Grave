using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed class WeatherScalar
    {
        public int Type { get; }
        public float Value { get; }
        public float ForcedValue { get; }
        public float NatureValue { get; }
        public float ControllerValue { get; }
        public float CurrentAmount { get; }
        public float Speed { get; }
        public float Max { get; }
        public WeatherScalar(int type, float value, float forcedValue, float natureValue,
            float controllerValue, float currentAmount, float speed, float max)
        {
            Type = type; Value = value; ForcedValue = forcedValue; NatureValue = natureValue;
            ControllerValue = controllerValue; CurrentAmount = currentAmount; Speed = speed; Max = max;
        }
    }

    internal sealed class WeatherBaseWire
    {
        public float StartTime { get; }
        public float AttackTime { get; }
        public int Type { get; }
        public float Value { get; }
        public string LutTextureName { get; }
        public WeatherBaseWire(float startTime, float attackTime, int type, float value, string lutTextureName)
        { StartTime = startTime; AttackTime = attackTime; Type = type; Value = value; LutTextureName = lutTextureName; }
    }

    internal sealed class SwitchableWeatherWire
    {
        public string PresetName { get; }
        public WeatherBaseWire BaseState { get; }
        public bool DoDecNow { get; }
        public float StartRemovingTime { get; }
        public float DecTime { get; }
        public SwitchableWeatherWire(string presetName, WeatherBaseWire baseState, bool doDecNow,
            float startRemovingTime, float decTime)
        {
            PresetName = presetName; BaseState = baseState; DoDecNow = doDecNow;
            StartRemovingTime = startRemovingTime; DecTime = decTime;
        }
    }

    internal sealed class ForcedWeatherWire
    {
        public WeatherBaseWire BaseState { get; }
        public float FlatTime { get; }
        public float DecTime { get; }
        public ForcedWeatherWire(WeatherBaseWire baseState, float flatTime, float decTime)
        { BaseState = baseState; FlatTime = flatTime; DecTime = decTime; }
    }

    internal sealed class LutAtomWire
    {
        public string LutName { get; }
        public float Value { get; }
        public LutAtomWire(string lutName, float value) { LutName = lutName; Value = value; }
    }

    internal sealed class SerializedWeatherStateWire
    {
        public string Name { get; }
        public int Type { get; }
        public float ControllerValue { get; }
        public float Value { get; }
        public float ForcedValue { get; }
        public float NatureValue { get; }
        public float CurrentAmount { get; }
        public float Speed { get; }
        public float Max { get; }
        public bool Enabled { get; }
        public bool PreviouslyEnabled { get; }
        public SerializedWeatherStateWire(string name, int type, float controllerValue, float value,
            float forcedValue, float natureValue, float currentAmount, float speed, float max,
            bool enabled, bool previouslyEnabled)
        {
            Name = name; Type = type; ControllerValue = controllerValue; Value = value;
            ForcedValue = forcedValue; NatureValue = natureValue; CurrentAmount = currentAmount;
            Speed = speed; Max = max; Enabled = enabled; PreviouslyEnabled = previouslyEnabled;
        }
    }

    /// <summary>Detached full weather state; native resources and local view ownership remain adapter-owned.</summary>
    internal sealed class WeatherSnapshot
    {
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong Sequence { get; }
        public int Day { get; }
        public float TimeK { get; }
        public bool WeatherIsForced { get; }
        public IList<WeatherScalar> Scalars { get; }
        public IList<SwitchableWeatherWire> NatureWeatherLine { get; }
        public IList<ForcedWeatherWire> ForcedWeatherLine { get; }
        public int EngineState { get; }
        public int PreviousState { get; }
        public int? StoredState { get; }
        public bool HasStoredState => StoredState.HasValue;
        public bool AutoAdjustTime { get; }
        public string EnvironmentPresetName { get; }
        public string StoredEnvironmentPresetName { get; }
        public IList<SwitchableWeatherWire> LocalWeatherLine { get; }
        public IList<LutAtomWire> LutLine { get; }
        public IList<SerializedWeatherStateWire> SerializedStates { get; }

        public WeatherSnapshot(ulong lobbyId, ulong hostSteamId, ulong epoch, ulong sequence,
            int day, float timeK, bool weatherIsForced, IList<WeatherScalar> scalars,
            IList<SwitchableWeatherWire> natureWeatherLine, IList<ForcedWeatherWire> forcedWeatherLine,
            int engineState, int previousState, int? storedState, bool autoAdjustTime,
            string environmentPresetName, string storedEnvironmentPresetName,
            IList<SwitchableWeatherWire> localWeatherLine, IList<LutAtomWire> lutLine,
            IList<SerializedWeatherStateWire> serializedStates)
        {
            LobbyId = lobbyId; HostSteamId = hostSteamId; Epoch = epoch; Sequence = sequence;
            Day = day; TimeK = timeK; WeatherIsForced = weatherIsForced;
            Scalars = Freeze(scalars); NatureWeatherLine = Freeze(natureWeatherLine);
            ForcedWeatherLine = Freeze(forcedWeatherLine); EngineState = engineState;
            PreviousState = previousState; StoredState = storedState; AutoAdjustTime = autoAdjustTime;
            EnvironmentPresetName = environmentPresetName; StoredEnvironmentPresetName = storedEnvironmentPresetName;
            LocalWeatherLine = Freeze(localWeatherLine); LutLine = Freeze(lutLine); SerializedStates = Freeze(serializedStates);
        }

        public WeatherSnapshot(int day, float timeK, bool weatherIsForced, IList<WeatherScalar> scalars,
            IList<SwitchableWeatherWire> natureWeatherLine, IList<ForcedWeatherWire> forcedWeatherLine,
            int engineState, int previousState, int? storedState, bool autoAdjustTime,
            string environmentPresetName, string storedEnvironmentPresetName,
            IList<SwitchableWeatherWire> localWeatherLine, IList<LutAtomWire> lutLine,
            IList<SerializedWeatherStateWire> serializedStates)
            : this(0, 0, 0, 0, day, timeK, weatherIsForced, scalars, natureWeatherLine, forcedWeatherLine,
                engineState, previousState, storedState, autoAdjustTime, environmentPresetName,
                storedEnvironmentPresetName, localWeatherLine, lutLine, serializedStates) { }

        private static IList<T> Freeze<T>(IList<T> source)
        {
            if (source == null) return null;
            int count = source.Count;
            if (count < 0 || count > WeatherSnapshotCodec.MaxEntries)
                throw new ArgumentException("Weather collection exceeds the complete-snapshot bound.", nameof(source));
            var copy = new T[count];
            for (int index = 0; index < count; index++) copy[index] = source[index];
            return new ReadOnlyCollection<T>(copy);
        }
    }

    /// <summary>
    /// Strict GWTH version-three full snapshot, independent of Unity. Every
    /// scalar is finite; negative timeline sentinels are preserved. Decoding
    /// never grants host authority, resolves resources, or mutates native state.
    /// </summary>
    internal static class WeatherSnapshotCodec
    {
        public const uint Magic = 0x48545747; // ASCII GWTH, little endian.
        public const byte Version = 3;
        public const int HeaderBytes = 37;
        public const int MinimumPayloadBytes = 84;
        public const int MaxPayloadBytes = 512 * 1024;
        public const int MaxEntries = 1024;
        public const int MaxStringBytes = 256;
        public const int WeatherTypeCount = 4;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() =>
            WeatherWireProtocolVocabulary.EnsureAllCoverage();

        public static bool TryEncode(WeatherSnapshot snapshot, out byte[] payload) =>
            TryEncode(snapshot?.LobbyId ?? 0, snapshot?.HostSteamId ?? 0, snapshot?.Epoch ?? 0,
                snapshot?.Sequence ?? 0, snapshot, out payload);

        public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,
            WeatherSnapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || lobby == 0 || host == 0 || epoch == 0 || sequence == 0 || snapshot == null) return false;
            try
            {
                int size = ValidateSnapshot(snapshot);
                using (var stream = new MemoryStream(size))
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(Magic); writer.Write(Version);
                    writer.Write(lobby); writer.Write(host); writer.Write(epoch); writer.Write(sequence);
                    writer.Write(snapshot.Day); writer.Write(snapshot.TimeK); writer.Write(snapshot.WeatherIsForced);
                    writer.Write(snapshot.Scalars.Count);
                    foreach (WeatherScalar scalar in snapshot.Scalars) WriteScalar(writer, scalar);
                    WriteSwitchableLine(writer, snapshot.NatureWeatherLine);
                    writer.Write(snapshot.ForcedWeatherLine.Count);
                    foreach (ForcedWeatherWire state in snapshot.ForcedWeatherLine)
                    { WriteBase(writer, state.BaseState); writer.Write(state.FlatTime); writer.Write(state.DecTime); }
                    writer.Write(snapshot.EngineState); writer.Write(snapshot.PreviousState);
                    writer.Write(snapshot.HasStoredState);
                    if (snapshot.HasStoredState) writer.Write(snapshot.StoredState.Value);
                    writer.Write(snapshot.AutoAdjustTime);
                    WriteString(writer, snapshot.EnvironmentPresetName); WriteString(writer, snapshot.StoredEnvironmentPresetName);
                    WriteSwitchableLine(writer, snapshot.LocalWeatherLine);
                    writer.Write(snapshot.LutLine.Count);
                    foreach (LutAtomWire atom in snapshot.LutLine) { WriteString(writer, atom.LutName); writer.Write(atom.Value); }
                    writer.Write(snapshot.SerializedStates.Count);
                    foreach (SerializedWeatherStateWire state in snapshot.SerializedStates)
                    {
                        WriteString(writer, state.Name); writer.Write(state.ControllerValue); writer.Write(state.Value);
                        writer.Write(state.ForcedValue); writer.Write(state.NatureValue); writer.Write(state.CurrentAmount);
                        writer.Write(state.Speed); writer.Write(state.Max); writer.Write(state.Type);
                        writer.Write(state.Enabled); writer.Write(state.PreviouslyEnabled);
                    }
                    writer.Flush();
                    if (stream.Length != size) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, ulong expectedLobby, ulong expectedHost,
            ulong expectedEpoch, out WeatherSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes ||
                expectedLobby == 0 || expectedHost == 0 || expectedEpoch == 0) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    if (reader.ReadUInt32() != Magic || reader.ReadByte() != Version) return false;
                    ulong lobby = reader.ReadUInt64(), host = reader.ReadUInt64(), epoch = reader.ReadUInt64(), sequence = reader.ReadUInt64();
                    if (lobby != expectedLobby || host != expectedHost || epoch != expectedEpoch || sequence == 0) return false;
                    int day = reader.ReadInt32(); float time = ReadFinite(reader); bool forced = ReadBool(reader);
                    int scalarCount = ReadCount(reader, WeatherTypeCount, 32);
                    var scalars = new WeatherScalar[scalarCount];
                    for (int index = 0; index < scalarCount; index++) scalars[index] = ReadScalar(reader);
                    var nature = ReadSwitchableLine(reader);
                    int forcedCount = ReadCount(reader, MaxEntries, 26);
                    var forcedLine = new ForcedWeatherWire[forcedCount];
                    for (int index = 0; index < forcedCount; index++)
                        forcedLine[index] = new ForcedWeatherWire(ReadBase(reader), ReadFinite(reader), ReadFinite(reader));
                    int state = ReadEngineState(reader), previous = ReadEngineState(reader);
                    int? stored = ReadBool(reader) ? ReadEngineState(reader) : (int?)null;
                    bool auto = ReadBool(reader);
                    string preset = ReadString(reader), storedPreset = ReadString(reader);
                    var local = ReadSwitchableLine(reader);
                    int lutCount = ReadCount(reader, MaxEntries, 6);
                    var lut = new LutAtomWire[lutCount];
                    for (int index = 0; index < lutCount; index++) lut[index] = new LutAtomWire(ReadString(reader), ReadFinite(reader));
                    int serializedCount = ReadCount(reader, MaxEntries, 36);
                    var serialized = new SerializedWeatherStateWire[serializedCount];
                    for (int index = 0; index < serializedCount; index++)
                    {
                        string name = ReadString(reader);
                        float controller = ReadFinite(reader), value = ReadFinite(reader), forcedValue = ReadFinite(reader);
                        float natureValue = ReadFinite(reader), amount = ReadFinite(reader), speed = ReadFinite(reader), max = ReadFinite(reader);
                        serialized[index] = new SerializedWeatherStateWire(name, ReadWeatherType(reader), controller,
                            value, forcedValue, natureValue, amount, speed, max, ReadBool(reader), ReadBool(reader));
                    }
                    if (stream.Position != stream.Length) return false;
                    var candidate = new WeatherSnapshot(lobby, host, epoch, sequence, day, time, forced, scalars,
                        nature, forcedLine, state, previous, stored, auto, preset, storedPreset, local, lut, serialized);
                    if (ValidateSnapshot(candidate) != frozen.Length) return false;
                    snapshot = candidate;
                    return true;
                }
            }
            catch (Exception) { snapshot = null; return false; }
        }

        private static int ValidateSnapshot(WeatherSnapshot snapshot)
        {
            if (snapshot.Day < 0 || !Finite(snapshot.TimeK) || !EngineState(snapshot.EngineState) ||
                !EngineState(snapshot.PreviousState) || (snapshot.HasStoredState && !EngineState(snapshot.StoredState.Value)))
                throw new InvalidDataException("Invalid day, time or environment state.");
            int size = MinimumPayloadBytes + (snapshot.HasStoredState ? sizeof(int) : 0);
            Add(ref size, StringBytes(snapshot.EnvironmentPresetName) + StringBytes(snapshot.StoredEnvironmentPresetName));
            ValidateCount(snapshot.Scalars, WeatherTypeCount);
            var scalarTypes = new HashSet<int>();
            foreach (WeatherScalar scalar in snapshot.Scalars)
            {
                if (scalar == null || !WeatherType(scalar.Type) || !scalarTypes.Add(scalar.Type) ||
                    !Finite(scalar.Value, scalar.ForcedValue, scalar.NatureValue, scalar.ControllerValue,
                        scalar.CurrentAmount, scalar.Speed, scalar.Max)) throw new InvalidDataException("Invalid weather scalar.");
                Add(ref size, 32);
            }
            ValidateSwitchable(snapshot.NatureWeatherLine, ref size);
            ValidateCount(snapshot.ForcedWeatherLine, MaxEntries);
            foreach (ForcedWeatherWire state in snapshot.ForcedWeatherLine)
            {
                if (state == null || !Finite(state.FlatTime, state.DecTime)) throw new InvalidDataException("Invalid forced weather.");
                Add(ref size, BaseBytes(state.BaseState) + 8);
            }
            ValidateSwitchable(snapshot.LocalWeatherLine, ref size);
            ValidateCount(snapshot.LutLine, MaxEntries);
            foreach (LutAtomWire atom in snapshot.LutLine)
            {
                if (atom == null || !Finite(atom.Value)) throw new InvalidDataException("Invalid LUT atom.");
                Add(ref size, 6 + StringBytes(atom.LutName));
            }
            ValidateCount(snapshot.SerializedStates, MaxEntries);
            var namesByType = new[] { new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal) };
            foreach (SerializedWeatherStateWire state in snapshot.SerializedStates)
            {
                if (state == null || !WeatherType(state.Type) || !Finite(state.ControllerValue, state.Value,
                    state.ForcedValue, state.NatureValue, state.CurrentAmount, state.Speed, state.Max) ||
                    !namesByType[state.Type].Add(state.Name)) throw new InvalidDataException("Invalid serialized weather state.");
                Add(ref size, 36 + StringBytes(state.Name));
            }
            return size;
        }

        private static void ValidateSwitchable(IList<SwitchableWeatherWire> line, ref int size)
        {
            ValidateCount(line, MaxEntries);
            foreach (SwitchableWeatherWire state in line)
            {
                if (state == null || !Finite(state.StartRemovingTime, state.DecTime)) throw new InvalidDataException("Invalid switchable weather.");
                Add(ref size, 11 + StringBytes(state.PresetName) + BaseBytes(state.BaseState));
            }
        }

        private static int BaseBytes(WeatherBaseWire state)
        {
            if (state == null || !WeatherType(state.Type) || !Finite(state.StartTime, state.AttackTime, state.Value))
                throw new InvalidDataException("Invalid weather timeline base.");
            return 18 + StringBytes(state.LutTextureName);
        }
        private static void ValidateCount<T>(IList<T> list, int maximum)
        { if (list == null || list.Count > maximum) throw new InvalidDataException("Invalid complete weather collection."); }
        private static int StringBytes(string value)
        {
            if (value == null || value.Length > MaxStringBytes) throw new InvalidDataException("Invalid weather string.");
            int count = StrictUtf8.GetByteCount(value);
            if (count > MaxStringBytes) throw new InvalidDataException("Weather string exceeds UTF8 budget.");
            return count;
        }
        private static void Add(ref int size, int count)
        { if (count > MaxPayloadBytes - size) throw new InvalidDataException("Weather snapshot exceeds byte budget."); size += count; }
        private static bool WeatherType(int value) => value >= 0 && value < WeatherTypeCount;
        private static bool EngineState(int value) => value == 0 || value == 1;
        private static bool Finite(params float[] values)
        { foreach (float value in values) if (float.IsNaN(value) || float.IsInfinity(value)) return false; return true; }

        private static void WriteString(BinaryWriter writer, string value)
        { byte[] bytes = StrictUtf8.GetBytes(value); writer.Write((ushort)bytes.Length); writer.Write(bytes); }
        private static string ReadString(BinaryReader reader)
        {
            int count = reader.ReadUInt16();
            if (count > MaxStringBytes || count > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid weather string length.");
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException();
            return StrictUtf8.GetString(bytes);
        }
        private static int ReadCount(BinaryReader reader, int maximum, int minimumEntryBytes)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum || count > (reader.BaseStream.Length - reader.BaseStream.Position) / minimumEntryBytes)
                throw new InvalidDataException("Invalid weather collection count.");
            return count;
        }
        private static bool ReadBool(BinaryReader reader)
        { byte value = reader.ReadByte(); if (value > 1) throw new InvalidDataException("Noncanonical weather bool."); return value == 1; }
        private static float ReadFinite(BinaryReader reader)
        { float value = reader.ReadSingle(); if (!Finite(value)) throw new InvalidDataException("Nonfinite weather scalar."); return value; }
        private static int ReadWeatherType(BinaryReader reader)
        { int value = reader.ReadInt32(); if (!WeatherType(value)) throw new InvalidDataException("Unknown weather type."); return value; }
        private static int ReadEngineState(BinaryReader reader)
        { int value = reader.ReadInt32(); if (!EngineState(value)) throw new InvalidDataException("Unknown environment state."); return value; }
        private static void WriteScalar(BinaryWriter writer, WeatherScalar scalar)
        {
            writer.Write(scalar.Type); writer.Write(scalar.Value); writer.Write(scalar.ForcedValue);
            writer.Write(scalar.NatureValue); writer.Write(scalar.ControllerValue); writer.Write(scalar.CurrentAmount);
            writer.Write(scalar.Speed); writer.Write(scalar.Max);
        }
        private static WeatherScalar ReadScalar(BinaryReader reader) => new WeatherScalar(ReadWeatherType(reader),
            ReadFinite(reader), ReadFinite(reader), ReadFinite(reader), ReadFinite(reader), ReadFinite(reader), ReadFinite(reader), ReadFinite(reader));
        private static void WriteBase(BinaryWriter writer, WeatherBaseWire state)
        {
            writer.Write(state.StartTime); writer.Write(state.AttackTime); writer.Write(state.Type);
            writer.Write(state.Value); WriteString(writer, state.LutTextureName);
        }
        private static WeatherBaseWire ReadBase(BinaryReader reader) => new WeatherBaseWire(ReadFinite(reader),
            ReadFinite(reader), ReadWeatherType(reader), ReadFinite(reader), ReadString(reader));
        private static void WriteSwitchableLine(BinaryWriter writer, IList<SwitchableWeatherWire> line)
        {
            writer.Write(line.Count);
            foreach (SwitchableWeatherWire state in line)
            {
                WriteString(writer, state.PresetName); WriteBase(writer, state.BaseState);
                writer.Write(state.DoDecNow); writer.Write(state.StartRemovingTime); writer.Write(state.DecTime);
            }
        }
        private static SwitchableWeatherWire[] ReadSwitchableLine(BinaryReader reader)
        {
            int count = ReadCount(reader, MaxEntries, 29);
            var line = new SwitchableWeatherWire[count];
            for (int index = 0; index < count; index++)
                line[index] = new SwitchableWeatherWire(ReadString(reader), ReadBase(reader), ReadBool(reader), ReadFinite(reader), ReadFinite(reader));
            return line;
        }
    }
}
