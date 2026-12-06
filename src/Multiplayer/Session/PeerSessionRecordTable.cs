using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What <c>PeerSessionRecordTable.TryAdd</c> decided. Only <c>Added</c> and
    /// <c>ReplacedOlderIncarnation</c> mean the offered record is held when the
    /// call returns, and they are the only results reported with true.
    /// </summary>
    public enum PeerRecordAddResult : byte
    {
        /// <summary>No decision. Never returned; an unset result is a refusal.</summary>
        None = 0,

        /// <summary>The peer had no record and the offered one is now held.</summary>
        Added = 1,

        /// <summary>
        /// The same incarnation already has a record. The incumbent and its
        /// deadline are kept, so a repeated request cannot reset a live record.
        /// </summary>
        DuplicateSameIncarnation = 2,

        /// <summary>
        /// The peer's record belonged to an earlier incarnation. It was released
        /// with <c>AdmissionChanged</c>, the offered record took its place and
        /// is still in that place now that the earlier record's release callback
        /// has returned.
        /// </summary>
        ReplacedOlderIncarnation = 3,

        /// <summary>
        /// The offered key is older than the incumbent's, so it is a straggler
        /// from an admission that has already been replaced.
        /// </summary>
        RejectedStaleIncarnation = 4,

        /// <summary>
        /// The table is full of other peers' records. Nothing is evicted to make
        /// room: a live record is never the price of admitting another.
        /// </summary>
        RejectedCapacity = 5,

        /// <summary>
        /// The key is not fully minted, the record is missing, the deadline is
        /// not a number, or the record is already filed under another key.
        /// </summary>
        RejectedInvalid = 6,

        /// <summary>
        /// The offered record took the place of an earlier incarnation's, and
        /// was itself released before the call returned: the earlier record's
        /// release callback, or something that callback called, released the
        /// peer, swept the table or filed a still newer admission. The offered
        /// record was handed to the release callback once, like any released
        /// record, so its teardown has run. It is not held and must not be used.
        /// Whatever the peer holds afterwards was filed from inside that
        /// callback and reported to whoever filed it.
        /// </summary>
        ReleasedDuringReplacement = 7
    }

    /// <summary>Capacity and deadline constants shared by every record table.</summary>
    public static class PeerSessionRecordLimits
    {
        /// <summary>
        /// The defensive size the peer-keyed collections in this mod use. It is
        /// several times the largest lobby, because a table can briefly hold
        /// records of peers whose departure has not been processed yet.
        /// </summary>
        public const int DefaultMaxRecords = 16;

        /// <summary>
        /// Hard ceiling on a table's declared capacity. Every sweep and snapshot
        /// copies the table, which is only reasonable while it stays this small.
        /// </summary>
        public const int MaxSupportedRecords = 64;

        /// <summary>Deadline for a record that only an explicit release ends.</summary>
        public const double NeverExpires = double.PositiveInfinity;
    }

    /// <summary>One held record as <c>SnapshotOrdered</c> reports it.</summary>
    public readonly struct PeerSessionRecordEntry<TRecord>
        where TRecord : class
    {
        public PeerSessionRecordEntry(
            PeerSessionKey key,
            TRecord record,
            double expiresAt)
        {
            Key = key;
            Record = record;
            ExpiresAt = expiresAt;
        }

        public PeerSessionKey Key { get; }
        public TRecord Record { get; }
        public double ExpiresAt { get; }
    }

    /// <summary>
    /// A bounded store of peer-owned runtime records with named, exactly-once
    /// release.
    ///
    /// Dialogue, cutscene, pending-interaction and presentation state each used
    /// to be one global slot with its own ad hoc cleanup. That shape cannot hold
    /// two peers at once, lets a second peer's request overwrite the first, and
    /// leaves each feature to remember every way a peer can stop being present.
    /// This table is the shared replacement, and it fixes four things by
    /// construction:
    ///
    /// <list type="bullet">
    /// <item>A peer has at most one record per table, filed under the exact
    /// session and admission it was made for. A request from an older admission
    /// is refused, and <c>Release</c> with an older admission's key cannot touch
    /// the record of the peer that came back.</item>
    /// <item>A record leaves the table exactly once, with one named reason,
    /// whichever of the release entry points gets there first.</item>
    /// <item>Capacity is fixed by the owner and fails closed. Peer traffic can
    /// fill the table but never grow it and never push another peer's live
    /// record out.</item>
    /// <item>Iteration is in ascending Steam ID, so every machine walks the
    /// same peers in the same order.</item>
    /// </list>
    ///
    /// Every method finishes changing the table before the release callback
    /// runs. A callback that adds or releases records therefore sees the final
    /// state, and a callback that throws cannot leave a record half released.
    /// Callback faults are collected per record and reported together as one
    /// <c>AggregateException</c> once every record of the call was handed over.
    ///
    /// Only <c>Release</c> names an incarnation. <c>ReleasePeer</c>,
    /// <c>ReleaseStale</c>, <c>ReleaseExpired</c> and <c>ReleaseAll</c> take
    /// whatever is held when they run, and that includes a record a replacement
    /// stored a moment earlier while its predecessor is still being cleaned up.
    /// Cleanup of one admission's record that releases "the peer" therefore
    /// releases the successor too. The table cannot prevent that without
    /// hiding a held record from a release, so it reports it instead:
    /// <c>TryAdd</c> answers <c>ReleasedDuringReplacement</c> rather than
    /// claiming a record whose teardown has already run. A release without a
    /// named reason is a caller defect and throws before anything is asked or
    /// changed.
    ///
    /// The table is not an admission oracle. It keeps no tombstones, so it
    /// refuses a stale key only while a newer incarnation's record is present;
    /// callers validate the actor before adding, and owners that poll admission
    /// sweep with <c>ReleaseStale</c>. It has no clock and no thread of its own:
    /// the caller passes time, and all calls come from the thread that owns the
    /// session.
    /// </summary>
    public sealed class PeerSessionRecordTable<TRecord> : IPeerSessionRecords
        where TRecord : class
    {
        private sealed class Slot
        {
            public PeerSessionKey Key;
            public TRecord Record;
            public double ExpiresAt;
        }

        private const string CallbackFaultMessage =
            "One or more peer record release callbacks failed.";

        private readonly Dictionary<ulong, Slot> slots =
            new Dictionary<ulong, Slot>();
        private readonly Action<PeerSessionKey, TRecord, PeerRecordReleaseReason>
            onRelease;

        /// <param name="maxRecords">Fixed capacity, from one to
        /// <c>PeerSessionRecordLimits.MaxSupportedRecords</c>.</param>
        /// <param name="onRelease">Called once for every record that leaves the
        /// table, after the table has been updated. May be null for a table
        /// whose records need no teardown.</param>
        public PeerSessionRecordTable(
            int maxRecords,
            Action<PeerSessionKey, TRecord, PeerRecordReleaseReason> onRelease)
        {
            if (maxRecords < 1 ||
                maxRecords > PeerSessionRecordLimits.MaxSupportedRecords)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxRecords),
                    "A peer record table needs a capacity between one and the supported maximum.");
            }

            MaxRecords = maxRecords;
            this.onRelease = onRelease;
        }

        public int MaxRecords { get; }

        /// <summary>Number of held records, for diagnostics and tests.</summary>
        public int Count => slots.Count;

        /// <summary>
        /// Offer a record for one incarnation of one peer. True only when the
        /// offered record is held, in the place this call gave it, when the
        /// call returns; <paramref name="result"/> names the decision either
        /// way. <paramref name="expiresAt"/> is on the caller's clock and is
        /// only acted on by <c>ReleaseExpired</c>.
        ///
        /// Replacing an older incarnation releases its record with
        /// <c>AdmissionChanged</c>. The new record is stored first, so the table
        /// is final before the callback runs and a callback that throws cannot
        /// undo the replacement. That callback is also the one point at which
        /// other code runs between storing the record and reporting it, and it
        /// can release what was just stored. The answer is therefore decided
        /// after the callback, also when it throws: if the record is no longer
        /// in its place the result is <c>ReleasedDuringReplacement</c> and
        /// false, because a caller told "held" would run an interaction on a
        /// record whose teardown already ran and that no later release reaches.
        /// </summary>
        public bool TryAdd(
            PeerSessionKey key,
            TRecord record,
            double expiresAt,
            out PeerRecordAddResult result)
        {
            if (!key.IsValid || record == null || double.IsNaN(expiresAt))
            {
                result = PeerRecordAddResult.RejectedInvalid;
                return false;
            }

            bool occupied = slots.TryGetValue(key.SteamId, out Slot incumbent);
            if (occupied && incumbent.Key == key)
            {
                result = PeerRecordAddResult.DuplicateSameIncarnation;
                return false;
            }
            if (occupied && !key.IsNewerIncarnationOf(incumbent.Key))
            {
                result = PeerRecordAddResult.RejectedStaleIncarnation;
                return false;
            }
            if (IsAlreadyFiled(record))
            {
                // One record object, two owners: releasing either would tear
                // down state the other still relies on. That includes handing an
                // old incarnation's record on to the peer's next admission. The
                // same record under the same key was answered as a duplicate
                // above, so any holder found here is another key.
                result = PeerRecordAddResult.RejectedInvalid;
                return false;
            }
            if (!occupied && slots.Count >= MaxRecords)
            {
                result = PeerRecordAddResult.RejectedCapacity;
                return false;
            }

            var stored = new Slot
            {
                Key = key,
                Record = record,
                ExpiresAt = expiresAt
            };
            slots[key.SteamId] = stored;
            if (!occupied)
            {
                result = PeerRecordAddResult.Added;
                return true;
            }

            var replaced = new List<Slot>(1);
            replaced.Add(incumbent);
            bool stillHeld;
            try
            {
                Notify(replaced, PeerRecordReleaseReason.AdmissionChanged);
            }
            finally
            {
                // Identity, not key or record equality: the answer is about the
                // holding this call created. A record the callback released and
                // then filed again is a new holding, reported to whoever filed
                // it, and counting it here would report one holding twice.
                stillHeld = IsHeld(stored);
                result = stillHeld
                    ? PeerRecordAddResult.ReplacedOlderIncarnation
                    : PeerRecordAddResult.ReleasedDuringReplacement;
            }

            return stillHeld;
        }

        /// <summary>The record held for exactly this incarnation, if any.</summary>
        public bool TryGet(PeerSessionKey key, out TRecord record)
        {
            if (key.IsValid &&
                slots.TryGetValue(key.SteamId, out Slot slot) &&
                slot.Key == key)
            {
                record = slot.Record;
                return true;
            }

            record = null;
            return false;
        }

        /// <summary>
        /// Whatever record this peer has, with the incarnation it is filed
        /// under. For callers that know the peer but must still check which
        /// admission the record belongs to.
        /// </summary>
        public bool TryGetBySteamId(
            ulong steamId,
            out PeerSessionKey key,
            out TRecord record)
        {
            if (steamId != 0UL && slots.TryGetValue(steamId, out Slot slot))
            {
                key = slot.Key;
                record = slot.Record;
                return true;
            }

            key = default(PeerSessionKey);
            record = null;
            return false;
        }

        /// <summary>
        /// Move the deadline of a held record, for owners whose interaction
        /// stays alive while it makes progress. Only the exact incarnation may
        /// extend its own record.
        /// </summary>
        public bool TrySetExpiry(PeerSessionKey key, double expiresAt)
        {
            if (!key.IsValid || double.IsNaN(expiresAt))
                return false;
            if (!slots.TryGetValue(key.SteamId, out Slot slot) || slot.Key != key)
                return false;

            slot.ExpiresAt = expiresAt;
            return true;
        }

        /// <summary>
        /// Release the record of exactly this incarnation. True only for the
        /// call that removed it: a repeat, the default key and a key of another
        /// incarnation of the same peer release nothing. An unnamed reason
        /// throws.
        /// </summary>
        public bool Release(PeerSessionKey key, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (!key.IsValid)
                return false;
            if (!slots.TryGetValue(key.SteamId, out Slot slot) || slot.Key != key)
                return false;

            var victims = new List<Slot>(1);
            victims.Add(slot);
            return RemoveAndNotify(victims, reason) == 1;
        }

        /// <summary>
        /// Release whatever this peer holds, in any incarnation: the peer is
        /// gone, so which admission the record was made for no longer matters.
        /// The null peer holds nothing. An unnamed reason throws.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;
            if (!slots.TryGetValue(steamId, out Slot slot))
                return 0;

            var victims = new List<Slot>(1);
            victims.Add(slot);
            return RemoveAndNotify(victims, reason);
        }

        /// <summary>
        /// Release every record whose key the caller no longer recognises as a
        /// current admission. The predicate is asked about every record before
        /// anything is removed, so if it throws the sweep has released nothing
        /// and the exception reaches the caller as it was thrown.
        ///
        /// The predicate is other code running in the middle of the sweep, and
        /// it may release or file records itself. Only a record that is still
        /// the very holding it was asked about is released afterwards: one the
        /// predicate already released is not released twice, and one filed in
        /// its place while the sweep was asking is kept and not counted. A
        /// missing predicate and an unnamed reason throw, in that order, before
        /// the predicate is asked.
        /// </summary>
        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            List<Slot> ordered = OrderedSlots();
            var victims = new List<Slot>();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (!isCurrent(ordered[i].Key))
                    victims.Add(ordered[i]);
            }

            return RemoveAndNotify(victims, reason);
        }

        /// <summary>
        /// Release, with <c>TimedOut</c>, every record whose deadline has been
        /// reached: a record expiring at ten is still live just before ten and
        /// released at ten. A clock that is not a number expires nothing, and a
        /// record that never expires is not released by any clock value.
        /// </summary>
        public int ReleaseExpired(double now)
        {
            if (double.IsNaN(now))
                return 0;

            List<Slot> ordered = OrderedSlots();
            var victims = new List<Slot>();
            for (int i = 0; i < ordered.Count; i++)
            {
                double expiresAt = ordered[i].ExpiresAt;
                if (!double.IsPositiveInfinity(expiresAt) && expiresAt <= now)
                    victims.Add(ordered[i]);
            }

            return RemoveAndNotify(victims, PeerRecordReleaseReason.TimedOut);
        }

        /// <summary>
        /// Release every record, in ascending Steam ID. An unnamed reason
        /// throws.
        /// </summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            return RemoveAndNotify(OrderedSlots(), reason);
        }

        /// <summary>
        /// A copy of the held records in ascending Steam ID. The Steam ID is the
        /// one part of a key that is the same number on every machine, so two
        /// peers walking their own tables visit the same peers in the same
        /// order. The copy does not follow later changes.
        /// </summary>
        public IReadOnlyList<PeerSessionRecordEntry<TRecord>> SnapshotOrdered()
        {
            List<Slot> ordered = OrderedSlots();
            var entries = new PeerSessionRecordEntry<TRecord>[ordered.Count];
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = new PeerSessionRecordEntry<TRecord>(
                    ordered[i].Key,
                    ordered[i].Record,
                    ordered[i].ExpiresAt);
            }

            return entries;
        }

        private bool IsAlreadyFiled(TRecord record)
        {
            foreach (Slot slot in slots.Values)
            {
                if (object.ReferenceEquals(slot.Record, record))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True while this very holding is in the table. A slot object is one
        /// holding: created by one successful add and handed to the release
        /// callback once. Asking by identity instead of by key is what lets
        /// code that ran in between (a release callback, a stale predicate)
        /// release or replace a record without it being released twice.
        /// </summary>
        private bool IsHeld(Slot slot)
        {
            return slots.TryGetValue(slot.Key.SteamId, out Slot held) &&
                   object.ReferenceEquals(held, slot);
        }

        private List<Slot> OrderedSlots()
        {
            var steamIds = new ulong[slots.Count];
            slots.Keys.CopyTo(steamIds, 0);
            Array.Sort(steamIds);

            var ordered = new List<Slot>(steamIds.Length);
            for (int i = 0; i < steamIds.Length; i++)
                ordered.Add(slots[steamIds[i]]);
            return ordered;
        }

        /// <summary>
        /// Remove every victim that is still the held record, then hand them to
        /// the callback. Removal is complete before the first callback, which is
        /// what makes a release exactly-once under re-entrant calls: a callback
        /// that releases a sibling from the same batch finds it already gone.
        /// The count is of records actually removed, never of candidates.
        /// </summary>
        private int RemoveAndNotify(List<Slot> victims, PeerRecordReleaseReason reason)
        {
            var removed = new List<Slot>(victims.Count);
            for (int i = 0; i < victims.Count; i++)
            {
                Slot victim = victims[i];
                if (IsHeld(victim))
                {
                    slots.Remove(victim.Key.SteamId);
                    removed.Add(victim);
                }
            }

            Notify(removed, reason);
            return removed.Count;
        }

        private void Notify(List<Slot> released, PeerRecordReleaseReason reason)
        {
            if (onRelease == null)
                return;

            List<Exception> faults = null;
            for (int i = 0; i < released.Count; i++)
            {
                try
                {
                    onRelease(released[i].Key, released[i].Record, reason);
                }
                catch (Exception fault)
                {
                    // Keep going: the remaining records were already removed and
                    // their owner still has to be told exactly once.
                    if (faults == null)
                        faults = new List<Exception>();
                    faults.Add(fault);
                }
            }

            if (faults != null)
                throw new AggregateException(CallbackFaultMessage, faults);
        }
    }
}
