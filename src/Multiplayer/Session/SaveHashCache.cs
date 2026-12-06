using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Persistent cache mapping host Steam ID + host save identity -> locally cached
    /// co-op save slot.
    /// Used to skip re-downloading the host's save when its contents haven't changed
    /// since the last join.
    ///
    /// On disk layout: {saveFolder}/coop_save_cache.txt
    /// </summary>
    public static class SaveHashCache
    {
        [Serializable]
        public class Entry
        {
            public ulong hostId;
            public string hostSlotFilename;
            public int worldSeed = -1;
            public string slotFilename;   // e.g. "coop_20260424_225034"
            public string hash;           // SHA256 hex of the .dat file at the time of caching
            public string realTime;       // for UI / debugging
            public long storedAtUnix;
        }

        private const string CACHE_FILENAME = "coop_save_cache.txt";

        // Explicit file-schema marker. Schema 1 is the identity-less four/five
        // column row set; schema 2 is the seven-column world-seed/host-slot row set.
        // Headerless files remain readable and are rewritten with the marker by the
        // next save (lazy migration).
        internal const int CurrentSchema = 2;
        internal const string SchemaHeaderPrefix = "# gkc-cache-schema=";
        internal const string SchemaHeader = SchemaHeaderPrefix + "2";

        // Keep entries in memory after first load
        private static Dictionary<string, Entry> _entries;
        private static bool _writeBlocked;
        private static string _loadedCachePath;
        private static string _lastRecoveryNotice;
        private static bool _loadedCacheExists;
        private static byte[] _loadedCacheBytes;
        private static bool _loadedSnapshotCaptured;
        private static readonly object _lock = new object();

        private static string CachePath => PlatformSpecific.GetSaveFolder() + CACHE_FILENAME;

        private static void EnsureLoaded()
        {
            if (_entries != null) return;

            lock (_lock)
            {
                if (_entries != null) return;
                _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                _writeBlocked = false;
                _loadedCachePath = null;
                _loadedCacheExists = false;
                _loadedCacheBytes = null;
                _loadedSnapshotCaptured = false;

                try
                {
                    string path = Path.GetFullPath(CachePath);
                    _loadedCachePath = path;
                    if (!TryReadCacheFile(path, out bool exists, out byte[] snapshot))
                    {
                        BlockWrites("cache could not be read reliably");
                        return;
                    }
                    if (exists && IsTornSchemaMarkerTail(snapshot))
                    {
                        // The in-place rewrite was cut inside the schema marker, so the
                        // marker can never be read and would block the cache for good.
                        // Nothing before the marker is data: move the file aside with its
                        // reason (never delete it) and start from an empty cache.
                        if (TryQuarantineTornCache(path, "torn-schema-marker"))
                        {
                            exists = false;
                            snapshot = null;
                        }
                    }
                    _loadedCacheExists = exists;
                    _loadedCacheBytes = snapshot;
                    _loadedSnapshotCaptured = true;
                    if (!exists) return;

                    // Schema 2 row layout:
                    // <hostId>\t<worldSeed>\t<hostSlot>\t<localSlot>\t<hash>\t<storedAtUnix>\t<realTime>
                    // Schema 1 is the previous four/five-column host-only layout.
                    // A headerless file keeps the historical per-row detection.
                    int declaredSchema = 0;
                    bool sawData = false;
                    using (var memory = new MemoryStream(snapshot, false))
                    using (var reader = new StreamReader(memory, Encoding.UTF8, true))
                    {
                        string rawLine;
                        while ((rawLine = reader.ReadLine()) != null)
                        {
                            string line = rawLine ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(line))
                            {
                                continue;
                            }

                            string trimmed = line.TrimStart();
                            if (trimmed.StartsWith("#", StringComparison.Ordinal))
                            {
                                if (!trimmed.StartsWith(SchemaHeaderPrefix,
                                        StringComparison.Ordinal))
                                    continue;
                                if (sawData || declaredSchema != 0 ||
                                    !TryParseSchema(trimmed.Substring(
                                        SchemaHeaderPrefix.Length), out int headerSchema))
                                {
                                    BlockWrites("ambiguous, repeated or unsupported schema marker");
                                    return;
                                }
                                declaredSchema = headerSchema;
                                continue;
                            }
                            sawData = true;

                            // The cache format is tab-delimited and each supported
                            // layout has an exact number of columns. A bounded split
                            // would fold an eighth or later column into the final
                            // field and accidentally accept a malformed row.
                            string[] parts = line.Split(new[] { '\t' });
                            if (parts.Length < 4 ||
                                !ulong.TryParse(parts[0], out ulong hostId) ||
                                hostId == 0)
                            {
                                continue;
                            }

                            bool isSevenColumn = parts.Length == 7;
                            bool isLegacyColumn = parts.Length == 4 || parts.Length == 5;
                            bool accepted = declaredSchema == 0
                                ? isSevenColumn || isLegacyColumn
                                : declaredSchema == CurrentSchema
                                    ? isSevenColumn
                                    : isLegacyColumn;
                            if (!accepted)
                            {
                                CoopMod.Logger.LogWarning(
                                    "[SaveHashCache] Dropping a cache row that does not " +
                                    "match the declared schema");
                                continue;
                            }

                            string hostSlotFilename;
                            int worldSeed;
                            string slotFilename;
                            string hash;
                            long storedAt;
                            string realTime;
                            if (isSevenColumn)
                            {
                                // Seven columns are only ever the v2 layout. A corrupt
                                // or non-numeric seed must not fall through to the v1
                                // branch, where the shifted columns would name a
                                // different slot and hash.
                                if (!int.TryParse(parts[1], out worldSeed))
                                {
                                    CoopMod.Logger.LogWarning(
                                        "[SaveHashCache] Dropping malformed v2 entry with a non-numeric world seed");
                                    continue;
                                }
                                hostSlotFilename = NormalizeHostSlot(parts[2]);
                                slotFilename = parts[3];
                                hash = parts[4];
                                long.TryParse(parts[5], out storedAt);
                                realTime = parts[6];
                            }
                            else
                            {
                                // V1: hostId, localSlot, hash, storedAtUnix, realTime.
                                hostSlotFilename = string.Empty;
                                slotFilename = parts[1];
                                hash = parts[2];
                                long.TryParse(parts[3], out storedAt);
                                realTime = parts.Length == 5 ? parts[4] : string.Empty;
                                worldSeed = ComputeSlotWorldSeed(slotFilename);
                            }

                            if (!SlotExists(slotFilename))
                            {
                                CoopMod.Logger.LogInfo(
                                    $"[SaveHashCache] Dropping stale entry for host {hostId} (slot '{slotFilename}' no longer on disk)");
                                continue;
                            }

                            var entry = new Entry
                            {
                                hostId = hostId,
                                hostSlotFilename = hostSlotFilename,
                                worldSeed = worldSeed,
                                slotFilename = slotFilename,
                                hash = hash,
                                realTime = realTime,
                                storedAtUnix = storedAt
                            };
                            _entries[BuildStorageKey(entry)] = entry;
                        }
                    }

                    CoopMod.Logger.LogInfo($"[SaveHashCache] Loaded {_entries.Count} cached host save(s) from {path}");
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[SaveHashCache] Failed to load cache: {ex.Message}");
                    BlockWrites("cache loading failed before a complete snapshot was parsed");
                }
            }
        }

        private static bool SlotExists(string slotFilename)
        {
            if (string.IsNullOrEmpty(slotFilename)) return false;
            try
            {
                string folder = PlatformSpecific.GetSaveFolder();
                return File.Exists(folder + slotFilename + ".dat")
                    && File.Exists(folder + slotFilename + ".info");
            }
            catch { return false; }
        }

        private static void SaveToDisk()
        {
            if (!EnsureStorageUnchanged()) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# Graveyard Keeper Back From The Grave - cached host saves");
                sb.AppendLine(SchemaHeader);
                sb.AppendLine("# Format v2: hostId<TAB>worldSeed<TAB>hostSlot<TAB>localSlot<TAB>hash<TAB>storedAtUnix<TAB>realTime");
                foreach (var e in _entries.Values)
                {
                    // Sanitise tabs and newlines in realTime just in case.
                    string safeReal = (e.realTime ?? string.Empty).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
                    string safeHostSlot = NormalizeHostSlot(e.hostSlotFilename)
                        .Replace('\t', ' ')
                        .Replace('\n', ' ')
                        .Replace('\r', ' ');
                    sb.Append(e.hostId).Append('\t')
                      .Append(e.worldSeed).Append('\t')
                      .Append(safeHostSlot).Append('\t')
                      .Append(e.slotFilename ?? string.Empty).Append('\t')
                      .Append(e.hash ?? string.Empty).Append('\t')
                      .Append(e.storedAtUnix).Append('\t')
                      .Append(safeReal).Append('\n');
                }
                byte[] intendedBytes = new UTF8Encoding(false).GetBytes(sb.ToString());
                File.WriteAllBytes(_loadedCachePath, intendedBytes);
                if (!TryReadCacheFile(_loadedCachePath, out bool exists,
                        out byte[] snapshot) || !exists ||
                    !BytesEqual(intendedBytes, snapshot))
                {
                    BlockWrites("cache write could not be verified byte for byte");
                    return;
                }
                _loadedCacheExists = true;
                _loadedCacheBytes = snapshot;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SaveHashCache] Failed to write cache: {ex.Message}");
                BlockWrites("cache write did not complete reliably");
            }
        }

        /// <summary>
        /// Look up the cached slot+hash for a given host. Returns null if none.
        /// Also verifies the slot files are still on disk.
        /// </summary>
        public static Entry Get(ulong hostId)
        {
            EnsureLoaded();
            lock (_lock)
            {
                Entry newest = null;
                var staleKeys = new List<string>();
                foreach (var pair in _entries)
                {
                    Entry entry = pair.Value;
                    if (entry.hostId != hostId)
                        continue;
                    if (!SlotExists(entry.slotFilename))
                    {
                        staleKeys.Add(pair.Key);
                        continue;
                    }
                    if (newest == null || entry.storedAtUnix > newest.storedAtUnix)
                        newest = entry;
                }

                for (int i = 0; i < staleKeys.Count; i++)
                    _entries.Remove(staleKeys[i]);
                if (staleKeys.Count > 0)
                    SaveToDisk();

                return newest;
            }
        }

        /// <summary>
        /// Find the local mirror for one exact host campaign. A legacy host-only
        /// entry is upgraded when its saved world seed matches.
        /// </summary>
        public static Entry Get(
            ulong hostId,
            string hostSlotFilename,
            int worldSeed)
        {
            string normalizedHostSlot = NormalizeHostSlot(hostSlotFilename);
            if (hostId == 0 || string.IsNullOrEmpty(normalizedHostSlot) ||
                worldSeed < 0)
            {
                return null;
            }

            EnsureLoaded();
            lock (_lock)
            {
                Entry legacyMatch = null;
                string legacyKey = null;
                var staleKeys = new List<string>();
                foreach (var pair in _entries)
                {
                    Entry entry = pair.Value;
                    if (entry.hostId != hostId)
                        continue;
                    if (!SlotExists(entry.slotFilename))
                    {
                        staleKeys.Add(pair.Key);
                        continue;
                    }
                    int entryWorldSeed = entry.worldSeed;
                    if (entryWorldSeed < 0 &&
                        string.IsNullOrEmpty(entry.hostSlotFilename))
                    {
                        entryWorldSeed = ComputeSlotWorldSeed(
                            entry.slotFilename);
                    }
                    if (entryWorldSeed != worldSeed)
                        continue;

                    if (string.Equals(
                            NormalizeHostSlot(entry.hostSlotFilename),
                            normalizedHostSlot,
                            StringComparison.Ordinal))
                    {
                        return entry;
                    }

                    if (string.IsNullOrEmpty(entry.hostSlotFilename) &&
                        (legacyMatch == null ||
                         entry.storedAtUnix > legacyMatch.storedAtUnix))
                    {
                        legacyMatch = entry;
                        legacyKey = pair.Key;
                    }
                }

                for (int i = 0; i < staleKeys.Count; i++)
                    _entries.Remove(staleKeys[i]);

                if (legacyMatch != null)
                {
                    _entries.Remove(legacyKey);
                    legacyMatch.hostSlotFilename = normalizedHostSlot;
                    legacyMatch.worldSeed = worldSeed;
                    _entries[BuildStorageKey(legacyMatch)] = legacyMatch;
                    SaveToDisk();
                    CoopMod.Logger.LogInfo(
                        $"[SaveHashCache] Migrated host {hostId} world {worldSeed} " +
                        $"to host slot '{normalizedHostSlot}'");
                }
                else if (staleKeys.Count > 0)
                {
                    SaveToDisk();
                }

                return legacyMatch;
            }
        }

        /// <summary>
        /// Store or update the cached local mirror for an exact host campaign.
        /// </summary>
        public static void Put(
            ulong hostId,
            string hostSlotFilename,
            int worldSeed,
            string slotFilename,
            string hash,
            string realTime)
        {
            string normalizedHostSlot = NormalizeHostSlot(hostSlotFilename);
            if (hostId == 0 || string.IsNullOrEmpty(slotFilename) ||
                string.IsNullOrEmpty(hash))
            {
                return;
            }

            EnsureLoaded();
            lock (_lock)
            {
                if (!EnsureStorageUnchanged()) return;
                var entry = new Entry
                {
                    hostId = hostId,
                    hostSlotFilename = normalizedHostSlot,
                    worldSeed = worldSeed,
                    slotFilename = slotFilename,
                    hash = hash,
                    realTime = realTime ?? string.Empty,
                    storedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };

                var replacedKeys = new List<string>();
                foreach (var pair in _entries)
                {
                    Entry existing = pair.Value;
                    if (existing.hostId == hostId &&
                        existing.worldSeed == worldSeed &&
                        string.Equals(
                            NormalizeHostSlot(existing.hostSlotFilename),
                            normalizedHostSlot,
                            StringComparison.Ordinal))
                    {
                        replacedKeys.Add(pair.Key);
                    }
                }
                for (int i = 0; i < replacedKeys.Count; i++)
                    _entries.Remove(replacedKeys[i]);

                _entries[BuildStorageKey(entry)] = entry;
                SaveToDisk();
            }
            CoopMod.Logger.LogInfo(
                $"[SaveHashCache] Stored local slot='{slotFilename}' for host " +
                $"{hostId}, host_slot='{normalizedHostSlot}', world={worldSeed}, " +
                $"hash={hash.Substring(0, Math.Min(12, hash.Length))}...");
        }

        /// <summary>
        /// Compute SHA256 hex digest over a byte buffer.
        /// </summary>
        public static string ComputeHash(byte[] data)
        {
            if (data == null || data.Length == 0) return string.Empty;
            using (var sha = SHA256.Create())
            {
                byte[] hashBytes = sha.ComputeHash(data);
                var sb = new StringBuilder(hashBytes.Length * 2);
                for (int i = 0; i < hashBytes.Length; i++)
                {
                    sb.Append(hashBytes[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        /// <summary>
        /// Compute SHA256 hex of a save slot's .dat file. Returns empty string on error.
        /// </summary>
        public static string ComputeSlotHash(string slotFilenameNoExt)
        {
            try
            {
                string dataPath = PlatformSpecific.GetSaveFolder() + slotFilenameNoExt + ".dat";
                if (!File.Exists(dataPath)) return string.Empty;
                byte[] bytes = File.ReadAllBytes(dataPath);
                return ComputeHash(bytes);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SaveHashCache] ComputeSlotHash('{slotFilenameNoExt}') failed: {ex.Message}");
                return string.Empty;
            }
        }

        public static int ComputeWorldSeed(byte[] saveData)
        {
            if (saveData == null || saveData.Length == 0)
                return -1;

            try
            {
                if (CampaignSaveManifestPatches.IsOnlineBoundary())
                {
                    if (NativeSaveIngressProfile.TryReadWorldSeed(
                            saveData, out int onlineWorldSeed, out string metadataError))
                        return onlineWorldSeed;
                    CoopMod.Logger.LogWarning(
                        "[SaveHashCache] Could not read bounded online world-seed metadata: " +
                        metadataError);
                    return -1;
                }

                // Preserve the existing offline metadata path. Online save bytes
                // use the content-only closed scanner above and never materialize
                // a native GameSave outside ReceivedSaveNativeReadCoordinator.
                GameSave save = GameSave.FromBinary(saveData);
                return save != null ? save.dungeon_seed : -1;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveHashCache] Could not read world seed: {ex.Message}");
                return -1;
            }
        }

        public static int ComputeSlotWorldSeed(string slotFilenameNoExt)
        {
            try
            {
                if (string.IsNullOrEmpty(slotFilenameNoExt))
                    return -1;
                string dataPath =
                    PlatformSpecific.GetSaveFolder() + slotFilenameNoExt + ".dat";
                return File.Exists(dataPath)
                    ? ComputeWorldSeed(File.ReadAllBytes(dataPath))
                    : -1;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveHashCache] ComputeSlotWorldSeed('{slotFilenameNoExt}') " +
                    $"failed: {ex.Message}");
                return -1;
            }
        }

        /// <summary>
        /// Parses the exact schema marker value. Only the reviewed schema numbers
        /// are accepted; a newer or malformed value blocks every rewrite so an
        /// older build never truncates a newer cache.
        /// </summary>
        private static bool TryParseSchema(string value, out int schema)
        {
            schema = 0;
            if (string.IsNullOrEmpty(value) || value.Length > 2) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '0' || value[i] > '9') return false;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out int parsed) || parsed < 1 || parsed > CurrentSchema)
                return false;
            if (!string.Equals(value, parsed.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            schema = parsed;
            return true;
        }

        private static bool TryReadCacheFile(string path, out bool exists,
            out byte[] bytes)
        {
            exists = false;
            bytes = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                using (var memory = new MemoryStream())
                {
                    exists = true;
                    stream.CopyTo(memory);
                    bytes = memory.ToArray();
                    return true;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException ||
                                       ex is DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool EnsureStorageUnchanged()
        {
            if (_writeBlocked)
            {
                CoopMod.Logger.LogWarning(
                    "[SaveHashCache] Refusing to rewrite a cache whose schema, " +
                    "path or contents are unsafe; the existing file is left untouched");
                return false;
            }
            if (!_loadedSnapshotCaptured || string.IsNullOrEmpty(_loadedCachePath))
            {
                BlockWrites("cache storage has no reliable loaded snapshot");
                return false;
            }

            string currentPath;
            try { currentPath = Path.GetFullPath(CachePath); }
            catch (Exception)
            {
                BlockWrites("cache path could not be resolved reliably");
                return false;
            }
            if (!string.Equals(currentPath, _loadedCachePath,
                    StringComparison.Ordinal))
            {
                BlockWrites("cache folder changed after the cache was loaded");
                return false;
            }
            if (!TryReadCacheFile(_loadedCachePath, out bool exists,
                    out byte[] currentBytes))
            {
                BlockWrites("cache could not be read reliably before a rewrite");
                return false;
            }
            if (exists != _loadedCacheExists ||
                (exists && !BytesEqual(currentBytes, _loadedCacheBytes)))
            {
                BlockWrites("cache file changed after it was loaded");
                return false;
            }
            return true;
        }

        /// <summary>
        /// The most recent self-recovery of the cache file, for diagnostics and tests.
        /// </summary>
        internal static string LastRecoveryNotice => _lastRecoveryNotice;

        /// <summary>
        /// The writer puts only comment lines before the schema marker and ends
        /// the marker line with a newline, so a file made of comment lines and then
        /// exactly the marker's name and '=' with nothing after it was cut by a
        /// crash inside the in-place rewrite. A repeated, late, wrong-valued or
        /// future marker is a different file and keeps blocking.
        /// </summary>
        private static bool IsTornSchemaMarkerTail(byte[] bytes)
        {
            if (bytes == null) return false;
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (Exception) { return false; }
            if (!text.EndsWith(SchemaHeaderPrefix, StringComparison.Ordinal)) return false;
            string leading = text.Substring(0, text.Length - SchemaHeaderPrefix.Length);
            if (leading.Length != 0 && leading[leading.Length - 1] != '\n') return false;
            foreach (string line in leading.Split('\n'))
            {
                string trimmed = line.TrimStart();
                if (trimmed.Length != 0 &&
                    (!trimmed.StartsWith("#", StringComparison.Ordinal) ||
                     trimmed.StartsWith(SchemaHeaderPrefix, StringComparison.Ordinal)))
                    return false;
            }
            return true;
        }

        private static bool TryQuarantineTornCache(string path, string reason)
        {
            try
            {
                string target = path + ".quarantined-" + reason + "-" +
                    DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                for (int attempt = 1; File.Exists(target) && attempt < 100; attempt++)
                    target = path + ".quarantined-" + reason + "-" +
                        DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) +
                        "-" + attempt.ToString(CultureInfo.InvariantCulture);
                if (File.Exists(target)) return false;
                File.Move(path, target);
                _lastRecoveryNotice = "[SaveHashCache] Recovered a torn cache file (" + reason +
                    "): moved it to '" + Path.GetFileName(target) + "' and started an empty cache";
                CoopMod.Logger.LogWarning(_lastRecoveryNotice);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[SaveHashCache] Could not move a torn cache file aside (" +
                    reason + "): " + ex.Message);
                return false;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        private static void BlockWrites(string reason)
        {
            _writeBlocked = true;
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            CoopMod.Logger.LogWarning(
                "[SaveHashCache] Refusing unsafe cache use and leaving the file " +
                "untouched: " + reason);
        }

        private static string NormalizeHostSlot(string hostSlotFilename)
        {
            string value = (hostSlotFilename ?? string.Empty).Trim();
            return value.Length <= 256 &&
                   value.IndexOfAny(new[] { '\t', '\r', '\n' }) < 0
                ? value
                : string.Empty;
        }

        private static string BuildStorageKey(Entry entry)
        {
            string hostSlot = NormalizeHostSlot(entry?.hostSlotFilename);
            string localSlot = entry?.slotFilename ?? string.Empty;
            return $"{entry?.hostId ?? 0UL}|{entry?.worldSeed ?? -1}|" +
                   $"{hostSlot}|{localSlot}";
        }
    }
}
