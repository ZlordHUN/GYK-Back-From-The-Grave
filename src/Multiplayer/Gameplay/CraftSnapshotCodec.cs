using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable, detached craft state batch. This is the existing sparse projection,
    /// not a complete world-craft inventory or evidence of native application.
    /// </summary>
    internal sealed class CraftSnapshot
    {
        private readonly CraftSync.CraftStateEntry[] entries;
        public uint Sequence { get; }

        internal static bool EnsureRecordTypeCoverage() =>
            CraftSnapshotWireProtocolVocabulary.EnsureAllCoverage();

        internal CraftSnapshot(uint sequence, IList<CraftSync.CraftStateEntry> source)
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            if (source == null) throw new ArgumentNullException(nameof(source));
            Sequence = sequence;
            entries = new CraftSync.CraftStateEntry[source.Count];
            for (int i = 0; i < entries.Length; i++) entries[i] = CloneEntry(source[i]);
        }

        public List<CraftSync.CraftStateEntry> CopyEntries()
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            var copy = new List<CraftSync.CraftStateEntry>(entries.Length);
            for (int i = 0; i < entries.Length; i++) copy.Add(CloneEntry(entries[i]));
            return copy;
        }

        internal static CraftSync.CraftStateEntry CloneEntry(CraftSync.CraftStateEntry source)
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            if (source == null) throw new ArgumentException("Missing craft state entry.");
            if (!HasExactRuntimeTypes(source))
                throw new ArgumentException("Unexpected craft state entry subtype.");
            var copy = new CraftSync.CraftStateEntry
            {
                UniqueId = source.UniqueId, ObjId = source.ObjId, CustomTag = source.CustomTag,
                PosX = source.PosX, PosY = source.PosY, PosZ = source.PosZ,
                Available = source.Available, IsCrafting = source.IsCrafting,
                CurrentCraftId = source.CurrentCraftId, CraftAmount = source.CraftAmount,
                Progress = source.Progress, CurItemId = source.CurItemId, CurItemDur = source.CurItemDur,
                DurItemId = source.DurItemId, DurItemDur = source.DurItemDur,
                MultiqualityItemId = source.MultiqualityItemId,
                HasMultiqualityResult = source.HasMultiqualityResult,
                LastCraftId = source.LastCraftId, LastCraftId2 = source.LastCraftId2,
                CurLastCraftSlot = source.CurLastCraftSlot,
                IsGratitudeSpent = source.IsGratitudeSpent,
                IsCurrentCraftGratitude = source.IsCurrentCraftGratitude,
                WorkerIsPaused = source.WorkerIsPaused, OperationId = source.OperationId,
                SpawnIncarnation = source.SpawnIncarnation
            };
            // Values absent from the v4 wire are not part of this projection.
            if (copy.HasMultiqualityResult)
            {
                copy.MultiqualityResultValueItems = source.MultiqualityResultValueItems;
                copy.MultiqualityResultValuePerks = source.MultiqualityResultValuePerks;
                copy.MultiqualityResultValueDifficulty = source.MultiqualityResultValueDifficulty;
                copy.MultiqualityResultQp1 = source.MultiqualityResultQp1;
                copy.MultiqualityResultQp2 = source.MultiqualityResultQp2;
                copy.MultiqualityResultQp3 = source.MultiqualityResultQp3;
            }
            // The legacy writer encodes null and empty queues identically.
            var queue = source.Queue;
            int count = queue == null ? 0 : queue.Count;
            if (count > CraftSnapshotCodec.MaxQueueItems) throw new ArgumentException("Craft queue exceeds its bound.");
            copy.Queue = new List<CraftSync.CraftQueueEntry>(count);
            for (int i = 0; i < count; i++)
            {
                var item = queue[i];
                if (item == null) throw new ArgumentException("Missing craft queue item.");
                if (item.GetType() != typeof(CraftSync.CraftQueueEntry))
                    throw new ArgumentException("Unexpected craft queue entry subtype.");
                copy.Queue.Add(new CraftSync.CraftQueueEntry
                {
                    Id = item.Id, N = item.N, Infinite = item.Infinite,
                    IsGratitudePointsCraft = item.IsGratitudePointsCraft
                });
            }
            // Body part parameters: a detached copy; a null list is the empty list.
            var parameterKeys = source.CurItemParamKeys ?? new List<string>(0);
            var parameterValues = source.CurItemParamValues ?? new List<float>(0);
            if (parameterKeys.Count != parameterValues.Count || parameterKeys.Count > CraftBodyPartParameters.MaxCount)
                throw new ArgumentException("Body part parameters are not paired or exceed their bound.");
            copy.CurItemParamKeys = new List<string>(parameterKeys);
            copy.CurItemParamValues = new List<float>(parameterValues);
            return copy;
        }

        internal static bool HasExactRuntimeTypes(CraftSync.CraftStateEntry entry)
        {
            if (!EnsureRecordTypeCoverage() || entry == null || entry.GetType() != typeof(CraftSync.CraftStateEntry))
                return false;
            if (entry.CurItemParamKeys != null && entry.CurItemParamKeys.GetType() != typeof(List<string>)) return false;
            if (entry.CurItemParamValues != null && entry.CurItemParamValues.GetType() != typeof(List<float>)) return false;
            var queue = entry.Queue;
            if (queue == null) return true;
            if (queue.GetType() != typeof(List<CraftSync.CraftQueueEntry>))
                return false;
            for (int i = 0; i < queue.Count; i++)
                if (queue[i] == null || queue[i].GetType() != typeof(CraftSync.CraftQueueEntry)) return false;
            return true;
        }
    }

    /// <summary>
    /// The parameters of a body part that a station holds in its current slot.
    /// Only a running autopsy (<c>ex:</c>) or insertion (<c>insert:</c>) job carries
    /// them. The keys are the item's own parameter names, sorted and unique; the
    /// reserved GameRes names route to other fields and are refused.
    /// </summary>
    internal static class CraftBodyPartParameters
    {
        public const int MaxCount = 32;
        public const int MaxKeyLength = 64;
        public const float MaxMagnitude = 1000000000f;

        internal static bool IsBodyPartCraftId(string craftId) =>
            craftId != null && (craftId.StartsWith("ex:", StringComparison.Ordinal) ||
                craftId.StartsWith("insert:", StringComparison.Ordinal));

        internal static bool IsReservedKey(string key) =>
            key == "hp" || key == "progress" || key == "money" || key == "durability";

        internal static bool TryValidate(IList<string> keys, IList<float> values)
        {
            if (keys == null || values == null || keys.Count != values.Count || keys.Count > MaxCount) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                float value = values[i];
                if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || IsReservedKey(key) || !seen.Add(key)) return false;
                if (float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value) > MaxMagnitude) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Strict version-four subtype-zero state batches. Authority, sequence admission,
    /// native definition lookup and application remain the adapter's responsibility.
    /// </summary>
    internal static class CraftSnapshotCodec
    {
        // Version 9 (protocol revision 70, unreleased): each entry ends with the station's creation generation (a u32 after the body part parameters).
        // Version 8 added a body part's parameters. The craft lane shares this one version byte across its snapshot, event
        // and settlement frames, so each bump refuses the older layout of all three.
        public const byte PayloadVersion = 9;
        public const byte SnapshotSubtype = 0;
        public const int HeaderBytes = 8;
        public const int MinimumPayloadBytes = HeaderBytes;
        // The joiner's starting craft baseline names every craft station of the world, and a
        // fresh world already has more than 2,048 (fences, stairs and other buildables count):
        // at the old 2,048 the host refused the baseline on every retry and every join failed.
        // An idle entry is about 90 bytes, so 16,384 entries fit in 2 MiB. The count is a u16
        // on the wire, and the reliable transport fragments frames up to 8 MiB.
        public const int MaxPayloadBytes = 2 * 1024 * 1024;
        public const int MaxEntries = 16384;
        // Live publications (ordinary snapshots, recovery pages and events) keep the
        // earlier bounds: only the starting baseline names every station at once.
        public const int MaxLivePayloadBytes = 256 * 1024;
        public const int MaxLiveEntries = 2048;
        public const int MaxQueueItems = 32;
        public const int MaxStringBytes = 1024;
        private const int MinimumEntryBytes = 64; // 56 fixed bytes (the operation id is 8 of them) and two more for the queue count
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool TryCreate(uint sequence, IList<CraftSync.CraftStateEntry> entries,
            out CraftSnapshot snapshot) =>
            TryCreate(sequence, entries, MaxEntries, MaxPayloadBytes, out snapshot);

        /// <summary>The same grammar under the live bounds, for an ordinary snapshot or a recovery page.</summary>
        public static bool TryCreateLive(uint sequence, IList<CraftSync.CraftStateEntry> entries,
            out CraftSnapshot snapshot) =>
            TryCreate(sequence, entries, MaxLiveEntries, MaxLivePayloadBytes, out snapshot);

        private static bool TryCreate(uint sequence, IList<CraftSync.CraftStateEntry> entries,
            int maxEntries, int maxPayloadBytes, out CraftSnapshot snapshot)
        {
            snapshot = null;
            if (!CraftSnapshot.EnsureRecordTypeCoverage() || entries == null) return false;
            try
            {
                int count = entries.Count;
                if (count < 0 || count > maxEntries) return false;
                var detached = new List<CraftSync.CraftStateEntry>(count);
                var positiveIds = new HashSet<long>();
                int byteCount = HeaderBytes;
                for (int i = 0; i < count; i++)
                {
                    var entry = CraftSnapshot.CloneEntry(entries[i]);
                    if (entry.UniqueId > 0 && !positiveIds.Add(entry.UniqueId)) return false;
                    if (!ValidateEntry(entry, ref byteCount) || byteCount > maxPayloadBytes) return false;
                    detached.Add(entry);
                }
                snapshot = new CraftSnapshot(sequence, detached);
                return true;
            }
            catch (Exception) { snapshot = null; return false; }
        }

        public static bool TryEncode(CraftSnapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!CraftSnapshot.EnsureRecordTypeCoverage() || snapshot == null) return false;
            try
            {
                // Even internal construction cannot bypass the wire's validation.
                if (!TryCreate(snapshot.Sequence, snapshot.CopyEntries(), out CraftSnapshot frozen)) return false;
                var entries = frozen.CopyEntries();
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(PayloadVersion); writer.Write(SnapshotSubtype);
                    writer.Write(frozen.Sequence); writer.Write((ushort)entries.Count);
                    for (int i = 0; i < entries.Count; i++) WriteEntry(writer, entries[i]);
                    writer.Flush();
                    if (stream.Length > MaxPayloadBytes) return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out CraftSnapshot snapshot)
        {
            snapshot = null;
            if (!CraftSnapshot.EnsureRecordTypeCoverage() || payload == null ||
                payload.Length < HeaderBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    if (reader.ReadByte() != PayloadVersion || reader.ReadByte() != SnapshotSubtype) return false;
                    uint sequence = reader.ReadUInt32();
                    int count = reader.ReadUInt16();
                    if (count > MaxEntries || count > (stream.Length - stream.Position) / MinimumEntryBytes) return false;
                    var entries = new List<CraftSync.CraftStateEntry>(count);
                    for (int i = 0; i < count; i++) entries.Add(ReadEntry(reader));
                    if (stream.Position != stream.Length) return false;
                    return TryCreate(sequence, entries, out snapshot);
                }
            }
            catch (Exception) { snapshot = null; return false; }
        }

        public static string ContentFingerprint(CraftSnapshot snapshot)
        {
            if (!TryEncode(snapshot, out byte[] payload)) return null;
            using (var sha = SHA256.Create())
            {
                // Version/subtype are fixed; omit only the per-message sequence.
                byte[] hash = sha.ComputeHash(payload, 6, payload.Length - 6);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static bool ValidateEntry(CraftSync.CraftStateEntry entry, ref int byteCount)
        {
            byteCount += 56 + (entry.HasMultiqualityResult ? 24 : 0);
            if (!Finite(entry.PosX) || !Finite(entry.PosY) || !Finite(entry.PosZ) ||
                !Finite(entry.Progress) || !Finite(entry.CurItemDur) || !Finite(entry.DurItemDur)) return false;
            if (entry.HasMultiqualityResult &&
                (!Finite(entry.MultiqualityResultValueItems) || !Finite(entry.MultiqualityResultValuePerks) ||
                 !Finite(entry.MultiqualityResultValueDifficulty) || !Finite(entry.MultiqualityResultQp1) ||
                 !Finite(entry.MultiqualityResultQp2) || !Finite(entry.MultiqualityResultQp3))) return false;
            if (!AddString(entry.ObjId, ref byteCount) || !AddString(entry.CustomTag, ref byteCount) ||
                !AddString(entry.CurrentCraftId, ref byteCount) || !AddString(entry.CurItemId, ref byteCount) ||
                !AddString(entry.DurItemId, ref byteCount) || !AddString(entry.MultiqualityItemId, ref byteCount) ||
                !AddString(entry.LastCraftId, ref byteCount) || !AddString(entry.LastCraftId2, ref byteCount)) return false;
            for (int i = 0; i < entry.Queue.Count; i++)
            {
                byteCount += 6;
                if (!AddString(entry.Queue[i].Id, ref byteCount)) return false;
            }
            var parameterKeys = entry.CurItemParamKeys ?? new List<string>(0);
            var parameterValues = entry.CurItemParamValues ?? new List<float>(0);
            if (!CraftBodyPartParameters.TryValidate(parameterKeys, parameterValues)) return false;
            byteCount += 2;
            for (int i = 0; i < parameterKeys.Count; i++)
            {
                byteCount += 4;
                if (!AddString(parameterKeys[i], ref byteCount)) return false;
            }
            // 0 names a saved station. A host creation is above the base generation, which no row may name.
            if (entry.SpawnIncarnation == 1U) return false;
            byteCount += 4;
            return byteCount <= MaxPayloadBytes;
        }

        private static bool AddString(string value, ref int byteCount)
        {
            if (value == null || value.Length > MaxStringBytes) return false;
            int length = StrictUtf8.GetByteCount(value);
            if (length > MaxStringBytes) return false;
            byteCount += length + (length < 128 ? 1 : 2);
            return byteCount <= MaxPayloadBytes;
        }

        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }

        private static void WriteEntry(BinaryWriter writer, CraftSync.CraftStateEntry entry)
        {
            writer.Write(entry.UniqueId); writer.Write(entry.ObjId); writer.Write(entry.CustomTag);
            writer.Write(entry.PosX); writer.Write(entry.PosY); writer.Write(entry.PosZ);
            writer.Write(entry.Available); writer.Write(entry.IsCrafting); writer.Write(entry.CurrentCraftId);
            writer.Write(entry.CraftAmount); writer.Write(entry.Progress);
            writer.Write(entry.CurItemId); writer.Write(entry.CurItemDur);
            writer.Write(entry.DurItemId); writer.Write(entry.DurItemDur);
            writer.Write(entry.MultiqualityItemId); writer.Write(entry.HasMultiqualityResult);
            if (entry.HasMultiqualityResult)
            {
                writer.Write(entry.MultiqualityResultValueItems); writer.Write(entry.MultiqualityResultValuePerks);
                writer.Write(entry.MultiqualityResultValueDifficulty); writer.Write(entry.MultiqualityResultQp1);
                writer.Write(entry.MultiqualityResultQp2); writer.Write(entry.MultiqualityResultQp3);
            }
            writer.Write(entry.LastCraftId); writer.Write(entry.LastCraftId2); writer.Write(entry.CurLastCraftSlot);
            writer.Write(entry.IsGratitudeSpent); writer.Write(entry.IsCurrentCraftGratitude); writer.Write(entry.WorkerIsPaused);
            writer.Write(entry.OperationId);
            writer.Write((ushort)entry.Queue.Count);
            for (int i = 0; i < entry.Queue.Count; i++)
            {
                var item = entry.Queue[i];
                writer.Write(item.Id); writer.Write(item.N); writer.Write(item.Infinite); writer.Write(item.IsGratitudePointsCraft);
            }
            writer.Write((ushort)entry.CurItemParamKeys.Count);
            for (int i = 0; i < entry.CurItemParamKeys.Count; i++)
            {
                writer.Write(entry.CurItemParamKeys[i]);
                writer.Write(entry.CurItemParamValues[i]);
            }
            writer.Write(entry.SpawnIncarnation);
        }

        internal static CraftSync.CraftStateEntry ReadEntry(BinaryReader reader)
        {
            if (!CraftSnapshot.EnsureRecordTypeCoverage())
                throw new InvalidDataException("Craft snapshot record coverage is unavailable.");
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            var entry = new CraftSync.CraftStateEntry
            {
                UniqueId = reader.ReadInt64(), ObjId = ReadString(reader), CustomTag = ReadString(reader),
                PosX = ReadFloat(reader), PosY = ReadFloat(reader), PosZ = ReadFloat(reader),
                Available = ReadBool(reader), IsCrafting = ReadBool(reader), CurrentCraftId = ReadString(reader),
                CraftAmount = reader.ReadInt32(), Progress = ReadFloat(reader),
                CurItemId = ReadString(reader), CurItemDur = ReadFloat(reader),
                DurItemId = ReadString(reader), DurItemDur = ReadFloat(reader),
                MultiqualityItemId = ReadString(reader), HasMultiqualityResult = ReadBool(reader)
            };
            if (entry.HasMultiqualityResult)
            {
                entry.MultiqualityResultValueItems = ReadFloat(reader); entry.MultiqualityResultValuePerks = ReadFloat(reader);
                entry.MultiqualityResultValueDifficulty = ReadFloat(reader); entry.MultiqualityResultQp1 = ReadFloat(reader);
                entry.MultiqualityResultQp2 = ReadFloat(reader); entry.MultiqualityResultQp3 = ReadFloat(reader);
            }
            entry.LastCraftId = ReadString(reader); entry.LastCraftId2 = ReadString(reader);
            entry.CurLastCraftSlot = reader.ReadInt32(); entry.IsGratitudeSpent = ReadBool(reader);
            entry.IsCurrentCraftGratitude = ReadBool(reader); entry.WorkerIsPaused = ReadBool(reader);
            entry.OperationId = reader.ReadUInt64();
            int count = reader.ReadUInt16();
            if (count > MaxQueueItems || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 7)
                throw new InvalidDataException("Craft queue exceeds its bound or remaining payload.");
            entry.Queue = new List<CraftSync.CraftQueueEntry>(count);
            for (int i = 0; i < count; i++) entry.Queue.Add(new CraftSync.CraftQueueEntry
            {
                Id = ReadString(reader), N = reader.ReadInt32(),
                Infinite = ReadBool(reader), IsGratitudePointsCraft = ReadBool(reader)
            });
            int parameterCount = reader.ReadUInt16();
            if (parameterCount > CraftBodyPartParameters.MaxCount ||
                parameterCount > (reader.BaseStream.Length - reader.BaseStream.Position) / 5)
                throw new InvalidDataException("Body part parameters exceed their bound or remaining payload.");
            entry.CurItemParamKeys = new List<string>(parameterCount);
            entry.CurItemParamValues = new List<float>(parameterCount);
            for (int i = 0; i < parameterCount; i++)
            {
                entry.CurItemParamKeys.Add(ReadString(reader));
                entry.CurItemParamValues.Add(ReadFloat(reader));
            }
            entry.SpawnIncarnation = reader.ReadUInt32();
            return entry;
        }

        internal static float ReadFloat(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (!Finite(value)) throw new InvalidDataException("Nonfinite craft value.");
            return value;
        }

        internal static bool ReadBool(BinaryReader reader)
        {
            byte value = reader.ReadByte();
            if (value > 1) throw new InvalidDataException("Invalid craft boolean.");
            return value == 1;
        }

        internal static string ReadString(BinaryReader reader)
        {
            int first = reader.ReadByte(), length = first & 0x7f;
            if ((first & 0x80) != 0)
            {
                int second = reader.ReadByte();
                if ((second & 0x80) != 0 || second == 0) throw new InvalidDataException("Noncanonical craft string length.");
                length |= second << 7;
            }
            if (length > MaxStringBytes || reader.BaseStream.Length - reader.BaseStream.Position < length)
                throw new InvalidDataException("Invalid craft string length.");
            return StrictUtf8.GetString(reader.ReadBytes(length));
        }
    }
}
