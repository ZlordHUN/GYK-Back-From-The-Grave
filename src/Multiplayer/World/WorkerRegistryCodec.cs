using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One immutable registry record; wire validation is codec-owned.</summary>
    internal sealed class WorkerRegistryEntry
    {
        public string Id { get; }
        public long WorkerUniqueId { get; }
        public bool ForceK { get; }
        public float ForcedK { get; }
        public long WgoUniqueId { get; }

        /// <summary>
        /// True when the host read the worker's join state (its root active flag and its linked bench) from its object. False
        /// leaves <see cref="Active"/> false and <see cref="LinkedWorkbenchUniqueId"/> zero (slice f-zombie-z4a).
        /// </summary>
        public bool JoinStateKnown { get; }

        /// <summary>The worker object's root active flag on the host's copy. Meaningful only when <see cref="JoinStateKnown"/>.</summary>
        public bool Active { get; }

        /// <summary>The workbench or mine that links the worker on the host's copy, or zero for none.</summary>
        public long LinkedWorkbenchUniqueId { get; }

        public WorkerRegistryEntry(
            string id, long workerUid, bool forceK, float forcedK, long wgoUid,
            bool joinStateKnown = false, bool active = false, long linkedWorkbenchUid = 0L)
        {
            Id = id;
            WorkerUniqueId = workerUid;
            ForceK = forceK;
            ForcedK = forceK ? forcedK : 0f;
            WgoUniqueId = wgoUid;
            JoinStateKnown = joinStateKnown;
            Active = joinStateKnown && active;
            LinkedWorkbenchUniqueId = joinStateKnown ? linkedWorkbenchUid : 0L;
        }
    }

    /// <summary>
    /// Complete immutable snapshot. The codec validates structural coherence;
    /// the adapter still authenticates the host and validates native definitions
    /// without resolving or mutating live worker WGOs.
    /// </summary>
    internal sealed class WorkerRegistrySnapshot
    {
        private readonly WorkerRegistryEntry[] entries;

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong Sequence { get; }
        public long LastUniqueId { get; }
        public int Count => entries.Length;

        internal WorkerRegistrySnapshot(
            ulong lobbyId, ulong hostSteamId, ulong epoch, ulong sequence,
            long lastUniqueId, IList<WorkerRegistryEntry> source)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            Epoch = epoch;
            Sequence = sequence;
            LastUniqueId = lastUniqueId;
            entries = new WorkerRegistryEntry[source.Count];
            for (int index = 0; index < entries.Length; index++)
                entries[index] = source[index];
        }

        public WorkerRegistryEntry GetEntry(int index) => entries[index];
    }

    /// <summary>
    /// Bounded full-registry grammar, not a prefix or delta. Namespace checks
    /// precede entry allocation, and no snapshot is published until every entry
    /// and exact EOF have passed. Numbers use the game's little-endian format.
    /// </summary>
    internal static class WorkerRegistryCodec
    {
        public const uint Magic = 0x524B5747; // ASCII GWKR, little endian.
        public const byte PayloadVersion = 3;
        public const int HeaderBytes = 47;
        public const int MaxWorkers = 4096;
        public const int MaxIdBytes = 256;
        public const int MaxPayloadBytes = 512 * 1024;

        /// <summary>The join-state flags byte of an entry: bit 0 the root active flag, bit 1 the state is known.</summary>
        public const byte JoinActiveBit = 1;
        public const byte JoinKnownBit = 2;

        private const int MinimumEntryBytes = 29;
        // The id length (2), the worker ID (8), the force flag (1), the WGO ID (8), the join flags (1) and the linked bench ID (8).
        private const int EntryBytesWithoutIdOrForcedK = 28;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool EnsureWireFieldCoverage() =>
            WorkerRegistryWireVocabulary.EnsureAllCoverage();

        public static bool TryEncode(
            ulong lobby, ulong host, ulong epoch, ulong sequence, long lastId,
            IList<WorkerRegistryEntry> entries, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage() || lobby == 0 || host == 0 || epoch == 0 || sequence == 0 ||
                lastId < 0 || entries == null)
                return false;

            try
            {
                int count = entries.Count;
                if (count < 0 || count > MaxWorkers)
                    return false;

                // Freeze caller collection references before serializing. Entry
                // fields and strings are immutable; later list edits cannot
                // change the validated records used for this frame.
                var frozen = new WorkerRegistryEntry[count];
                var workerIds = new HashSet<long>();
                var wgoIds = new HashSet<long>();
                int payloadBytes = HeaderBytes;
                for (int index = 0; index < count; index++)
                {
                    WorkerRegistryEntry entry = entries[index];
                    if (!IsValidEntry(entry, lastId) ||
                        !workerIds.Add(entry.WorkerUniqueId) ||
                        !wgoIds.Add(entry.WgoUniqueId))
                        return false;

                    int idBytes = StrictUtf8.GetByteCount(entry.Id);
                    if (idBytes == 0 || idBytes > MaxIdBytes)
                        return false;
                    int entryBytes = EntryBytesWithoutIdOrForcedK + idBytes +
                        (entry.ForceK ? sizeof(float) : 0);
                    if (entryBytes > MaxPayloadBytes - payloadBytes)
                        return false;

                    payloadBytes += entryBytes;
                    frozen[index] = entry;
                }

                // Caller-owned Count/indexer implementations may reenter the
                // guard while the collection is frozen. Refuse before bytes
                // are published if either immutable record lost coverage.
                if (!EnsureWireFieldCoverage())
                    return false;

                using (var stream = new MemoryStream(payloadBytes))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Magic);
                    writer.Write(PayloadVersion);
                    writer.Write(lobby);
                    writer.Write(host);
                    writer.Write(epoch);
                    writer.Write(sequence);
                    writer.Write(lastId);
                    writer.Write((ushort)count);
                    for (int index = 0; index < frozen.Length; index++)
                    {
                        WorkerRegistryEntry entry = frozen[index];
                        byte[] idBytes = StrictUtf8.GetBytes(entry.Id);
                        writer.Write((ushort)idBytes.Length);
                        writer.Write(idBytes);
                        writer.Write(entry.WorkerUniqueId);
                        writer.Write(entry.ForceK ? (byte)1 : (byte)0);
                        if (entry.ForceK)
                            writer.Write(entry.ForcedK);
                        writer.Write(entry.WgoUniqueId);
                        writer.Write(JoinFlags(entry));
                        writer.Write(entry.LinkedWorkbenchUniqueId);
                    }
                    writer.Flush();
                    if (stream.Length != payloadBytes)
                        return false;
                    byte[] candidate = stream.ToArray();
                    payload = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                // Invalid text or a caller collection changing during capture
                // must not publish a partial registry.
                payload = null;
                return false;
            }
        }

        public static bool TryDecode(
            byte[] payload, ulong expectedLobby, ulong expectedHost,
            ulong expectedEpoch, out WorkerRegistrySnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < HeaderBytes ||
                payload.Length > MaxPayloadBytes || expectedLobby == 0 ||
                expectedHost == 0 || expectedEpoch == 0)
                return false;

            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32() != Magic ||
                        reader.ReadByte() != PayloadVersion)
                        return false;

                    ulong lobby = reader.ReadUInt64();
                    ulong host = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64();
                    if (lobby != expectedLobby || host != expectedHost ||
                        epoch != expectedEpoch)
                        return false;

                    ulong sequence = reader.ReadUInt64();
                    long lastId = reader.ReadInt64();
                    int count = reader.ReadUInt16();
                    if (sequence == 0 || lastId < 0 || count > MaxWorkers ||
                        count > (stream.Length - stream.Position) / MinimumEntryBytes)
                        return false;

                    var entries = new WorkerRegistryEntry[count];
                    var workerIds = new HashSet<long>();
                    var wgoIds = new HashSet<long>();
                    for (int index = 0; index < count; index++)
                    {
                        if (stream.Length - stream.Position < sizeof(ushort))
                            return false;
                        int idLength = reader.ReadUInt16();
                        // Bound the advertised string and the fixed tail before
                        // allocating bytes or decoding any UTF-16 characters.
                        if (idLength == 0 || idLength > MaxIdBytes ||
                            stream.Length - stream.Position <
                                idLength + EntryBytesWithoutIdOrForcedK - sizeof(ushort))
                            return false;

                        byte[] idBytes = reader.ReadBytes(idLength);
                        if (idBytes.Length != idLength)
                            return false;
                        string id = StrictUtf8.GetString(idBytes);
                        long workerUid = reader.ReadInt64();
                        byte forceK = reader.ReadByte();
                        if (forceK > 1 ||
                            stream.Length - stream.Position <
                                sizeof(long) + (forceK == 1 ? sizeof(float) : 0) + sizeof(byte) + sizeof(long))
                            return false;

                        float forcedK = forceK == 1 ? reader.ReadSingle() : 0f;
                        long wgoUid = reader.ReadInt64();
                        byte joinFlags = reader.ReadByte();
                        long linkedBench = reader.ReadInt64();
                        // Only the two defined bits are valid. An unknown state carries no flag and no link: one canonical form.
                        if (joinFlags > (JoinActiveBit | JoinKnownBit) ||
                            ((joinFlags & JoinKnownBit) == 0 && (joinFlags != 0 || linkedBench != 0L)))
                            return false;
                        var entry = new WorkerRegistryEntry(
                            id, workerUid, forceK == 1, forcedK, wgoUid,
                            (joinFlags & JoinKnownBit) != 0, (joinFlags & JoinActiveBit) != 0, linkedBench);
                        if (!IsValidEntry(entry, lastId) ||
                            !workerIds.Add(workerUid) || !wgoIds.Add(wgoUid))
                            return false;
                        entries[index] = entry;
                    }

                    if (stream.Position != stream.Length)
                        return false;
                    var candidate = new WorkerRegistrySnapshot(
                        lobby, host, epoch, sequence, lastId, entries);
                    if (!EnsureWireFieldCoverage())
                        return false;
                    snapshot = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                // Strict UTF-8 and fixed-width reads fail closed, with no
                // partially decoded object graph escaping to native state.
                snapshot = null;
                return false;
            }
        }

        private static byte JoinFlags(WorkerRegistryEntry entry)
        {
            return (byte)((entry.JoinStateKnown ? JoinKnownBit : 0) | (entry.Active ? JoinActiveBit : 0));
        }

        private static bool IsValidEntry(WorkerRegistryEntry entry, long lastId)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                entry.Id.Length > MaxIdBytes || entry.WorkerUniqueId <= 0 ||
                entry.WorkerUniqueId > lastId || entry.WgoUniqueId <= 0 ||
                entry.LinkedWorkbenchUniqueId < 0 ||
                (entry.ForceK && (float.IsNaN(entry.ForcedK) ||
                    float.IsInfinity(entry.ForcedK) || entry.ForcedK < 0f)))
                return false;

            for (int index = 0; index < entry.Id.Length; index++)
            {
                if (char.IsControl(entry.Id[index]))
                    return false;
            }
            return true;
        }
    }
}
