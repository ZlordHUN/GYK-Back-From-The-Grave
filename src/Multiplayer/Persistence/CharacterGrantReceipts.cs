using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One character's durable grant-delivery receipts, bound to its Steam ID.
    /// A receipt is the exactly-once fact: it outlives the session, the campaign
    /// head and any later disposition (consumed, sold or destroyed items), so a
    /// delivered grant is never re-issued to that character. Receipts are
    /// append-only and never migrate to another Steam ID.
    /// </summary>
    public sealed class CharacterGrantReceipts
    {
        private readonly List<GrantEntry> entries;
        private uint lastOrdinal;

        private CharacterGrantReceipts(ulong steamId, List<GrantEntry> canonical, uint lastOrdinal)
        {
            SteamId = steamId;
            entries = canonical;
            this.lastOrdinal = lastOrdinal;
        }

        public ulong SteamId { get; }
        public int Count => entries.Count;
        public uint LastOrdinal => lastOrdinal;

        public GrantEntry GetEntry(int index)
        {
            if (index < 0 || index >= entries.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return entries[index];
        }

        public static bool TryCreate(
            ulong steamId,
            out CharacterGrantReceipts receipts)
        {
            receipts = null;
            if (steamId == 0UL)
                return false;
            receipts = new CharacterGrantReceipts(steamId, new List<GrantEntry>(), 0u);
            return true;
        }

        /// <summary>
        /// Creates receipts bound to a character from entries already in canonical
        /// order: ascending unique identities, nonzero unique ordinals, within
        /// bounds. No entry is re-sorted or reassigned to another character.
        /// </summary>
        public static bool TryCreate(
            ulong steamId,
            IReadOnlyList<GrantEntry> sortedEntries,
            out CharacterGrantReceipts receipts,
            out GrantRecordFailure failure)
        {
            receipts = null;
            failure = GrantRecordFailure.InvalidSteamId;
            if (steamId == 0UL)
                return false;
            failure = GrantRecordFailure.InvalidContainer;
            if (sortedEntries == null)
                return false;
            if (sortedEntries.Count > GrantRecordLimits.MaxEntries)
            {
                failure = GrantRecordFailure.TooManyEntries;
                return false;
            }

            var canonical = new List<GrantEntry>(sortedEntries.Count);
            var ordinals = new HashSet<uint>();
            uint highest = 0u;
            for (int i = 0; i < sortedEntries.Count; i++)
            {
                GrantEntry entry = sortedEntries[i];
                if (!entry.Identity.IsValid)
                {
                    failure = GrantRecordFailure.InvalidIdentity;
                    return false;
                }
                if (entry.Ordinal == 0u || !ordinals.Add(entry.Ordinal))
                {
                    failure = GrantRecordFailure.InvalidOrdinal;
                    return false;
                }
                if (i > 0)
                {
                    int order = canonical[i - 1].Identity.CompareTo(entry.Identity);
                    if (order == 0)
                    {
                        failure = GrantRecordFailure.DuplicateGrant;
                        return false;
                    }
                    if (order > 0)
                    {
                        failure = GrantRecordFailure.NonCanonicalOrder;
                        return false;
                    }
                }
                canonical.Add(entry);
                highest = Math.Max(highest, entry.Ordinal);
            }

            receipts = new CharacterGrantReceipts(steamId, canonical, highest);
            failure = GrantRecordFailure.None;
            return true;
        }

        public bool Contains(GrantIdentity identity)
        {
            return IndexOf(identity) >= 0;
        }

        public bool TryGetOrdinal(GrantIdentity identity, out uint ordinal)
        {
            int index = IndexOf(identity);
            if (index < 0)
            {
                ordinal = 0u;
                return false;
            }
            ordinal = entries[index].Ordinal;
            return true;
        }

        /// <summary>
        /// Records one delivery. A duplicate identity is an existing receipt, not
        /// a new delivery, and reports <see cref="GrantRecordFailure.DuplicateGrant"/>
        /// so a caller cannot mistake it for a fresh commit.
        /// </summary>
        public bool TryAdd(
            GrantIdentity identity,
            uint ordinal,
            out GrantRecordFailure failure)
        {
            failure = GrantRecordFailure.InvalidContainer;
            if (!identity.IsValid)
            {
                failure = GrantRecordFailure.InvalidIdentity;
                return false;
            }
            if (ordinal == 0u || ordinal <= lastOrdinal)
            {
                failure = GrantRecordFailure.InvalidOrdinal;
                return false;
            }
            if (IndexOf(identity) >= 0)
            {
                failure = GrantRecordFailure.DuplicateGrant;
                return false;
            }
            if (entries.Count >= GrantRecordLimits.MaxEntries)
            {
                failure = GrantRecordFailure.TooManyEntries;
                return false;
            }

            InsertInOrder(new GrantEntry(identity, ordinal));
            lastOrdinal = ordinal;
            failure = GrantRecordFailure.None;
            return true;
        }

        /// <summary>Records one delivery with the next free receipt ordinal.</summary>
        public bool TryAddNext(
            GrantIdentity identity,
            out uint ordinal,
            out GrantRecordFailure failure)
        {
            ordinal = 0u;
            if (lastOrdinal == uint.MaxValue)
            {
                failure = GrantRecordFailure.InvalidOrdinal;
                return false;
            }
            ordinal = lastOrdinal + 1u;
            if (!TryAdd(identity, ordinal, out failure))
            {
                ordinal = 0u;
                return false;
            }
            return true;
        }

        private int IndexOf(GrantIdentity identity)
        {
            if (!identity.IsValid)
                return -1;
            int low = 0;
            int high = entries.Count - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                int order = entries[middle].Identity.CompareTo(identity);
                if (order == 0)
                    return middle;
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return -1;
        }

        private void InsertInOrder(GrantEntry entry)
        {
            int low = 0;
            int high = entries.Count;
            while (low < high)
            {
                int middle = low + ((high - low) / 2);
                if (entries[middle].Identity.CompareTo(entry.Identity) < 0)
                    low = middle + 1;
                else
                    high = middle;
            }
            entries.Insert(low, entry);
        }
    }
}
