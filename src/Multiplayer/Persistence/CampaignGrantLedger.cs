using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Campaign-scoped grant eligibility. The ledger records which catalogue
    /// grants the campaign has produced and therefore owes to every retained
    /// character. It never records delivery: a character's receipts are what stop
    /// a grant being re-issued, so a character joining a progressed campaign
    /// receives exactly the grants no receipt of its own already covers.
    /// </summary>
    public sealed class CampaignGrantLedger
    {
        private readonly List<GrantEntry> entries;
        private uint lastOrdinal;

        private CampaignGrantLedger(List<GrantEntry> canonical, uint lastOrdinal)
        {
            entries = canonical;
            this.lastOrdinal = lastOrdinal;
        }

        public int Count => entries.Count;
        public uint LastOrdinal => lastOrdinal;

        public GrantEntry GetEntry(int index)
        {
            if (index < 0 || index >= entries.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return entries[index];
        }

        public static CampaignGrantLedger CreateEmpty()
        {
            return new CampaignGrantLedger(new List<GrantEntry>(), 0u);
        }

        /// <summary>
        /// Creates a ledger from entries that are already in canonical order:
        /// ascending unique identities, nonzero unique ordinals, within bounds.
        /// The decoder uses this so no record is ever silently re-sorted.
        /// </summary>
        public static bool TryCreate(
            IReadOnlyList<GrantEntry> sortedEntries,
            out CampaignGrantLedger ledger,
            out GrantRecordFailure failure)
        {
            ledger = null;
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

            ledger = new CampaignGrantLedger(canonical, highest);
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

        /// <summary>Records one eligibility event. Identities are never removed.</summary>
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
            int index = IndexOf(identity);
            if (index >= 0)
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

        /// <summary>Records one eligibility event with the next free ordinal.</summary>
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
