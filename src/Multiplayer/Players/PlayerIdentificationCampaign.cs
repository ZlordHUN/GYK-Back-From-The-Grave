using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum PlayerIdentificationCampaignFailure
    {
        None,
        InvalidEntry,
        DuplicateSteamId,
        DuplicateColor,
        DuplicateOrdinal,
        InvalidColorIndex,
        InvalidOrdinal,
        TooManyEntries,
        NonCanonicalOrder,
        InvalidChecksum,
        InvalidContainer,
        StorageFailure,
        InvalidRoster,
        InvalidClaim,
        RandomSourceFailure,
        WorldSeedMismatch,
        NotFound,
        Exhausted
    }

    internal readonly struct PlayerIdentificationCampaignEntry
    {
        public PlayerIdentificationCampaignEntry(
            ulong steamId,
            int colorIndex,
            uint lastSeenOrdinal)
        {
            SteamId = steamId;
            ColorIndex = colorIndex;
            LastSeenOrdinal = lastSeenOrdinal;
        }

        public ulong SteamId { get; }
        public int ColorIndex { get; }
        public uint LastSeenOrdinal { get; }
    }

    /// <summary>
    /// One campaign's Steam-ID-keyed identification assignments, including
    /// retained offline characters. The record is pure data: allocation touches
    /// only this state, never a profile, save or native object. Ordinals order
    /// retained characters so a full palette can release the least recently seen
    /// offline entry instead of failing an admitted player.
    /// </summary>
    internal sealed class PlayerIdentificationCampaignState
    {
        public const int MaxEntries = PlayerIdentificationPalette.Capacity;
        private const uint Magic = 0x44494B47u; // "GKID" little-endian
        private const byte Version = 1;
        private const uint ChecksumOffset = 2166136261u;
        private const uint ChecksumPrime = 16777619u;

        /// <summary>Magic, version, count, world seed, entries and one checksum word.</summary>
        public const int MaxEncodedBytes = 4 + 1 + 1 + 4 + MaxEntries * 13 + 4;

        private readonly List<PlayerIdentificationCampaignEntry> entries;
        private uint lastOrdinal;

        private PlayerIdentificationCampaignState(
            List<PlayerIdentificationCampaignEntry> canonical,
            uint lastOrdinal,
            int worldSeed)
        {
            entries = canonical;
            this.lastOrdinal = lastOrdinal;
            WorldSeed = worldSeed;
        }

        /// <summary>
        /// Stable world identity from the host save. It separates campaigns that
        /// happen to reuse one save-slot filename and is not a lineage guarantee.
        /// </summary>
        public int WorldSeed { get; }

        public int Count => entries.Count;

        public PlayerIdentificationCampaignEntry GetEntry(int index)
        {
            return entries[index];
        }

        public PlayerIdentificationCampaignEntry[] ToArray()
        {
            return entries.ToArray();
        }

        public static PlayerIdentificationCampaignState CreateEmpty(int worldSeed)
        {
            return new PlayerIdentificationCampaignState(
                new List<PlayerIdentificationCampaignEntry>(),
                0u,
                worldSeed);
        }

        /// <summary>
        /// Validates and canonicalizes caller-supplied entries (ascending Steam ID,
        /// unique IDs/indices/ordinals). Throwing or changing collections cannot
        /// leak into the state because the complete set is copied first.
        /// </summary>
        public static bool TryCreate(
            IEnumerable<PlayerIdentificationCampaignEntry> source,
            int worldSeed,
            out PlayerIdentificationCampaignState state,
            out PlayerIdentificationCampaignFailure failure)
        {
            state = null;
            if (!TryCopyAndValidate(source, out List<PlayerIdentificationCampaignEntry> canonical,
                    out uint highest, out failure))
            {
                return false;
            }

            state = new PlayerIdentificationCampaignState(canonical, highest, worldSeed);
            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        private static bool TryCopyAndValidate(
            IEnumerable<PlayerIdentificationCampaignEntry> source,
            out List<PlayerIdentificationCampaignEntry> canonical,
            out uint highestOrdinal,
            out PlayerIdentificationCampaignFailure failure)
        {
            canonical = new List<PlayerIdentificationCampaignEntry>();
            highestOrdinal = 0u;
            failure = PlayerIdentificationCampaignFailure.InvalidEntry;
            if (source == null)
                return false;

            var seenIds = new HashSet<ulong>();
            var seenColors = new HashSet<int>();
            var seenOrdinals = new HashSet<uint>();
            try
            {
                foreach (PlayerIdentificationCampaignEntry entry in source)
                {
                    if (canonical.Count >= MaxEntries)
                    {
                        failure = PlayerIdentificationCampaignFailure.TooManyEntries;
                        return false;
                    }
                    if (entry.SteamId == 0UL)
                        return false;
                    if (!PlayerIdentificationPalette.IsValidIndex(entry.ColorIndex))
                    {
                        failure = PlayerIdentificationCampaignFailure.InvalidColorIndex;
                        return false;
                    }
                    if (entry.LastSeenOrdinal == 0u)
                    {
                        failure = PlayerIdentificationCampaignFailure.InvalidOrdinal;
                        return false;
                    }
                    if (!seenIds.Add(entry.SteamId))
                    {
                        failure = PlayerIdentificationCampaignFailure.DuplicateSteamId;
                        return false;
                    }
                    if (!seenColors.Add(entry.ColorIndex))
                    {
                        failure = PlayerIdentificationCampaignFailure.DuplicateColor;
                        return false;
                    }
                    if (!seenOrdinals.Add(entry.LastSeenOrdinal))
                    {
                        failure = PlayerIdentificationCampaignFailure.DuplicateOrdinal;
                        return false;
                    }
                    if (entry.LastSeenOrdinal > highestOrdinal)
                        highestOrdinal = entry.LastSeenOrdinal;
                    canonical.Add(entry);
                }
            }
            catch (Exception)
            {
                // A throwing or mutating caller collection rejects the whole
                // candidate; no partial assignment is retained.
                canonical = new List<PlayerIdentificationCampaignEntry>();
                return false;
            }

            canonical.Sort(CompareBySteamId);
            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        private static int CompareBySteamId(
            PlayerIdentificationCampaignEntry left,
            PlayerIdentificationCampaignEntry right)
        {
            return left.SteamId.CompareTo(right.SteamId);
        }

        public bool TryGetIndex(ulong steamId, out int colorIndex)
        {
            colorIndex = -1;
            if (steamId == 0UL)
                return false;

            int position = Find(steamId);
            if (position < 0)
                return false;

            colorIndex = entries[position].ColorIndex;
            return true;
        }

        public bool TryGetEntry(
            ulong steamId,
            out PlayerIdentificationCampaignEntry entry)
        {
            int position = Find(steamId);
            if (position < 0)
            {
                entry = default(PlayerIdentificationCampaignEntry);
                return false;
            }

            entry = entries[position];
            return true;
        }

        /// <summary>
        /// Replaces one character's session-allocated colour with its arriving
        /// stored claim. Only a free colour is accepted; a conflicting claim keeps
        /// the current assignment. Campaign records for other characters are never
        /// touched, so a claim can never reassign somebody else's colour.
        /// </summary>
        public bool TryReplaceColor(
            ulong steamId,
            int colorIndex,
            out bool changed)
        {
            changed = false;
            if (steamId == 0UL ||
                !PlayerIdentificationPalette.IsValidIndex(colorIndex))
            {
                return false;
            }

            int position = Find(steamId);
            if (position < 0)
                return false;
            if (entries[position].ColorIndex == colorIndex)
                return true;

            for (int i = 0; i < entries.Count; i++)
            {
                if (i != position && entries[i].ColorIndex == colorIndex)
                    return false;
            }

            uint ordinal = NextOrdinal();
            if (ordinal == 0u)
                return false;

            PlayerIdentificationCampaignEntry entry = entries[position];
            entries[position] = new PlayerIdentificationCampaignEntry(
                entry.SteamId,
                colorIndex,
                ordinal);
            if (ordinal > lastOrdinal)
                lastOrdinal = ordinal;
            changed = true;
            return true;
        }

        private int Find(ulong steamId)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].SteamId == steamId)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Assigns or preserves one colour per admitted roster member. Campaign
        /// entries always win, an unused explicit claim is used next, and only then
        /// is a random free palette entry chosen. A full palette releases the least
        /// recently seen offline entry rather than failing an admitted player.
        /// A deferred roster is active for recency but receives no colour yet,
        /// which lets the host wait for a joining character's stored claim without
        /// rerolling it.
        /// </summary>
        public bool TryReconcile(
            IReadOnlyList<ulong> activeRoster,
            IReadOnlyList<ulong> deferredRoster,
            IReadOnlyDictionary<ulong, int> claims,
            Func<int, int> nextRandomIndex,
            out bool changed,
            out PlayerIdentificationCampaignFailure failure)
        {
            // Reconciliation can evict retained entries before allocating. Stage
            // the complete result so a bad random source or exhausted ordinal
            // cannot publish half a roster or lose somebody's persisted hue.
            var candidate = new PlayerIdentificationCampaignState(
                new List<PlayerIdentificationCampaignEntry>(entries), lastOrdinal, WorldSeed);
            candidate.lastActiveRoster = lastActiveRoster;
            changed = false;
            if (!candidate.TryReconcileCore(activeRoster, deferredRoster, claims,
                    nextRandomIndex, out bool candidateChanged, out failure))
                return false;
            entries.Clear();
            entries.AddRange(candidate.entries);
            lastOrdinal = candidate.lastOrdinal;
            lastActiveRoster = candidate.lastActiveRoster;
            changed = candidateChanged;
            return true;
        }

        private bool TryReconcileCore(
            IReadOnlyList<ulong> activeRoster,
            IReadOnlyList<ulong> deferredRoster,
            IReadOnlyDictionary<ulong, int> claims,
            Func<int, int> nextRandomIndex,
            out bool changed,
            out PlayerIdentificationCampaignFailure failure)
        {
            changed = false;
            if (!TryValidateRoster(activeRoster, out failure) ||
                !TryValidateRoster(deferredRoster, out failure, allowEmpty: true) ||
                !IsSubset(deferredRoster, activeRoster))
            {
                failure = PlayerIdentificationCampaignFailure.InvalidRoster;
                return false;
            }
            if (!TryValidateClaims(claims, out failure))
                return false;

            bool rosterChanged = !SameRoster(activeRoster);
            lastActiveRoster = CopyRoster(activeRoster);

            var used = new HashSet<int>();
            for (int i = 0; i < entries.Count; i++)
                used.Add(entries[i].ColorIndex);

            // 1. Existing campaign entries are authoritative for their character.
            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong steamId = activeRoster[i];
                int position = Find(steamId);
                if (position < 0)
                    continue;
                used.Add(entries[position].ColorIndex);
            }

            // 2. Explicit claims are honored only for a free colour and only for a
            //    character without a campaign entry. Roster order (ascending Steam
            //    ID) makes simultaneous conflicting claims deterministic.
            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong steamId = activeRoster[i];
                if (Find(steamId) >= 0 || Contains(deferredRoster, steamId))
                    continue;
                if (claims == null ||
                    !claims.TryGetValue(steamId, out int claimed) ||
                    !PlayerIdentificationPalette.IsValidIndex(claimed) ||
                    used.Contains(claimed))
                {
                    continue;
                }

                if (entries.Count >= MaxEntries)
                {
                    if (!TryEvictLeastRecentlySeenOffline(activeRoster, out int released))
                    {
                        failure = PlayerIdentificationCampaignFailure.Exhausted;
                        return false;
                    }
                    used.Remove(released);
                    changed = true;
                }
                if (!TryInsert(steamId, claimed, NextOrdinal(), out failure))
                    return false;
                used.Add(claimed);
                changed = true;
            }

            // 3. Every remaining admitted character receives a random free colour.
            //    Eviction is limited to offline retained entries.
            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong steamId = activeRoster[i];
                if (Find(steamId) >= 0 || Contains(deferredRoster, steamId))
                    continue;

                int freeIndex = -1;
                int freeCount = 0;
                for (int color = 0; color < PlayerIdentificationPalette.Capacity; color++)
                {
                    if (used.Contains(color))
                        continue;
                    freeCount++;
                    if (nextRandomIndex == null)
                    {
                        // A deterministic caller without a random source still
                        // needs a complete assignment; the lowest free entry is
                        // the canonical fallback.
                        if (freeIndex < 0)
                            freeIndex = color;
                        continue;
                    }
                }

                if (freeCount == 0)
                {
                    if (!TryEvictLeastRecentlySeenOffline(activeRoster, out int released))
                    {
                        failure = PlayerIdentificationCampaignFailure.Exhausted;
                        return false;
                    }
                    used.Remove(released);
                    changed = true;
                    freeCount = 1;
                }

                if (nextRandomIndex != null)
                {
                    int pick;
                    try { pick = nextRandomIndex(freeCount); }
                    catch (Exception)
                    {
                        failure = PlayerIdentificationCampaignFailure.RandomSourceFailure;
                        return false;
                    }
                    if (pick < 0 || pick >= freeCount)
                    {
                        failure = PlayerIdentificationCampaignFailure.RandomSourceFailure;
                        return false;
                    }
                    freeIndex = -1;
                    for (int color = 0; color < PlayerIdentificationPalette.Capacity; color++)
                    {
                        if (used.Contains(color))
                            continue;
                        if (pick-- == 0)
                        {
                            freeIndex = color;
                            break;
                        }
                    }
                }
                else if (freeIndex < 0)
                {
                    for (int color = 0; color < PlayerIdentificationPalette.Capacity; color++)
                    {
                        if (!used.Contains(color))
                        {
                            freeIndex = color;
                            break;
                        }
                    }
                }

                if (freeIndex < 0)
                {
                    failure = PlayerIdentificationCampaignFailure.Exhausted;
                    return false;
                }
                if (!TryInsert(steamId, freeIndex, NextOrdinal(), out failure))
                    return false;
                used.Add(freeIndex);
                changed = true;
            }

            // 4. Refresh recency only when the active set itself changed, so an
            //    unchanged roster never rewrites the record or rebroadcasts.
            if (rosterChanged)
                changed |= TouchRoster(activeRoster);

            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        private uint NextOrdinal()
        {
            if (lastOrdinal == uint.MaxValue)
                return 0u;
            return lastOrdinal + 1u;
        }

        private bool TryInsert(
            ulong steamId,
            int colorIndex,
            uint ordinal,
            out PlayerIdentificationCampaignFailure failure)
        {
            if (steamId == 0UL ||
                !PlayerIdentificationPalette.IsValidIndex(colorIndex))
            {
                failure = PlayerIdentificationCampaignFailure.InvalidEntry;
                return false;
            }
            if (ordinal == 0u)
            {
                failure = PlayerIdentificationCampaignFailure.Exhausted;
                return false;
            }
            if (entries.Count >= MaxEntries)
            {
                failure = PlayerIdentificationCampaignFailure.TooManyEntries;
                return false;
            }

            var entry = new PlayerIdentificationCampaignEntry(
                steamId,
                colorIndex,
                ordinal);
            int position = 0;
            while (position < entries.Count &&
                   entries[position].SteamId < steamId)
            {
                position++;
            }
            entries.Insert(position, entry);
            if (ordinal > lastOrdinal)
                lastOrdinal = ordinal;
            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        private bool TouchRoster(IReadOnlyList<ulong> activeRoster)
        {
            bool changed = false;
            for (int i = 0; i < activeRoster.Count; i++)
            {
                int position = Find(activeRoster[i]);
                if (position < 0)
                    continue;
                uint ordinal = NextOrdinal();
                if (ordinal == 0u)
                    continue;
                PlayerIdentificationCampaignEntry entry = entries[position];
                entries[position] = new PlayerIdentificationCampaignEntry(
                    entry.SteamId,
                    entry.ColorIndex,
                    ordinal);
                lastOrdinal = ordinal;
                changed = true;
            }
            return changed;
        }

        private bool TryEvictLeastRecentlySeenOffline(
            IReadOnlyList<ulong> activeRoster,
            out int releasedColor)
        {
            releasedColor = -1;
            int victim = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                if (Contains(activeRoster, entries[i].SteamId))
                    continue;
                if (victim < 0 ||
                    entries[i].LastSeenOrdinal < entries[victim].LastSeenOrdinal)
                {
                    victim = i;
                }
            }
            if (victim < 0)
                return false;

            releasedColor = entries[victim].ColorIndex;
            entries.RemoveAt(victim);
            return true;
        }

        private ulong[] lastActiveRoster = new ulong[0];

        private bool SameRoster(IReadOnlyList<ulong> activeRoster)
        {
            if (lastActiveRoster.Length != activeRoster.Count)
                return false;
            for (int i = 0; i < activeRoster.Count; i++)
            {
                if (lastActiveRoster[i] != activeRoster[i])
                    return false;
            }
            return true;
        }

        private static ulong[] CopyRoster(IReadOnlyList<ulong> activeRoster)
        {
            var copy = new ulong[activeRoster.Count];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = activeRoster[i];
            return copy;
        }

        private static bool Contains(IReadOnlyList<ulong> roster, ulong steamId)
        {
            for (int i = 0; i < roster.Count; i++)
            {
                if (roster[i] == steamId)
                    return true;
            }
            return false;
        }

        private static bool TryValidateRoster(
            IReadOnlyList<ulong> activeRoster,
            out PlayerIdentificationCampaignFailure failure,
            bool allowEmpty = true)
        {
            failure = PlayerIdentificationCampaignFailure.InvalidRoster;
            if (activeRoster == null || activeRoster.Count > MaxEntries)
                return false;
            if (!allowEmpty && activeRoster.Count == 0)
                return false;
            for (int i = 0; i < activeRoster.Count; i++)
            {
                if (activeRoster[i] == 0UL)
                    return false;
                if (i > 0 && activeRoster[i - 1] >= activeRoster[i])
                    return false;
            }
            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        private static bool IsSubset(
            IReadOnlyList<ulong> subset,
            IReadOnlyList<ulong> superset)
        {
            if (subset == null || superset == null)
                return subset == superset;
            for (int i = 0; i < subset.Count; i++)
            {
                if (!Contains(superset, subset[i]))
                    return false;
            }
            return true;
        }

        private static bool TryValidateClaims(
            IReadOnlyDictionary<ulong, int> claims,
            out PlayerIdentificationCampaignFailure failure)
        {
            failure = PlayerIdentificationCampaignFailure.None;
            if (claims == null)
                return true;

            try
            {
                foreach (KeyValuePair<ulong, int> claim in claims)
                {
                    if (claim.Key == 0UL ||
                        !PlayerIdentificationPalette.IsValidIndex(claim.Value))
                    {
                        failure = PlayerIdentificationCampaignFailure.InvalidClaim;
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                failure = PlayerIdentificationCampaignFailure.InvalidClaim;
                return false;
            }
            return true;
        }

        /// <summary>Canonical bounded record bytes.</summary>
        public bool TryEncode(
            out byte[] bytes,
            out PlayerIdentificationCampaignFailure failure)
        {
            bytes = null;
            if (entries.Count > MaxEntries)
            {
                failure = PlayerIdentificationCampaignFailure.TooManyEntries;
                return false;
            }

            var buffer = new byte[MaxEncodedBytes];
            int position = 0;
            WriteUInt32(buffer, ref position, Magic);
            buffer[position++] = Version;
            buffer[position++] = (byte)entries.Count;
            WriteUInt32(buffer, ref position, (uint)WorldSeed);
            for (int i = 0; i < entries.Count; i++)
            {
                PlayerIdentificationCampaignEntry entry = entries[i];
                WriteUInt64(buffer, ref position, entry.SteamId);
                buffer[position++] = (byte)entry.ColorIndex;
                WriteUInt32(buffer, ref position, entry.LastSeenOrdinal);
            }

            uint checksum = Checksum(buffer, position);
            WriteUInt32(buffer, ref position, checksum);

            var result = new byte[position];
            Buffer.BlockCopy(buffer, 0, result, 0, position);
            bytes = result;
            failure = PlayerIdentificationCampaignFailure.None;
            return true;
        }

        /// <summary>
        /// Strict canonical decode: exact length, magic/version, bounded count,
        /// ascending unique IDs, valid unique colours, unique nonzero ordinals and
        /// a matching checksum. No field is clamped or defaulted.
        /// </summary>
        public static bool TryDecode(
            byte[] bytes,
            out PlayerIdentificationCampaignState state,
            out PlayerIdentificationCampaignFailure failure)
        {
            state = null;
            failure = PlayerIdentificationCampaignFailure.InvalidContainer;
            if (bytes == null || bytes.Length < 14 ||
                bytes.Length > MaxEncodedBytes)
            {
                return false;
            }

            try
            {
                int position = 0;
                if (ReadUInt32(bytes, ref position) != Magic ||
                    position >= bytes.Length || bytes[position++] != Version)
                {
                    return false;
                }
                int count = bytes[position++];
                if (count > MaxEntries)
                    return false;
                int worldSeed = (int)ReadUInt32(bytes, ref position);
                int expectedLength = 4 + 1 + 1 + 4 + count * 13 + 4;
                if (bytes.Length != expectedLength)
                    return false;
                if (ReadUInt32(bytes, bytes.Length - 4) !=
                    Checksum(bytes, bytes.Length - 4))
                {
                    failure = PlayerIdentificationCampaignFailure.InvalidChecksum;
                    return false;
                }

                var decoded = new List<PlayerIdentificationCampaignEntry>(count);
                for (int i = 0; i < count; i++)
                {
                    ulong steamId = ReadUInt64(bytes, ref position);
                    int colorIndex = bytes[position++];
                    uint ordinal = ReadUInt32(bytes, ref position);
                    decoded.Add(new PlayerIdentificationCampaignEntry(
                        steamId,
                        colorIndex,
                        ordinal));
                }

                if (!TryCopyAndValidate(decoded, out List<PlayerIdentificationCampaignEntry> canonical,
                        out _, out failure))
                {
                    return false;
                }
                for (int i = 0; i < canonical.Count; i++)
                {
                    if (canonical[i].SteamId != decoded[i].SteamId)
                    {
                        failure = PlayerIdentificationCampaignFailure.NonCanonicalOrder;
                        return false;
                    }
                }

                uint highest = 0u;
                for (int i = 0; i < canonical.Count; i++)
                {
                    if (canonical[i].LastSeenOrdinal > highest)
                        highest = canonical[i].LastSeenOrdinal;
                }
                state = new PlayerIdentificationCampaignState(canonical, highest, worldSeed);
                failure = PlayerIdentificationCampaignFailure.None;
                return true;
            }
            catch (Exception)
            {
                state = null;
                failure = PlayerIdentificationCampaignFailure.InvalidContainer;
                return false;
            }
        }

        private static uint Checksum(byte[] bytes, int length)
        {
            uint hash = ChecksumOffset;
            for (int i = 0; i < length; i++)
            {
                hash ^= bytes[i];
                hash *= ChecksumPrime;
            }
            return hash;
        }

        private static void WriteUInt32(byte[] buffer, ref int position, uint value)
        {
            buffer[position++] = (byte)value;
            buffer[position++] = (byte)(value >> 8);
            buffer[position++] = (byte)(value >> 16);
            buffer[position++] = (byte)(value >> 24);
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            WriteUInt32(buffer, ref position, (uint)value);
            WriteUInt32(buffer, ref position, (uint)(value >> 32));
        }

        private static uint ReadUInt32(byte[] buffer, ref int position)
        {
            uint value = ReadUInt32(buffer, position);
            position += 4;
            return value;
        }

        private static uint ReadUInt32(byte[] buffer, int position)
        {
            if (position < 0 || position + 4 > buffer.Length)
                throw new InvalidDataException("record is truncated");
            return (uint)(buffer[position] |
                (buffer[position + 1] << 8) |
                (buffer[position + 2] << 16) |
                (buffer[position + 3] << 24));
        }

        private static ulong ReadUInt64(byte[] buffer, ref int position)
        {
            ulong low = ReadUInt32(buffer, ref position);
            ulong high = ReadUInt32(buffer, ref position);
            return low | (high << 32);
        }
    }

    /// <summary>
    /// Atomic local file boundary for one campaign identification record. A
    /// corrupt or unreadable artifact is never overwritten by this store; the
    /// caller keeps the session in memory and reports the preserved file. These
    /// checks are local hygiene, not protection against a hostile local writer.
    /// </summary>
    internal static class PlayerIdentificationCampaignStore
    {
        public const string Extension = ".coop_identity.dat";

        public static bool TryLoad(
            string path,
            int expectedWorldSeed,
            out PlayerIdentificationCampaignState state,
            out PlayerIdentificationCampaignFailure failure)
        {
            state = null;
            failure = PlayerIdentificationCampaignFailure.StorageFailure;
            if (string.IsNullOrEmpty(path))
                return false;

            try
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                {
                    failure = PlayerIdentificationCampaignFailure.NotFound;
                    return false;
                }
                if (file.Length < 14 ||
                    file.Length > PlayerIdentificationCampaignState.MaxEncodedBytes)
                {
                    failure = PlayerIdentificationCampaignFailure.InvalidContainer;
                    return false;
                }
                if ((file.Attributes & (FileAttributes.Directory |
                        FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    failure = PlayerIdentificationCampaignFailure.StorageFailure;
                    return false;
                }

                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length != (int)file.Length)
                {
                    failure = PlayerIdentificationCampaignFailure.StorageFailure;
                    return false;
                }
                if (!PlayerIdentificationCampaignState.TryDecode(
                        bytes, out state, out failure))
                {
                    state = null;
                    return false;
                }
                if (state.WorldSeed != expectedWorldSeed)
                {
                    // Another campaign reused this slot filename. Preserve its
                    // record; this session stays in memory only.
                    state = null;
                    failure = PlayerIdentificationCampaignFailure.WorldSeedMismatch;
                    return false;
                }

                failure = PlayerIdentificationCampaignFailure.None;
                return true;
            }
            catch (Exception)
            {
                state = null;
                failure = PlayerIdentificationCampaignFailure.StorageFailure;
                return false;
            }
        }

        public static bool TrySave(
            string path,
            PlayerIdentificationCampaignState state,
            out PlayerIdentificationCampaignFailure failure)
        {
            failure = PlayerIdentificationCampaignFailure.StorageFailure;
            if (string.IsNullOrEmpty(path) || state == null)
                return false;
            if (!state.TryEncode(out byte[] bytes, out failure))
                return false;

            // Recheck at the write boundary, not only when the session started:
            // a replaced/corrupt file must not be silently overwritten later.
            if (!TryLoad(path, state.WorldSeed, out _, out failure) &&
                failure != PlayerIdentificationCampaignFailure.NotFound)
                return false;

            string tempPath = path + ".new";
            string backupPath = path + ".backup";
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);

                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.SequentialScan))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tempPath, path, backupPath, true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        ReplaceWithBackupFallback(tempPath, path, backupPath);
                    }
                    catch (IOException)
                    {
                        ReplaceWithBackupFallback(tempPath, path, backupPath);
                    }
                }
                else
                {
                    File.Move(tempPath, path);
                }

                failure = PlayerIdentificationCampaignFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = PlayerIdentificationCampaignFailure.StorageFailure;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // A stale .new is harmless and is replaced on the next commit.
                }
            }
        }

        public static void Delete(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            TryDelete(path);
            TryDelete(path + ".new");
            TryDelete(path + ".backup");
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception)
            {
                // Deletion is best-effort; a remaining file is inert.
            }
        }

        private static void ReplaceWithBackupFallback(
            string tempPath,
            string path,
            string backupPath)
        {
            // Some platforms cannot replace atomically. Preserve the previous
            // record under the backup name before publishing the new bytes.
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(path, backupPath);
            try
            {
                File.Move(tempPath, path);
            }
            catch (Exception)
            {
                // Publish failed after the old record was preserved; restore it
                // rather than leaving the campaign without a readable record.
                if (!File.Exists(path) && File.Exists(backupPath))
                    File.Move(backupPath, path);
                throw;
            }
        }
    }
}
