using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's checks on a member's building intent, in the order they run. The
    /// first failing check is the refusal; a refusal reserves nothing and charges nothing.
    /// </summary>
    internal enum BuildingIntentRefusal : byte
    {
        None = 0,
        NotAdmitted = 1,
        UnknownRecipe = 2,
        ZoneMismatch = 3,
        FootprintBusy = 4,
        Exhausted = 5,
        Malformed = 6,
        Duplicate = 7
    }

    /// <summary>
    /// Fixed bounds and the one ordering rule for building intents (decision 75). The
    /// reservation time limit is the host's; the member's wait is its own.
    /// </summary>
    internal static class BuildingIntentRules
    {
        internal const int MaxFootprintCells = 64;
        internal const int MaxReservationsPerSender = 4;
        internal const int MaxReservations = 64;
        internal const int MaxPaymentRecords = 8;
        internal const double ReservationSeconds = 8.0;
        internal const float MemberWaitSeconds = 5f;
        internal const float PositionTolerance = 0.05f;

        /// <summary>
        /// The host's order: admitted actor, placeable recipe, the host's zone for the
        /// position equals the intent's zone, the footprint is free, and there is room.
        /// Build permission is not an input: no host-held unlock data exists for a builder.
        /// </summary>
        internal static BuildingIntentRefusal Evaluate(
            bool admitted, bool recipePlaceable, bool zoneMatches, bool footprintFree, bool hasRoom)
        {
            if (!admitted) return BuildingIntentRefusal.NotAdmitted;
            if (!recipePlaceable) return BuildingIntentRefusal.UnknownRecipe;
            if (!zoneMatches) return BuildingIntentRefusal.ZoneMismatch;
            if (!footprintFree) return BuildingIntentRefusal.FootprintBusy;
            if (!hasRoom) return BuildingIntentRefusal.Exhausted;
            return BuildingIntentRefusal.None;
        }

        /// <summary>
        /// Whether a placed object is the committed form of the reserved one. The native placement
        /// (BuildModeLogics.DoPlace) swaps a building for its "_place" object when that definition exists,
        /// in place, so a grave reserved as grave_empty is placed as grave_empty_place.
        /// </summary>
        internal static bool IsCommittedForm(string reservedObjId, string placedObjId) =>
            !string.IsNullOrEmpty(reservedObjId) && !string.IsNullOrEmpty(placedObjId) &&
            (string.Equals(reservedObjId, placedObjId, StringComparison.Ordinal) ||
             string.Equals(reservedObjId + RemovalRules.PlaceSuffix, placedObjId, StringComparison.Ordinal));

        internal static long CellKey(int x, int y) => ((long)x << 32) | (uint)y;

        internal static bool SamePosition(float ax, float ay, float az, float bx, float by, float bz) =>
            Math.Abs(ax - bx) <= PositionTolerance &&
            Math.Abs(ay - by) <= PositionTolerance &&
            Math.Abs(az - bz) <= PositionTolerance;
    }

    /// <summary>
    /// The host's bounded reservations for member building intents. A reservation
    /// holds the footprint from approval until the member's placement arrives, or until
    /// <see cref="BuildingIntentRules.ReservationSeconds"/> pass. A placed object keeps
    /// its footprint only while the host still holds that object; once the object is gone
    /// the cells are free again. A peer who leaves loses its unplaced reservations.
    /// </summary>
    internal sealed class SpawnSyncBuildingIntentLedger
    {
        private sealed class Entry
        {
            internal ulong Sender;
            internal long OpId;
            internal string ObjId;
            internal float X, Y, Z;
            internal List<long> Cells;
            internal double ExpiresAt;
            internal bool Placed;
            internal long CanonicalId;
        }

        private readonly Dictionary<ulong, Dictionary<long, Entry>> bySender =
            new Dictionary<ulong, Dictionary<long, Entry>>();
        private readonly Dictionary<long, Entry> cellOwner = new Dictionary<long, Entry>();
        private int count;
        private readonly List<KeyValuePair<ulong, long>> releasedUnplaced = new List<KeyValuePair<ulong, long>>();

        internal int Count => count;

        internal int CountFor(ulong sender) =>
            bySender.TryGetValue(sender, out Dictionary<long, Entry> entries) ? entries.Count : 0;

        internal int UnplacedCount
        {
            get
            {
                int total = 0;
                foreach (Dictionary<long, Entry> entries in bySender.Values)
                    foreach (Entry entry in entries.Values)
                        if (!entry.Placed) total++;
                return total;
            }
        }

        internal bool IsReserved(ulong sender, long opId, double now)
        {
            Sweep(now, id => true);
            return TryGetEntry(sender, opId, out Entry entry) && !entry.Placed;
        }

        internal bool IsPlaced(ulong sender, long opId) =>
            TryGetEntry(sender, opId, out Entry entry) && entry.Placed;

        /// <summary>
        /// Runs the host's checks and reserves the footprint on success. A repeated intent
        /// for a live reservation answers <see cref="BuildingIntentRefusal.Duplicate"/>.
        /// </summary>
        internal BuildingIntentRefusal Reserve(
            ulong sender, long opId, string objId, float x, float y, float z,
            IList<long> cells, double now, Func<long, bool> canonicalAlive,
            bool admitted, bool recipePlaceable, bool zoneMatches)
        {
            Sweep(now, canonicalAlive);
            if (cells == null || cells.Count == 0 || cells.Count > BuildingIntentRules.MaxFootprintCells ||
                string.IsNullOrEmpty(objId))
                return BuildingIntentRefusal.Malformed;
            if (TryGetEntry(sender, opId, out _)) return BuildingIntentRefusal.Duplicate;

            bool free = true;
            for (int i = 0; i < cells.Count && free; i++)
            {
                if (cellOwner.TryGetValue(cells[i], out Entry owner) &&
                    (!owner.Placed || canonicalAlive(owner.CanonicalId)))
                    free = false;
            }
            bool room = CountFor(sender) < BuildingIntentRules.MaxReservationsPerSender &&
                        UnplacedCount < BuildingIntentRules.MaxReservations;

            BuildingIntentRefusal verdict = BuildingIntentRules.Evaluate(
                admitted, recipePlaceable, zoneMatches, free, room);
            if (verdict != BuildingIntentRefusal.None) return verdict;

            var entry = new Entry
            {
                Sender = sender,
                OpId = opId,
                ObjId = objId,
                X = x,
                Y = y,
                Z = z,
                Cells = new List<long>(cells),
                ExpiresAt = now + BuildingIntentRules.ReservationSeconds
            };
            if (!bySender.TryGetValue(sender, out Dictionary<long, Entry> entries))
            {
                entries = new Dictionary<long, Entry>();
                bySender[sender] = entries;
            }
            entries[opId] = entry;
            count++;
            foreach (long cell in entry.Cells) cellOwner[cell] = entry;
            return BuildingIntentRefusal.None;
        }

        /// <summary>
        /// The member's placement must match its reservation exactly: the same object (or its
        /// native "_place" form), the same position, and still inside the reservation time limit.
        /// </summary>
        internal bool TakeForPlacement(
            ulong sender, long opId, string objId, float x, float y, float z,
            double now, Func<long, bool> canonicalAlive)
        {
            Sweep(now, canonicalAlive);
            if (!TryGetEntry(sender, opId, out Entry entry) || entry.Placed) return false;
            return BuildingIntentRules.IsCommittedForm(entry.ObjId, objId) &&
                   BuildingIntentRules.SamePosition(entry.X, entry.Y, entry.Z, x, y, z);
        }

        internal bool MarkPlaced(ulong sender, long opId, long canonicalId)
        {
            if (canonicalId <= 0L || !TryGetEntry(sender, opId, out Entry entry) || entry.Placed)
                return false;
            entry.Placed = true;
            entry.CanonicalId = canonicalId;
            entry.ExpiresAt = double.PositiveInfinity;
            return true;
        }

        /// <summary>Releases an unplaced reservation (a decline, a refusal, or a failed create).</summary>
        internal bool Release(ulong sender, long opId)
        {
            if (!TryGetEntry(sender, opId, out Entry entry) || entry.Placed) return false;
            Remove(entry);
            releasedUnplaced.Add(new KeyValuePair<ulong, long>(sender, opId));
            return true;
        }

        /// <summary>
        /// Takes the unplaced reservations released since the last take (a release, a peer who left, an expiry), so the
        /// host can record each one as released before it forgets the reservation's payment state.
        /// </summary>
        internal void TakeReleasedUnplaced(List<KeyValuePair<ulong, long>> into)
        {
            into.AddRange(releasedUnplaced);
            releasedUnplaced.Clear();
        }

        /// <summary>A peer who leaves loses its unplaced reservations; its placed objects stay.</summary>
        internal int ReleaseSender(ulong sender)
        {
            if (!bySender.TryGetValue(sender, out Dictionary<long, Entry> entries)) return 0;
            var unplaced = new List<Entry>();
            foreach (Entry entry in entries.Values)
                if (!entry.Placed) unplaced.Add(entry);
            foreach (Entry entry in unplaced)
            {
                Remove(entry);
                releasedUnplaced.Add(new KeyValuePair<ulong, long>(sender, entry.OpId));
            }
            return unplaced.Count;
        }

        internal void Clear()
        {
            bySender.Clear();
            cellOwner.Clear();
            releasedUnplaced.Clear();
            count = 0;
        }

        private void Sweep(double now, Func<long, bool> canonicalAlive)
        {
            var expired = new List<Entry>();
            foreach (Dictionary<long, Entry> entries in bySender.Values)
                foreach (Entry entry in entries.Values)
                {
                    if (!entry.Placed && now > entry.ExpiresAt) expired.Add(entry);
                    else if (entry.Placed && !canonicalAlive(entry.CanonicalId)) expired.Add(entry);
                }
            foreach (Entry entry in expired)
            {
                if (!entry.Placed) releasedUnplaced.Add(new KeyValuePair<ulong, long>(entry.Sender, entry.OpId));
                Remove(entry);
            }
        }

        private bool TryGetEntry(ulong sender, long opId, out Entry entry)
        {
            entry = null;
            return bySender.TryGetValue(sender, out Dictionary<long, Entry> entries) &&
                   entries.TryGetValue(opId, out entry);
        }

        private void Remove(Entry entry)
        {
            if (!bySender.TryGetValue(entry.Sender, out Dictionary<long, Entry> entries) ||
                !entries.Remove(entry.OpId))
                return;
            if (entries.Count == 0) bySender.Remove(entry.Sender);
            count--;
            foreach (long cell in entry.Cells)
                if (cellOwner.TryGetValue(cell, out Entry owner) && ReferenceEquals(owner, entry))
                    cellOwner.Remove(cell);
        }
    }

    /// <summary>
    /// The member's record of building costs it has taken for an approved placement
    /// (decision 75). A record stays until the host's canonical answer acknowledges it
    /// or the host's terminal refusal refunds it. Each record refunds at most once, and
    /// an acknowledgement after a refund changes nothing.
    /// </summary>
    internal sealed class SpawnSyncBuildingPayments
    {
        internal sealed class Payment
        {
            internal long OpId;
            internal List<KeyValuePair<string, int>> Items;
            internal bool Refunded;
            internal bool Acknowledged;
        }

        private readonly Dictionary<long, Payment> records = new Dictionary<long, Payment>();
        private readonly Queue<long> order = new Queue<long>();

        internal int Count => records.Count;

        internal void Clear()
        {
            records.Clear();
            order.Clear();
        }

        /// <summary>True while a paid placement awaits the host's answer.</summary>
        internal bool HasUnresolved()
        {
            foreach (Payment payment in records.Values)
                if (!payment.Refunded && !payment.Acknowledged) return true;
            return false;
        }

        /// <summary>True when a payment can be recorded now: a free slot, or a settled record to evict.</summary>
        internal bool HasRoomForPayment()
        {
            if (records.Count < BuildingIntentRules.MaxPaymentRecords) return true;
            foreach (Payment payment in records.Values)
                if (payment.Refunded || payment.Acknowledged) return true;
            return false;
        }

        /// <summary>
        /// Records the cost taken for an operation. Returns false when every slot still
        /// holds an unresolved record, so the caller must not take the cost.
        /// </summary>
        internal bool RecordPaid(long opId, IList<KeyValuePair<string, int>> items)
        {
            if (opId <= 0L || items == null || records.ContainsKey(opId)) return false;
            if (records.Count >= BuildingIntentRules.MaxPaymentRecords && !EvictResolved()) return false;
            records[opId] = new Payment { OpId = opId, Items = new List<KeyValuePair<string, int>>(items) };
            order.Enqueue(opId);
            return true;
        }

        /// <summary>The host's canonical answer for the operation: the record is settled, nothing refunds.</summary>
        internal bool Acknowledge(long opId)
        {
            if (!records.TryGetValue(opId, out Payment payment) || payment.Refunded) return false;
            payment.Acknowledged = true;
            return true;
        }

        /// <summary>The host's refusal: the recorded cost is returned once and never again.</summary>
        internal bool TryRefund(long opId, out List<KeyValuePair<string, int>> items)
        {
            items = null;
            if (!records.TryGetValue(opId, out Payment payment) || payment.Refunded || payment.Acknowledged)
                return false;
            payment.Refunded = true;
            items = payment.Items;
            return true;
        }

        private bool EvictResolved()
        {
            int turns = order.Count;
            for (int i = 0; i < turns; i++)
            {
                long oldest = order.Dequeue();
                if (records.TryGetValue(oldest, out Payment payment) && (payment.Refunded || payment.Acknowledged))
                {
                    records.Remove(oldest);
                    return true;
                }
                order.Enqueue(oldest);
            }
            return false;
        }
    }
}
