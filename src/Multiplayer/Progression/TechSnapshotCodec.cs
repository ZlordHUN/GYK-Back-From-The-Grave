using System;
using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One saved native timer row: the definition id, the next run time and the
    /// started flag. The float keeps its exact bits, including the non-finite
    /// schedule the native code can produce for a one-shot row.
    /// </summary>
    internal readonly struct TechSnapshotTimer
    {
        public TechSnapshotTimer(string id, float nextExecutionTime, bool started)
        {
            Id = id;
            NextExecutionTime = nextExecutionTime;
            Started = started;
        }

        public string Id { get; }
        public float NextExecutionTime { get; }
        public bool Started { get; }
    }

    /// <summary>Detached, immutable full technology state, never a truncated prefix.</summary>
    internal sealed class TechSnapshot
    {
        private readonly string[][] strings;
        private readonly int[] branches;
        private readonly TechSnapshotTimer[] timers;

        // The host's global craft control flag. A frame without it (versions 2
        // and 3) sets hasGlobalCraftControl to false, and the local value stays.
        private readonly bool hasGlobalCraftControl;
        private readonly bool globalCraftControl;

        /// <summary>The host's global craft control flag, or null when the frame carries none.</summary>
        public bool? GetGlobalCraftControl() => hasGlobalCraftControl ? (bool?)globalCraftControl : null;

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong Sequence { get; }

        internal TechSnapshot(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            string[][] sourceStrings, int[] sourceBranches)
            : this(lobby, host, epoch, sequence, sourceStrings, sourceBranches,
                new TechSnapshotTimer[0])
        {
        }

        internal TechSnapshot(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            string[][] sourceStrings, int[] sourceBranches, TechSnapshotTimer[] sourceTimers)
            : this(lobby, host, epoch, sequence, sourceStrings, sourceBranches, sourceTimers, null)
        {
        }

        internal TechSnapshot(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            string[][] sourceStrings, int[] sourceBranches, TechSnapshotTimer[] sourceTimers,
            bool? globalCraftControl)
        {
            hasGlobalCraftControl = globalCraftControl.HasValue;
            this.globalCraftControl = globalCraftControl ?? false;
            LobbyId = lobby;
            HostSteamId = host;
            Epoch = epoch;
            Sequence = sequence;
            strings = new string[sourceStrings.Length][];
            for (int index = 0; index < strings.Length; index++)
                strings[index] = (string[])sourceStrings[index].Clone();
            branches = (int[])sourceBranches.Clone();
            timers = (TechSnapshotTimer[])sourceTimers.Clone();
        }

        public List<string> CopyStrings(int listIndex)
        {
            if (listIndex < 0 || listIndex >= strings.Length)
                throw new ArgumentOutOfRangeException(nameof(listIndex));
            return new List<string>(strings[listIndex]);
        }

        public List<int> CopyBranches() => new List<int>(branches);

        public TechSnapshotTimer[] CopyTimers() => (TechSnapshotTimer[])timers.Clone();
    }

    /// <summary>
    /// Bounded little-endian full snapshot. Lists 0–9 precede the branch list;
    /// list 10 follows it; slot 11 (the native timer rows) follows list 10. All
    /// text is strict UTF-8 and every byte is consumed. Native identifiers are
    /// preserved, including duplicates in the string lists, empty strings,
    /// case, and signed branch values; their semantics belong to the adapter.
    /// Timer ids are unique and bounded, because they are the match key.
    /// </summary>
    internal static class TechSnapshotCodec
    {
        // Version 4 is version 3 plus one trailing byte: the campaign's global
        // craft control flag (0 or 1), which the host sends to members. Version 3
        // carries slot 11 (the native timer rows) and no flag. Version 2 is the
        // earlier layout without slot 11 and is read as a variant with no timer
        // rows. Every other version byte is refused.
        public const byte Version = 4;
        public const byte TimerVersion = 3;
        public const byte LegacyVersion = 2;
        public const int UnlockedTechs = 0;
        public const int UnlockedCrafts = 1;
        public const int LockedCrafts = 2;
        public const int UnlockedWorks = 3;
        public const int UnlockedPhrases = 4;
        public const int UnlockedPerks = 5;
        public const int BlacklistedPhrases = 6;
        public const int CompletedOneTimeCrafts = 7;
        public const int RevealedTechs = 8;
        public const int VisibleTechs = 9;
        public const int GameLogicBlacklist = 10;
        public const int GameLogicTimers = 11;
        public const int StringListCount = 11;
        public const int MaxStringsPerList = 4096;
        public const int MaxBranches = 512;
        public const int MaxStringBytes = 1024;
        public const int MaxTimerRows = 1024;
        public const int MaxTimerIdBytes = 128;
        public const int MaxPayloadBytes = 512 * 1024;
        public const int HeaderBytes = 1 + 4 * sizeof(ulong);
        // Header, eleven string lists, the branch count and the timer count.
        public const int MinimumPayloadBytes = HeaderBytes + (StringListCount + 2) * sizeof(ushort);
        // Version 2: header, eleven string lists and the branch count, no timer count.
        public const int LegacyMinimumPayloadBytes = HeaderBytes + (StringListCount + 1) * sizeof(ushort);
        // Each timer row after its id: the float bits and the started byte.
        private const int TimerStateBytes = sizeof(uint) + 1;

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() =>
            TechnologySnapshotWireVocabulary.EnsureAllCoverage();

        /// <summary>The exact IEEE bits of a timer value, as an integer that round-trips.</summary>
        internal static uint SingleBits(float value) =>
            unchecked((uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0));

        private static float SingleFromBits(uint bits) =>
            BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);

        public static bool TryEncode(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            IList<string>[] lists, IList<int> branches, out byte[] payload)
        {
            return TryEncode(lobby, host, epoch, sequence, lists, branches,
                new TechSnapshotTimer[0], out payload);
        }

        public static bool TryEncode(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            IList<string>[] lists, IList<int> branches, IList<TechSnapshotTimer> timers,
            out byte[] payload)
        {
            return TryEncode(lobby, host, epoch, sequence, lists, branches, timers, null, out payload);
        }

        /// <summary>
        /// Encodes version 4 when <paramref name="globalCraftControl"/> has a value,
        /// and the version 3 layout (no flag) when it is null.
        /// </summary>
        public static bool TryEncode(
            ulong lobby, ulong host, ulong epoch, ulong sequence,
            IList<string>[] lists, IList<int> branches, IList<TechSnapshotTimer> timers,
            bool? globalCraftControl, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || lobby == 0 || host == 0 || epoch == 0 || sequence == 0 ||
                lists == null || lists.Length != StringListCount || branches == null || timers == null)
                return false;

            try
            {
                int branchCount = branches.Count;
                if (branchCount < 0 || branchCount > MaxBranches)
                    return false;
                var frozenBranches = new int[branchCount];
                for (int index = 0; index < branchCount; index++)
                    frozenBranches[index] = branches[index];

                // Copy caller-owned collections while bounding the complete
                // candidate. Only then allocate the output frame. Strings are
                // immutable; no later collection edits can alter this frame.
                int payloadBytes = MinimumPayloadBytes + branchCount * sizeof(int) +
                    (globalCraftControl.HasValue ? 1 : 0);
                var frozenLists = new string[StringListCount][];
                for (int listIndex = 0; listIndex < StringListCount; listIndex++)
                {
                    IList<string> source = lists[listIndex];
                    if (source == null)
                        return false;
                    int count = source.Count;
                    if (count < 0 || count > MaxStringsPerList)
                        return false;
                    var frozen = new string[count];
                    for (int index = 0; index < count; index++)
                    {
                        string value = source[index];
                        if (value == null || value.Length > MaxStringBytes)
                            return false;
                        int byteCount = StrictUtf8.GetByteCount(value);
                        if (byteCount > MaxStringBytes ||
                            byteCount + sizeof(ushort) > MaxPayloadBytes - payloadBytes)
                            return false;
                        payloadBytes += sizeof(ushort) + byteCount;
                        frozen[index] = value;
                    }
                    frozenLists[listIndex] = frozen;
                }

                int timerCount = timers.Count;
                if (timerCount < 0 || timerCount > MaxTimerRows)
                    return false;
                var frozenTimers = new TechSnapshotTimer[timerCount];
                var timerIds = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < timerCount; index++)
                {
                    TechSnapshotTimer timer = timers[index];
                    if (timer.Id == null)
                        return false;
                    int idBytes = StrictUtf8.GetByteCount(timer.Id);
                    if (idBytes > MaxTimerIdBytes || !timerIds.Add(timer.Id))
                        return false;
                    payloadBytes += sizeof(ushort) + idBytes + TimerStateBytes;
                    frozenTimers[index] = timer;
                }
                if (payloadBytes > MaxPayloadBytes)
                    return false;

                // A caller-owned Count/indexer can reenter the boundary. Do not
                // allocate or publish bytes if it revokes the pinned schema.
                if (!EnsureWireFieldCoverage())
                    return false;

                var candidate = new byte[payloadBytes];
                int offset = 0;
                candidate[offset++] = globalCraftControl.HasValue ? Version : TimerVersion;
                WriteUInt64(candidate, ref offset, lobby);
                WriteUInt64(candidate, ref offset, host);
                WriteUInt64(candidate, ref offset, epoch);
                WriteUInt64(candidate, ref offset, sequence);
                for (int listIndex = 0; listIndex < GameLogicBlacklist; listIndex++)
                    WriteStrings(candidate, ref offset, frozenLists[listIndex]);
                WriteUInt16(candidate, ref offset, frozenBranches.Length);
                for (int index = 0; index < frozenBranches.Length; index++)
                {
                    uint value = unchecked((uint)frozenBranches[index]);
                    for (int shift = 0; shift < 32; shift += 8)
                        candidate[offset++] = (byte)(value >> shift);
                }
                WriteStrings(candidate, ref offset, frozenLists[GameLogicBlacklist]);
                WriteTimers(candidate, ref offset, frozenTimers);
                if (globalCraftControl.HasValue)
                    candidate[offset++] = globalCraftControl.Value ? (byte)1 : (byte)0;
                if (offset != candidate.Length)
                    return false;
                payload = candidate;
                return true;
            }
            catch (Exception)
            {
                // Invalid Unicode or a caller collection changing during
                // capture must not publish partial state.
                payload = null;
                return false;
            }
        }

        public static bool TryDecode(
            byte[] payload, ulong expectedLobby, ulong expectedHost,
            ulong expectedEpoch, out TechSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < LegacyMinimumPayloadBytes ||
                payload.Length > MaxPayloadBytes || expectedLobby == 0 ||
                expectedHost == 0 || expectedEpoch == 0)
                return false;

            try
            {
                // Freeze the bounded wire buffer so validation and publication
                // cannot observe different bytes through a caller-owned alias.
                byte[] candidate = (byte[])payload.Clone();
                int offset = 0;
                byte version = candidate[offset++];
                if (version != Version && version != TimerVersion && version != LegacyVersion)
                    return false;
                bool hasTimers = version != LegacyVersion;
                bool hasFlag = version == Version;
                ulong lobby = ReadUInt64(candidate, ref offset);
                ulong host = ReadUInt64(candidate, ref offset);
                ulong epoch = ReadUInt64(candidate, ref offset);
                ulong sequence = ReadUInt64(candidate, ref offset);
                if (lobby != expectedLobby || host != expectedHost ||
                    epoch != expectedEpoch || sequence == 0)
                    return false;

                // Validate the entire grammar, counts, byte budget and text
                // before allocating any decoded lists or strings.
                for (int listIndex = 0; listIndex < GameLogicBlacklist; listIndex++)
                    if (!ValidateStrings(candidate, ref offset))
                        return false;
                if (candidate.Length - offset < sizeof(ushort))
                    return false;
                int branchCount = ReadUInt16(candidate, ref offset);
                if (branchCount > MaxBranches ||
                    branchCount > (candidate.Length - offset) / sizeof(int))
                    return false;
                offset += branchCount * sizeof(int);
                if (!ValidateStrings(candidate, ref offset) ||
                    (hasTimers && !ValidateTimers(candidate, ref offset)))
                    return false;
                if (hasFlag)
                {
                    if (candidate.Length - offset != 1 || candidate[offset] > 1)
                        return false;
                    offset++;
                }
                if (offset != candidate.Length)
                    return false;

                offset = HeaderBytes;
                var strings = new string[StringListCount][];
                for (int listIndex = 0; listIndex < GameLogicBlacklist; listIndex++)
                    strings[listIndex] = ReadStrings(candidate, ref offset);
                branchCount = ReadUInt16(candidate, ref offset);
                var decodedBranches = new int[branchCount];
                for (int index = 0; index < branchCount; index++)
                {
                    uint value = 0;
                    for (int shift = 0; shift < 32; shift += 8)
                        value |= (uint)candidate[offset++] << shift;
                    decodedBranches[index] = unchecked((int)value);
                }
                strings[GameLogicBlacklist] = ReadStrings(candidate, ref offset);
                TechSnapshotTimer[] timers = hasTimers
                    ? ReadTimers(candidate, ref offset)
                    : new TechSnapshotTimer[0];
                if (!EnsureWireFieldCoverage())
                    return false;
                bool? globalCraftControl = null;
                if (hasFlag)
                    globalCraftControl = candidate[offset++] != 0;
                snapshot = new TechSnapshot(lobby, host, epoch, sequence, strings, decodedBranches, timers,
                    globalCraftControl);
                return true;
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        private static bool ValidateStrings(byte[] candidate, ref int offset)
        {
            if (candidate.Length - offset < sizeof(ushort))
                return false;
            int count = ReadUInt16(candidate, ref offset);
            if (count > MaxStringsPerList ||
                count > (candidate.Length - offset) / sizeof(ushort))
                return false;
            for (int index = 0; index < count; index++)
            {
                if (candidate.Length - offset < sizeof(ushort))
                    return false;
                int byteCount = ReadUInt16(candidate, ref offset);
                if (byteCount > MaxStringBytes || byteCount > candidate.Length - offset)
                    return false;
                StrictUtf8.GetCharCount(candidate, offset, byteCount);
                offset += byteCount;
            }
            return true;
        }

        private static bool ValidateTimers(byte[] candidate, ref int offset)
        {
            if (candidate.Length - offset < sizeof(ushort))
                return false;
            int count = ReadUInt16(candidate, ref offset);
            if (count > MaxTimerRows ||
                count > (candidate.Length - offset) / (sizeof(ushort) + TimerStateBytes))
                return false;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < count; index++)
            {
                if (candidate.Length - offset < sizeof(ushort))
                    return false;
                int byteCount = ReadUInt16(candidate, ref offset);
                if (byteCount > MaxTimerIdBytes ||
                    candidate.Length - offset < byteCount + TimerStateBytes)
                    return false;
                string id = StrictUtf8.GetString(candidate, offset, byteCount);
                if (!ids.Add(id))
                    return false;
                offset += byteCount + TimerStateBytes;
                if (candidate[offset - 1] > 1)
                    return false;
            }
            return true;
        }

        private static void WriteTimers(byte[] candidate, ref int offset, TechSnapshotTimer[] timers)
        {
            WriteUInt16(candidate, ref offset, timers.Length);
            for (int index = 0; index < timers.Length; index++)
            {
                TechSnapshotTimer timer = timers[index];
                int byteCount = StrictUtf8.GetByteCount(timer.Id);
                WriteUInt16(candidate, ref offset, byteCount);
                offset += StrictUtf8.GetBytes(timer.Id, 0, timer.Id.Length, candidate, offset);
                WriteUInt32(candidate, ref offset, SingleBits(timer.NextExecutionTime));
                candidate[offset++] = timer.Started ? (byte)1 : (byte)0;
            }
        }

        private static TechSnapshotTimer[] ReadTimers(byte[] candidate, ref int offset)
        {
            int count = ReadUInt16(candidate, ref offset);
            var timers = new TechSnapshotTimer[count];
            for (int index = 0; index < count; index++)
            {
                int byteCount = ReadUInt16(candidate, ref offset);
                string id = StrictUtf8.GetString(candidate, offset, byteCount);
                offset += byteCount;
                float next = SingleFromBits(ReadUInt32(candidate, ref offset));
                bool started = candidate[offset++] == 1;
                timers[index] = new TechSnapshotTimer(id, next, started);
            }
            return timers;
        }

        private static void WriteStrings(byte[] candidate, ref int offset, string[] strings)
        {
            WriteUInt16(candidate, ref offset, strings.Length);
            for (int index = 0; index < strings.Length; index++)
            {
                string value = strings[index];
                int byteCount = StrictUtf8.GetByteCount(value);
                WriteUInt16(candidate, ref offset, byteCount);
                offset += StrictUtf8.GetBytes(value, 0, value.Length, candidate, offset);
            }
        }

        private static string[] ReadStrings(byte[] candidate, ref int offset)
        {
            int count = ReadUInt16(candidate, ref offset);
            var strings = new string[count];
            for (int index = 0; index < count; index++)
            {
                int byteCount = ReadUInt16(candidate, ref offset);
                strings[index] = StrictUtf8.GetString(candidate, offset, byteCount);
                offset += byteCount;
            }
            return strings;
        }

        private static void WriteUInt16(byte[] target, ref int offset, int value)
        {
            target[offset++] = (byte)value;
            target[offset++] = (byte)(value >> 8);
        }

        private static int ReadUInt16(byte[] source, ref int offset)
        {
            int value = source[offset++];
            return value | source[offset++] << 8;
        }

        private static void WriteUInt32(byte[] target, ref int offset, uint value)
        {
            for (int shift = 0; shift < 32; shift += 8)
                target[offset++] = (byte)(value >> shift);
        }

        private static uint ReadUInt32(byte[] source, ref int offset)
        {
            uint value = 0;
            for (int shift = 0; shift < 32; shift += 8)
                value |= (uint)source[offset++] << shift;
            return value;
        }

        private static void WriteUInt64(byte[] target, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                target[offset++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] source, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)source[offset++] << shift;
            return value;
        }
    }
}
