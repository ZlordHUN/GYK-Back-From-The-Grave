using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum WgoDestroyBurstAdmission
    {
        Immediate,
        Queued,
        Coalesced,
        CapacityRefused,
        InvalidUniqueId
    }

    /// <summary>
    /// Sliding-window budget and coalescing FIFO for local WGO destruction
    /// notices. The window paces how many notices may leave per second; the
    /// overflow waits in the queue instead of being dropped, so a scripted
    /// burst still reaches every peer once the window frees. Destruction is
    /// terminal for its uid, so a repeat arrival merges into the entry that is
    /// already waiting rather than being queued twice, and a full queue refuses
    /// new arrivals without evicting the tombstones it already holds. Every
    /// call takes an explicit monotonic timestamp — the clock is never read
    /// here — so the accounting runs outside Unity. Main-thread only, like the
    /// rest of the destruction sync path.
    /// </summary>
    internal sealed class WgoDestroyBurstQueue
    {
        internal const int MaxSendsPerWindow = 6;
        internal const float BurstWindowSeconds = 1f;

        // Roughly forty seconds of backlog at the window's own pace. Past this
        // the queue stops growing rather than growing without bound: refusing
        // one more arrival costs a single tombstone, while evicting the oldest
        // entry would throw away the destruction that has waited longest and is
        // closest to being delivered.
        internal const int MaxPendingDestroys = 256;

        private readonly Queue<float> sentAt = new Queue<float>();
        private readonly HashSet<long> pending = new HashSet<long>();
        private readonly Queue<long> pendingOrder = new Queue<long>();
        private float lastFiniteTime;
        private bool hasFiniteTime;

        internal int Count => pending.Count;

        internal bool Contains(long uniqueId) => pending.Contains(uniqueId);

        // Nothing waiting and window budget left is the normal case: the notice
        // is charged to the window and the caller sends it right away, exactly
        // as before. Once a backlog exists every arrival queues behind it, so
        // notices leave in first-seen order instead of a fresh uid overtaking a
        // pending one. A uid already waiting is merged, not duplicated.
        //
        // forceQueue skips that send-now path for a caller that cannot put the
        // notice on the wire — no transport to hand it to. Held notices spend no
        // window budget, since nothing left, and wait for the drain the same way
        // overflow does; every other rule above still applies to them.
        internal WgoDestroyBurstAdmission Submit(long uniqueId, float now, bool forceQueue = false)
        {
            if (uniqueId <= 0L)
                return WgoDestroyBurstAdmission.InvalidUniqueId;

            bool hasClock = TrimWindow(now);

            if (hasClock && !forceQueue && pending.Count == 0 && sentAt.Count < MaxSendsPerWindow)
            {
                sentAt.Enqueue(now);
                return WgoDestroyBurstAdmission.Immediate;
            }

            if (pending.Contains(uniqueId))
                return WgoDestroyBurstAdmission.Coalesced;

            if (pending.Count >= MaxPendingDestroys)
                return WgoDestroyBurstAdmission.CapacityRefused;

            pending.Add(uniqueId);
            pendingOrder.Enqueue(uniqueId);
            return WgoDestroyBurstAdmission.Queued;
        }

        // Copies up to maxCount of the oldest pending uids the window can pay
        // for, without removing them. A spent window yields an empty batch, so
        // the backlog waits for budget instead of leaving all at once, and a
        // caller that cannot send keeps the whole backlog by never committing.
        internal int PeekBatch(float now, int maxCount, List<long> buffer)
        {
            buffer.Clear();
            if (maxCount <= 0)
                return 0;

            if (!TrimWindow(now)) return 0;

            int budget = MaxSendsPerWindow - sentAt.Count;
            if (budget <= 0)
                return 0;

            int limit = maxCount < budget ? maxCount : budget;
            foreach (long uniqueId in pendingOrder)
            {
                if (buffer.Count >= limit)
                    break;

                buffer.Add(uniqueId);
            }

            return buffer.Count;
        }

        // Removes exactly the notices the caller sent and charges each one to
        // the window. Committing zero after a send that threw leaves the whole
        // batch pending for the next tick; a commit larger than the backlog is
        // clamped to what is actually queued.
        internal void CommitBatch(int count, float now)
        {
            // Never stamp an unageable NaN/infinity into the budget. The
            // production drain cannot send while PeekBatch has no clock.
            if (!TrimWindow(now)) return;
            int committed = 0;
            while (committed < count && pendingOrder.Count > 0)
            {
                long uniqueId = pendingOrder.Dequeue();
                pending.Remove(uniqueId);
                sentAt.Enqueue(now);
                committed++;
            }
        }

        // Invalid clock samples pause draining, not stamp NaN into sentAt.
        // A finite backwards step starts a new local timing window.
        private bool TrimWindow(float now)
        {
            if (float.IsNaN(now) || float.IsInfinity(now)) return false;
            if (hasFiniteTime && now < lastFiniteTime)
            {
                sentAt.Clear();
            }
            hasFiniteTime = true;
            lastFiniteTime = now;

            while (sentAt.Count > 0 && now - sentAt.Peek() > BurstWindowSeconds)
                sentAt.Dequeue();
            return true;
        }

        internal void Clear()
        {
            pending.Clear();
            pendingOrder.Clear();
            sentAt.Clear();
            hasFiniteTime = false;
            lastFiniteTime = 0f;
        }
    }

    /// <summary>
    /// Bounded, coalescing spill for local destroys the burst queue refused. Its
    /// entries wait in first-seen order and move into the queue as room frees,
    /// so their notices leave in the order they were destroyed. Only a notice
    /// refused while this spill is full too is lost.
    /// </summary>
    internal sealed class WgoDestroySpill
    {
        internal const int MaxSpilledDestroys = 256;

        internal enum Admission
        {
            Added,
            Coalesced,
            Full,
            InvalidUniqueId
        }

        private readonly Queue<long> order = new Queue<long>();
        private readonly HashSet<long> members = new HashSet<long>();

        internal int Count => order.Count;

        internal bool Contains(long uniqueId) => members.Contains(uniqueId);

        internal Admission TryAdd(long uniqueId)
        {
            if (uniqueId <= 0L) return Admission.InvalidUniqueId;
            if (members.Contains(uniqueId)) return Admission.Coalesced;
            if (order.Count >= MaxSpilledDestroys) return Admission.Full;
            members.Add(uniqueId);
            order.Enqueue(uniqueId);
            return Admission.Added;
        }

        // The oldest spilled uid, removed from the spill.
        internal bool TryTakeOldest(out long uniqueId)
        {
            if (order.Count == 0)
            {
                uniqueId = 0L;
                return false;
            }
            uniqueId = order.Dequeue();
            members.Remove(uniqueId);
            return true;
        }

        internal void Clear()
        {
            order.Clear();
            members.Clear();
        }
    }

    /// <summary>
    /// "Resync needed" latch for a local destroy that was lost because the burst
    /// queue and the spill were both full. It is set once per fill, so a
    /// saturated burst asks for one resync rather than one per loss, and it stays
    /// set until the resync is satisfied. Only the local machine's own destroy
    /// path sets it.
    /// </summary>
    internal sealed class WgoDestroyResyncLatch
    {
        private bool latched;

        internal bool IsLatched => latched;

        // True only for the call that sets the latch.
        internal bool TryLatch()
        {
            if (latched) return false;
            latched = true;
            return true;
        }

        // True only for the call that clears a set latch.
        internal bool TryClear()
        {
            if (!latched) return false;
            latched = false;
            return true;
        }
    }
}
