using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The ceiling every tombstone ledger's capacity must stay under.</summary>
    public static class TombstoneLedgerPolicy
    {
        /// <summary>
        /// The most records any ledger may be configured to keep. A ledger is
        /// sized by the lane that owns it; this only keeps a mistyped capacity
        /// from turning a bounded table into an unbounded one.
        /// </summary>
        public const int MaxCapacity = 65536;

        /// <summary>Whether a capacity is positive and under the ceiling.</summary>
        public static bool IsValidCapacity(int capacity)
        {
            return capacity >= 1 && capacity <= MaxCapacity;
        }
    }

    /// <summary>
    /// A bounded record of removals: which keys were removed, and at which
    /// revision.
    ///
    /// A snapshot that only lists what exists cannot say that something stopped
    /// existing. A receiver that missed the removal keeps the object, and a
    /// snapshot captured before the removal puts it back. A tombstone is the
    /// missing statement: "this key was removed at revision R". With it a
    /// receiver can refuse to recreate something an older capture still lists,
    /// and a sender can tell a receiver that holds revision R which removals
    /// happened after it.
    ///
    /// The ledger keeps one record per key, at the newest revision recorded for
    /// it, so a sender that removes the same key over and over occupies one slot
    /// and cannot push other keys out. When the table is full the record that
    /// was written longest ago is dropped to make room, and the ledger remembers
    /// the highest revision it has ever dropped. From then on it can no longer
    /// vouch for the removals after any revision below that mark, and
    /// <see cref="TryCopySince"/> says so instead of returning a partial list: a
    /// partial list of removals is indistinguishable from "nothing else was
    /// removed", which is exactly the divergence tombstones exist to prevent.
    ///
    /// No arithmetic is done on revisions, so the highest revision is an
    /// ordinary value and nothing wraps. The ledger is main-thread state that
    /// reads no clock, writes no log and calls nothing back; deciding whose
    /// removal may be recorded stays with the caller.
    /// </summary>
    public sealed class TombstoneLedger<TKey>
    {
        private struct Tombstone
        {
            public TKey Key;
            public ulong Revision;
        }

        private readonly int capacity;
        private readonly Dictionary<TKey, LinkedListNode<Tombstone>> byKey =
            new Dictionary<TKey, LinkedListNode<Tombstone>>();

        // In the order the records were last written, oldest first.
        private readonly LinkedList<Tombstone> oldestFirst = new LinkedList<Tombstone>();

        private bool hasTruncated;
        private ulong truncatedBeforeRevision;

        /// <summary>
        /// Create a ledger that keeps at most <paramref name="capacity"/> keys.
        /// A capacity outside <see cref="TombstoneLedgerPolicy"/>'s range is a
        /// programming error, not something to clamp quietly.
        /// </summary>
        public TombstoneLedger(int capacity)
        {
            if (!TombstoneLedgerPolicy.IsValidCapacity(capacity))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacity),
                    "Tombstone capacity must be positive and within the reviewed ceiling.");
            }

            this.capacity = capacity;
        }

        public int Capacity => capacity;

        /// <summary>Keys currently recorded.</summary>
        public int Count => byKey.Count;

        /// <summary>True once any record has been dropped to make room.</summary>
        public bool HasTruncated => hasTruncated;

        /// <summary>
        /// The highest revision of any record dropped so far. A reader that
        /// holds a revision below it cannot be given a complete list. Meaningful
        /// only while <see cref="HasTruncated"/> is true, because zero is a real
        /// revision.
        /// </summary>
        public ulong TruncatedBeforeRevision => truncatedBeforeRevision;

        /// <summary>
        /// Record that <paramref name="key"/> was removed at
        /// <paramref name="revision"/>. True when the ledger afterwards holds a
        /// removal of that key at that revision or a newer one.
        ///
        /// A key that is already recorded keeps its newest revision: an older or
        /// equal one changes nothing, and a newer one replaces the record and
        /// makes it the most recently written. Only a new key can push the
        /// oldest record out. Records need not arrive in revision order.
        /// </summary>
        public bool Record(TKey key, ulong revision)
        {
            if (key == null)
                return false;

            if (byKey.TryGetValue(key, out LinkedListNode<Tombstone> existing))
            {
                if (revision <= existing.Value.Revision)
                    return true;

                oldestFirst.Remove(existing);
                existing.Value = new Tombstone { Key = key, Revision = revision };
                oldestFirst.AddLast(existing);
                return true;
            }

            if (byKey.Count >= capacity)
            {
                LinkedListNode<Tombstone> oldest = oldestFirst.First;
                oldestFirst.RemoveFirst();
                byKey.Remove(oldest.Value.Key);
                if (!hasTruncated || oldest.Value.Revision > truncatedBeforeRevision)
                    truncatedBeforeRevision = oldest.Value.Revision;
                hasTruncated = true;
            }

            byKey[key] = oldestFirst.AddLast(new Tombstone { Key = key, Revision = revision });
            return true;
        }

        /// <summary>
        /// Whether the ledger holds a removal of <paramref name="key"/> whose
        /// newest recorded revision is at or before
        /// <paramref name="atOrBeforeRevision"/>.
        ///
        /// False means "no such record is held". It only means "not removed"
        /// while nothing has been dropped: after truncation a key's record may
        /// simply be gone. A key recorded more than once answers for its newest
        /// removal only.
        /// </summary>
        public bool IsTombstoned(TKey key, ulong atOrBeforeRevision)
        {
            return TryGetRevision(key, out ulong revision) && revision <= atOrBeforeRevision;
        }

        /// <summary>The newest revision at which the key is recorded as removed.</summary>
        public bool TryGetRevision(TKey key, out ulong revision)
        {
            if (key != null && byKey.TryGetValue(key, out LinkedListNode<Tombstone> existing))
            {
                revision = existing.Value.Revision;
                return true;
            }

            revision = 0UL;
            return false;
        }

        /// <summary>
        /// Copy every removal recorded after <paramref name="afterRevision"/>,
        /// for a reader that already holds everything up to and including that
        /// revision.
        ///
        /// False when a record in that range may have been dropped: the reader
        /// has to be brought up to date by a full baseline instead. The list is
        /// not touched then. On success the list is cleared and then holds
        /// exactly the range, in the order the records were last written.
        /// </summary>
        public bool TryCopySince(ulong afterRevision, List<KeyValuePair<TKey, ulong>> into)
        {
            if (into == null || (hasTruncated && afterRevision < truncatedBeforeRevision))
                return false;

            into.Clear();
            foreach (Tombstone tombstone in oldestFirst)
            {
                if (tombstone.Revision > afterRevision)
                    into.Add(new KeyValuePair<TKey, ulong>(tombstone.Key, tombstone.Revision));
            }

            return true;
        }

        /// <summary>
        /// Copy every record the ledger still holds, oldest first, whether or not it has dropped
        /// records. A full snapshot uses this: it carries what the host retains, and a reader that
        /// has no baseline of its own is given one in the same message. A reader that must know it
        /// has every removal after its revision uses <see cref="TryCopySince"/> instead.
        /// </summary>
        internal void CopyRetained(List<KeyValuePair<TKey, ulong>> into)
        {
            if (into == null)
                throw new ArgumentNullException(nameof(into));

            into.Clear();
            foreach (Tombstone tombstone in oldestFirst)
                into.Add(new KeyValuePair<TKey, ulong>(tombstone.Key, tombstone.Revision));
        }

        /// <summary>
        /// Restores saved records into an empty ledger. The list must be in ascending revision order, which is
        /// the eviction order, so the oldest record is evicted first after a restore too. Refuses, and changes
        /// nothing, when the ledger holds a record, a key repeats, the revisions are not ascending, the list is
        /// longer than the capacity or the truncation mark is set without a truncation.
        /// </summary>
        internal bool TryRestore(IReadOnlyList<KeyValuePair<TKey, ulong>> ascendingRevision,
            bool restoredTruncated, ulong restoredTruncatedBefore)
        {
            if (ascendingRevision == null || byKey.Count != 0 || hasTruncated ||
                ascendingRevision.Count > capacity) return false;
            if (!restoredTruncated && restoredTruncatedBefore != 0UL) return false;
            var seen = new HashSet<TKey>();
            bool first = true;
            ulong previous = 0UL;
            foreach (KeyValuePair<TKey, ulong> entry in ascendingRevision)
            {
                if (entry.Key == null || !seen.Add(entry.Key)) return false;
                if (!first && entry.Value < previous) return false;
                previous = entry.Value;
                first = false;
            }
            foreach (KeyValuePair<TKey, ulong> entry in ascendingRevision) Record(entry.Key, entry.Value);
            hasTruncated = restoredTruncated;
            truncatedBeforeRevision = restoredTruncatedBefore;
            return true;
        }

        /// <summary>
        /// Forget every record and the truncation mark. This is for a change of
        /// scope (a new session or world): afterwards the ledger vouches for a
        /// complete, empty history again, which is only true if every reader
        /// also starts from a new baseline.
        /// </summary>
        public void Clear()
        {
            byKey.Clear();
            oldestFirst.Clear();
            hasTruncated = false;
            truncatedBeforeRevision = 0UL;
        }
    }
}
