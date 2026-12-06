using System;
using System.Collections.Generic;
using System.Globalization;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Token buckets for the metered opcodes, one per sender and opcode, held in
    /// a table of fixed capacity.
    ///
    /// A bucket starts full, loses one token per packet and regains tokens with
    /// real elapsed time up to its burst, so a sender can be briefly busy but
    /// cannot sustain more than the declared rate. Three properties matter more
    /// than the arithmetic:
    ///
    /// <list type="bullet">
    /// <item>The table never grows from peer input. Unmetered and undispatched
    /// opcodes, invalid budgets and the null sender never create an entry, and a
    /// new key that does not fit is refused instead of making room.</item>
    /// <item>Making room is lossless. The only entry that may be evicted is one
    /// that has been idle long enough to be full again; forgetting it changes
    /// no decision, because its sender would get the same full bucket back (only
    /// its open one-second demand window starts again). A sender that rotates
    /// identities therefore cannot push a drained bucket out to collect a fresh
    /// burst.</item>
    /// <item>Time is the caller's. Nothing here reads a clock; an unusable or
    /// backwards reading counts as no time passed, so one faulty reading can
    /// make the limiter stricter but never hands out more than one burst. A
    /// backwards reading becomes the new anchor, so a clock that keeps
    /// oscillating can earn the same seconds again over many readings.</item>
    /// </list>
    ///
    /// Not synchronized: it is owned by the receive funnel and used from the one
    /// thread that drains packets.
    /// </summary>
    public sealed class OperationRateLimiter
    {
        /// <summary>
        /// Room for every metered opcode of every remote member of a full lobby
        /// several times over, so admitted members alone cannot fill it. One table
        /// reserves nothing for anyone: enough senders that keep their buckets in
        /// debt can fill it, and a sender whose bucket is not in it is then refused
        /// room until a bucket would be full again. The receive funnel therefore
        /// keeps lobby members and senders outside the lobby in separate tables
        /// (<see cref="OperationRateTables"/>). Three remote members times the
        /// metered opcodes (33 since the S13j lanes) is 99 buckets; 416 keeps four times that (396), rounded up to a multiple of 32.
        /// </summary>
        public const int DefaultCapacity = 416;

        private readonly struct BucketKey : IEquatable<BucketKey>
        {
            public BucketKey(ulong senderSteamId, byte opcode)
            {
                SenderSteamId = senderSteamId;
                Opcode = opcode;
            }

            public ulong SenderSteamId { get; }
            public byte Opcode { get; }

            public bool Equals(BucketKey other)
            {
                return SenderSteamId == other.SenderSteamId &&
                    Opcode == other.Opcode;
            }

            public override bool Equals(object obj)
            {
                return obj is BucketKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (SenderSteamId.GetHashCode() * 397) ^ Opcode;
                }
            }

            /// <summary>A total order, so the evicted entry does not depend on table layout.</summary>
            public bool Precedes(BucketKey other)
            {
                if (SenderSteamId != other.SenderSteamId)
                    return SenderSteamId < other.SenderSteamId;
                return Opcode < other.Opcode;
            }
        }

        private sealed class Bucket
        {
            public double Tokens;
            // Not-a-number until the first usable clock reading anchors it.
            public double LastAt;
            public int Burst;
            public double RefillPerSecond;
            // The sender's current one-second demand window, for the demand
            // report: anchored at the first usable clock reading, not-a-number
            // until then.
            public double WindowStart = double.NaN;
            public int WindowCount;
        }

        // What the metered opcodes cost this session, for measuring headroom:
        // packets charged, packets over budget, the deepest any sender's bucket
        // went and the most packets one sender sent within one second. Indexed by
        // the opcode byte, so peer input never grows it. A forgotten sender's
        // share stays; a session boundary clears it.
        private struct OpcodeDemand
        {
            public long Charged;
            public long OverBudget;
            public double PeakDepth;
            public int PeakPerSecond;
            // The budget of the charge that set the peak depth, which the depth
            // is measured against.
            public int Burst;
            public double RefillPerSecond;
        }

        private readonly int capacity;
        private readonly Dictionary<BucketKey, Bucket> buckets;
        private readonly OpcodeDemand[] demand = new OpcodeDemand[256];
        private bool demandRecorded;
        private long enforcedDrops;
        private long observedOverruns;
        private long capacityRefusals;

        public OperationRateLimiter()
            : this(DefaultCapacity)
        {
        }

        public OperationRateLimiter(int capacity)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacity),
                    "The bucket table needs room for at least one entry.");
            }
            this.capacity = capacity;
            buckets = new Dictionary<BucketKey, Bucket>(capacity);
        }

        public int Capacity => capacity;

        /// <summary>Buckets currently held. Never larger than <see cref="Capacity"/>.</summary>
        public int Count => buckets.Count;

        /// <summary>Packets <see cref="TryAdmit"/> refused under an enforced budget.</summary>
        public long EnforcedDrops => enforcedDrops;

        /// <summary>Packets <see cref="TryAdmit"/> let through over an observed budget.</summary>
        public long ObservedOverruns => observedOverruns;

        /// <summary>
        /// New keys refused because the table was full of buckets still in debt,
        /// in both modes. Not counted as drops or overruns: the sender exceeded
        /// nothing.
        /// </summary>
        public long CapacityRefusals => capacityRefusals;

        /// <summary>True once a drop, an observed overrun or a refusal for room has been counted since the last clear.</summary>
        public bool HasEvents => enforcedDrops != 0 || observedOverruns != 0 || capacityRefusals != 0;

        /// <summary>True once a metered packet has been charged since the last clear.</summary>
        public bool HasDemand => demandRecorded;

        /// <summary>
        /// The table's fill and counters in one culture-invariant line, for the
        /// report at a session boundary.
        /// </summary>
        public string DescribeCounters()
        {
            return "buckets=" + buckets.Count.ToString(CultureInfo.InvariantCulture) +
                "/" + capacity.ToString(CultureInfo.InvariantCulture) +
                " enforced_drops=" + enforcedDrops.ToString(CultureInfo.InvariantCulture) +
                " observed_overruns=" + observedOverruns.ToString(CultureInfo.InvariantCulture) +
                " room_refusals=" + capacityRefusals.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// What each metered opcode cost since the last clear, in opcode order and
        /// one culture-invariant line, for the report at a session boundary: the
        /// packets charged, those over budget, the deepest any sender's bucket
        /// went against the burst it was charged under, and the most packets
        /// received from one sender within one second against that refill rate.
        /// "none" when nothing was charged. Only charged packets count: an
        /// unmetered, undispatched or invalid one, and a new key refused for room,
        /// cost nothing.
        /// </summary>
        public string DescribeDemand()
        {
            if (!demandRecorded)
                return "none";

            var parts = new List<string>();
            for (int op = 0; op < demand.Length; op++)
            {
                OpcodeDemand entry = demand[op];
                if (entry.Charged == 0)
                    continue;
                parts.Add(((Op)op).ToString() +
                    " charged=" + entry.Charged.ToString(CultureInfo.InvariantCulture) +
                    " over=" + entry.OverBudget.ToString(CultureInfo.InvariantCulture) +
                    " depth=" + entry.PeakDepth.ToString("0.#", CultureInfo.InvariantCulture) +
                    "/" + entry.Burst.ToString(CultureInfo.InvariantCulture) +
                    " per_s=" + entry.PeakPerSecond.ToString(CultureInfo.InvariantCulture) +
                    " refill=" + entry.RefillPerSecond.ToString("0.###", CultureInfo.InvariantCulture) + "/s");
            }
            return string.Join(", ", parts);
        }

        /// <summary>
        /// The whole funnel decision for one binary packet: look the opcode up in
        /// the reviewed table, charge the sender, and say whether the packet may
        /// go on to its handler. The caller only has to report an overrun through
        /// its bounded log throttle; keeping the lookup, the charge and the mode
        /// rule in one tested call is what stops the funnel from re-deriving them.
        ///
        /// False for an enforced overrun, an enforced refusal for room and a value
        /// that is not dispatched; true for an observed overrun or refusal for
        /// room, which is counted but must still reach its handler. An overrun is
        /// counted as a drop or an observed overrun; a refusal for room only as a
        /// capacity refusal.
        /// </summary>
        public bool TryAdmit(
            ulong senderSteamId,
            Op op,
            double now,
            out OperationRateBudget budget,
            out OperationRateDecision decision)
        {
            OperationRatePolicy.TryGetBudget(op, out budget);
            decision = TryConsume(senderSteamId, op, budget, now);
            if (OperationRatePolicy.IsOverBudget(budget.Mode, decision))
            {
                if (budget.Mode == OperationRateMode.Enforce)
                    Increment(ref enforcedDrops);
                else
                    Increment(ref observedOverruns);
            }
            return OperationRatePolicy.IsDispatchAllowed(budget.Mode, decision);
        }

        /// <summary>
        /// Charges one packet against the sender's bucket for this opcode.
        ///
        /// An unmetered budget is always allowed and touches nothing. Anything the
        /// limiter cannot judge is refused without creating an entry: a budget
        /// with no mode, an out-of-range budget, and the null sender, which is not
        /// an authenticated peer and must not be given an allowance of its own.
        /// A new key that does not fit is refused as <see cref="OperationRateDecision.NoRoom"/>.
        /// A refused packet costs nothing, so a sender in debt recovers at the
        /// declared rate no matter how hard it keeps sending.
        /// </summary>
        public OperationRateDecision TryConsume(
            ulong senderSteamId,
            Op op,
            OperationRateBudget budget,
            double now)
        {
            if (budget.Mode == OperationRateMode.Unmetered)
                return OperationRateDecision.Allowed;
            if (!budget.IsMetered || !budget.IsValid || senderSteamId == 0UL)
                return OperationRateDecision.Limited;

            bool clockUsable = !double.IsNaN(now) && !double.IsInfinity(now);
            var key = new BucketKey(senderSteamId, (byte)op);
            if (buckets.TryGetValue(key, out Bucket bucket))
            {
                bucket.Burst = budget.Burst;
                bucket.RefillPerSecond = budget.RefillPerSecond;
                Refill(bucket, now, clockUsable);
            }
            else
            {
                if (buckets.Count >= capacity && !TryEvictRefilled(now, clockUsable))
                {
                    Increment(ref capacityRefusals);
                    return OperationRateDecision.NoRoom;
                }

                bucket = new Bucket
                {
                    Tokens = budget.Burst,
                    LastAt = clockUsable ? now : double.NaN,
                    Burst = budget.Burst,
                    RefillPerSecond = budget.RefillPerSecond
                };
                buckets.Add(key, bucket);
            }

            // A value that is not a number fails this comparison, so it can never
            // read as a token.
            bool admitted = bucket.Tokens >= 1d;
            if (admitted)
                bucket.Tokens -= 1d;
            RecordDemand((byte)op, bucket, admitted, now, clockUsable);
            return admitted ? OperationRateDecision.Allowed : OperationRateDecision.Limited;
        }

        /// <summary>
        /// Adds one charged packet to its opcode's demand. The sender's window is
        /// anchored at the first usable reading and restarts at a packet a second
        /// or more after its start; an unusable or backwards reading keeps the
        /// current window. With a usable, monotonic clock a fixed window is a
        /// lower bound of the busiest sliding second, as little as half of it;
        /// the depth is the exact headroom.
        /// </summary>
        private void RecordDemand(byte op, Bucket bucket, bool admitted, double now, bool clockUsable)
        {
            if (clockUsable)
            {
                if (double.IsNaN(bucket.WindowStart))
                {
                    bucket.WindowStart = now;
                }
                else if (now - bucket.WindowStart >= 1d)
                {
                    bucket.WindowStart = now;
                    bucket.WindowCount = 0;
                }
            }
            if (bucket.WindowCount < int.MaxValue)
                bucket.WindowCount++;

            ref OpcodeDemand entry = ref demand[op];
            Increment(ref entry.Charged);
            if (!admitted)
                Increment(ref entry.OverBudget);
            double depth = bucket.Burst - bucket.Tokens;
            if (depth > entry.PeakDepth)
            {
                entry.PeakDepth = depth;
                entry.Burst = bucket.Burst;
                entry.RefillPerSecond = bucket.RefillPerSecond;
            }
            if (bucket.WindowCount > entry.PeakPerSecond)
                entry.PeakPerSecond = bucket.WindowCount;
            demandRecorded = true;
        }

        /// <summary>
        /// Forgets every bucket of one sender, for the peer-release path: a peer
        /// that left must not keep table entries, and one that rejoins is a new
        /// membership. Returns how many entries were removed.
        /// </summary>
        public int ForgetSender(ulong senderSteamId)
        {
            if (senderSteamId == 0UL || buckets.Count == 0)
                return 0;

            List<BucketKey> owned = null;
            foreach (KeyValuePair<BucketKey, Bucket> pair in buckets)
            {
                if (pair.Key.SenderSteamId != senderSteamId)
                    continue;
                if (owned == null)
                    owned = new List<BucketKey>();
                owned.Add(pair.Key);
            }
            if (owned == null)
                return 0;

            for (int i = 0; i < owned.Count; i++)
                buckets.Remove(owned[i]);
            return owned.Count;
        }

        /// <summary>Forgets every bucket, counter and demand record, for a session boundary.</summary>
        public void Clear()
        {
            buckets.Clear();
            Array.Clear(demand, 0, demand.Length);
            demandRecorded = false;
            enforcedDrops = 0;
            observedOverruns = 0;
            capacityRefusals = 0;
        }

        /// <summary>
        /// Real time since the bucket was last charged. An unusable reading, a
        /// bucket that has no anchor yet and a reading earlier than the anchor all
        /// count as no time passed.
        /// </summary>
        private static double ElapsedSeconds(Bucket bucket, double now, bool clockUsable)
        {
            if (!clockUsable || double.IsNaN(bucket.LastAt))
                return 0d;
            double elapsed = now - bucket.LastAt;
            return elapsed > 0d ? elapsed : 0d;
        }

        /// <summary>
        /// Returns tokens for elapsed time, never beyond the burst. A usable
        /// reading always becomes the new anchor, including one that went
        /// backwards: the bucket then earns nothing for that call and resumes
        /// from the earlier time, instead of starving until the clock catches up.
        /// </summary>
        private static void Refill(Bucket bucket, double now, bool clockUsable)
        {
            double elapsed = ElapsedSeconds(bucket, now, clockUsable);
            if (elapsed > 0d)
                bucket.Tokens += elapsed * bucket.RefillPerSecond;
            if (bucket.Tokens > bucket.Burst)
                bucket.Tokens = bucket.Burst;
            if (clockUsable)
                bucket.LastAt = now;
        }

        /// <summary>
        /// Makes room by removing one bucket that would be full again right now.
        /// A bucket still in debt is never removed, so a full table of busy
        /// senders refuses a new key rather than forgive one of them.
        ///
        /// A bucket created under an unusable clock has no anchor, and only its
        /// own sender's next packet would give it one. If that sender never sends
        /// again the bucket could never be seen to refill and would hold its slot
        /// until a release. So the first usable reading that looks for room
        /// anchors it: it earns nothing for this call and becomes removable after
        /// its own refill time, like any other idle bucket.
        /// </summary>
        private bool TryEvictRefilled(double now, bool clockUsable)
        {
            bool found = false;
            BucketKey victim = default(BucketKey);
            foreach (KeyValuePair<BucketKey, Bucket> pair in buckets)
            {
                Bucket bucket = pair.Value;
                if (clockUsable && double.IsNaN(bucket.LastAt))
                    bucket.LastAt = now;
                double projected = bucket.Tokens +
                    ElapsedSeconds(bucket, now, clockUsable) * bucket.RefillPerSecond;
                if (!(projected >= bucket.Burst))
                    continue;
                if (!found || pair.Key.Precedes(victim))
                {
                    found = true;
                    victim = pair.Key;
                }
            }

            if (found)
                buckets.Remove(victim);
            return found;
        }

        private static void Increment(ref long counter)
        {
            if (counter < long.MaxValue)
                counter++;
        }
    }
}
