using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The answer to one offer of a reliable message. A refusal always names its
    /// reason, because "the queue said no" used to be a bare false that every
    /// void send wrapper discarded.
    /// </summary>
    public enum ReliableAdmission
    {
        /// <summary>No decision. Never returned; a default value is not an acceptance.</summary>
        None = 0,

        /// <summary>The scheduler now owns the message until it reports it.</summary>
        Accepted = 1,

        /// <summary>Null peer, null item, non-positive size or a value that is not a class.</summary>
        RejectedInvalid = 2,

        /// <summary>The peer was never added, was removed, or did not fit the peer table.</summary>
        RejectedUnknownPeer = 3,

        /// <summary>This peer's queue for this class holds its maximum number of messages.</summary>
        RejectedClassCount = 4,

        /// <summary>This peer's queue for this class cannot take that many more bytes.</summary>
        RejectedClassBytes = 5,

        /// <summary>All peers together hold the maximum number of messages of this class.</summary>
        RejectedGlobalCount = 6,

        /// <summary>All peers together cannot take that many more bytes of this class.</summary>
        RejectedGlobalBytes = 7
    }

    /// <summary>
    /// Admission bounds of one traffic class. Every bound is per class, at both
    /// scopes, so the occupancy of one class can never be the reason another
    /// class is refused.
    /// </summary>
    public struct ReliableClassLimits
    {
        public int MaxMessagesPerPeer;
        public long MaxBytesPerPeer;
        public int MaxMessagesTotal;
        public long MaxBytesTotal;

        public ReliableClassLimits(int maxMessagesPerPeer, long maxBytesPerPeer,
            int maxMessagesTotal, long maxBytesTotal)
        {
            MaxMessagesPerPeer = maxMessagesPerPeer;
            MaxBytesPerPeer = maxBytesPerPeer;
            MaxMessagesTotal = maxMessagesTotal;
            MaxBytesTotal = maxBytesTotal;
        }
    }

    /// <summary>
    /// Every bound of a <see cref="ReliableSendScheduler{T}"/>. The scheduler
    /// copies and validates them once; nothing a peer sends can change them.
    /// </summary>
    public struct ReliableSendLimits
    {
        /// <summary>
        /// A four-player session has at most three remote peers, in either role.
        /// </summary>
        public const int DefaultMaxPeers = 3;

        /// <summary>Hard ceiling of the peer table, whatever the limits ask for.</summary>
        public const int MaxSupportedPeers = 64;

        /// <summary>
        /// Hard ceilings of one class's bounds. They keep every total, and every
        /// sum of totals, inside its integer type whatever is configured.
        /// </summary>
        public const int MaxSupportedMessages = 1 << 20;
        public const long MaxSupportedBytes = 1L << 40;

        /// <summary>
        /// Hard ceiling of one deferral, so that "postponed" can never be
        /// configured to mean "stranded".
        /// </summary>
        public const double MaxSupportedDeferSeconds = 60.0;

        public const int DefaultGameplayQuantumBytes = 64 * 1024;
        public const int DefaultBulkQuantumBytes = 16 * 1024;
        public const double DefaultMaxDeferSeconds = 5.0;

        public ReliableClassLimits Control;
        public ReliableClassLimits Gameplay;
        public ReliableClassLimits Bulk;

        /// <summary>Capacity of the peer table. A peer beyond it is refused, not evicted.</summary>
        public int MaxPeers;

        /// <summary>Bytes of credit gameplay earns per turn against bulk.</summary>
        public int GameplayQuantumBytes;

        /// <summary>Bytes of credit bulk earns per turn against gameplay.</summary>
        public int BulkQuantumBytes;

        /// <summary>
        /// Longest time one deferral may postpone a head. A deferral is a
        /// postponement, never a way to strand a message.
        /// </summary>
        public double MaxDeferSeconds;

        /// <summary>
        /// The per-peer bounds add up to the native reliable queue's existing
        /// per-peer bound (1024 messages, 16 MiB), split so that control keeps a
        /// small reserved budget and bulk cannot take gameplay's. Gameplay gets
        /// 8 MiB because it must hold the largest complete frame the transport
        /// accepts: every frame above one native packet is classified as
        /// gameplay, so a smaller budget would refuse such a frame for ever.
        /// Control and bulk frames are at most one native packet. The totals
        /// are the per-peer bounds for a full peer table.
        /// </summary>
        public static ReliableSendLimits CreateDefault()
        {
            const long MiB = 1024L * 1024L;
            return new ReliableSendLimits
            {
                Control = new ReliableClassLimits(128, 1L * MiB,
                    128 * DefaultMaxPeers, 1L * MiB * DefaultMaxPeers),
                Gameplay = new ReliableClassLimits(768, 8L * MiB,
                    768 * DefaultMaxPeers, 8L * MiB * DefaultMaxPeers),
                Bulk = new ReliableClassLimits(128, 7L * MiB,
                    128 * DefaultMaxPeers, 7L * MiB * DefaultMaxPeers),
                MaxPeers = DefaultMaxPeers,
                GameplayQuantumBytes = DefaultGameplayQuantumBytes,
                BulkQuantumBytes = DefaultBulkQuantumBytes,
                MaxDeferSeconds = DefaultMaxDeferSeconds
            };
        }

        /// <summary>The bounds of one class; all zero for anything that is not a class.</summary>
        public ReliableClassLimits For(ReliableTrafficClass cls)
        {
            switch (cls)
            {
                case ReliableTrafficClass.Control:
                    return Control;
                case ReliableTrafficClass.Gameplay:
                    return Gameplay;
                case ReliableTrafficClass.Bulk:
                    return Bulk;
                default:
                    return default(ReliableClassLimits);
            }
        }

        /// <summary>
        /// True when every bound is usable. A zero or negative bound would turn
        /// the scheduler into a silent discard, so it is refused up front.
        /// </summary>
        public bool IsValid(out string problem)
        {
            if (MaxPeers < 1 || MaxPeers > MaxSupportedPeers)
            {
                problem = "MaxPeers must be between 1 and " + MaxSupportedPeers + ".";
                return false;
            }

            if (!IsValidClass(Control, "Control", out problem) ||
                !IsValidClass(Gameplay, "Gameplay", out problem) ||
                !IsValidClass(Bulk, "Bulk", out problem))
                return false;

            if (GameplayQuantumBytes < 1 || BulkQuantumBytes < 1)
            {
                problem = "Both byte quanta must be positive.";
                return false;
            }

            // Written so that a value that is not a number fails both tests.
            if (!(MaxDeferSeconds > 0.0) || !(MaxDeferSeconds <= MaxSupportedDeferSeconds))
            {
                problem = "MaxDeferSeconds must be positive and at most " +
                    MaxSupportedDeferSeconds + ".";
                return false;
            }

            problem = null;
            return true;
        }

        private static bool IsValidClass(ReliableClassLimits limits, string name,
            out string problem)
        {
            if (limits.MaxMessagesPerPeer < 1 || limits.MaxBytesPerPeer < 1L ||
                limits.MaxMessagesTotal < 1 || limits.MaxBytesTotal < 1L)
            {
                problem = name + " bounds must all be positive.";
                return false;
            }

            if (limits.MaxMessagesPerPeer > MaxSupportedMessages ||
                limits.MaxMessagesTotal > MaxSupportedMessages ||
                limits.MaxBytesPerPeer > MaxSupportedBytes ||
                limits.MaxBytesTotal > MaxSupportedBytes)
            {
                problem = name + " bounds exceed the supported ceiling.";
                return false;
            }

            problem = null;
            return true;
        }
    }

    /// <summary>
    /// Occupancy and lifetime counters of one traffic class. While no counter
    /// has saturated, Accepted == Sent + Cancelled + QueuedMessages and the same
    /// holds for the byte counters: every accepted message is accounted for.
    /// </summary>
    public struct ReliableClassSnapshot
    {
        public int QueuedMessages;
        public long QueuedBytes;
        public long Accepted;
        public long AcceptedBytes;
        public long Sent;
        public long SentBytes;
        public long Deferred;
        public long Cancelled;
        public long CancelledBytes;
        public long RejectedInvalid;
        public long RejectedUnknownPeer;
        public long RejectedClassCount;
        public long RejectedClassBytes;
        public long RejectedGlobalCount;
        public long RejectedGlobalBytes;

        /// <summary>Every refusal of this class, whatever the reason.</summary>
        public long Rejected =>
            ReliableSendCounters.Add(
                ReliableSendCounters.Add(
                    ReliableSendCounters.Add(RejectedInvalid, RejectedUnknownPeer),
                    ReliableSendCounters.Add(RejectedClassCount, RejectedClassBytes)),
                ReliableSendCounters.Add(RejectedGlobalCount, RejectedGlobalBytes));
    }

    /// <summary>A copy of the scheduler's diagnostics; it holds no live state.</summary>
    public struct ReliableSendSnapshot
    {
        public int PeerCount;
        public ReliableClassSnapshot Control;
        public ReliableClassSnapshot Gameplay;
        public ReliableClassSnapshot Bulk;

        /// <summary>Offers whose class was not a class at all.</summary>
        public long RejectedUnclassified;

        /// <summary>Leases refused because their message was no longer the head.</summary>
        public long StaleLeases;

        /// <summary>Peers refused because the peer table was full.</summary>
        public long RefusedPeers;

        public int QueuedMessages =>
            Control.QueuedMessages + Gameplay.QueuedMessages + Bulk.QueuedMessages;

        public long QueuedBytes =>
            Control.QueuedBytes + Gameplay.QueuedBytes + Bulk.QueuedBytes;

        /// <summary>The row of one class; empty for anything that is not a class.</summary>
        public ReliableClassSnapshot For(ReliableTrafficClass cls)
        {
            switch (cls)
            {
                case ReliableTrafficClass.Control:
                    return Control;
                case ReliableTrafficClass.Gameplay:
                    return Gameplay;
                case ReliableTrafficClass.Bulk:
                    return Bulk;
                default:
                    return default(ReliableClassSnapshot);
            }
        }
    }

    /// <summary>
    /// Saturating arithmetic for the diagnostics. A counter that wrapped would
    /// report a busy queue as an idle one.
    /// </summary>
    internal static class ReliableSendCounters
    {
        internal static long Add(long value, long amount)
        {
            if (value < 0L) value = 0L;
            if (amount < 0L) amount = 0L;
            return value > long.MaxValue - amount ? long.MaxValue : value + amount;
        }
    }

    /// <summary>
    /// Bounded per-peer send queues for reliable messages, one queue per traffic
    /// class, with an explicit answer for every offer and an explicit report for
    /// every message that leaves.
    ///
    /// Why it exists: one first-in-first-out queue per peer lets a save transfer
    /// block the keepalive and the world-entry barrier, lets bulk payload use up
    /// the budget a control frame needs, and reports a full queue only as a bare
    /// false. Here each class has its own bounds, control is sent first, gameplay
    /// and bulk share the remaining bytes by deficit round robin, and nothing is
    /// dropped quietly.
    ///
    /// Contract:
    /// - First in, first out within one (peer, class). Classes are not ordered
    ///   against each other; that is the point, and it is why only frames whose
    ///   order is independent may be given a different class.
    /// - A message leaves only through CompleteSend, CancelHead, RemovePeer or
    ///   Clear, and each of them reports it. A refused send keeps its place:
    ///   TryBeginSend only lends the head, and DeferSend hands it back.
    /// - Admission into one class never depends on what another class holds.
    /// - Acceptance is custody of a queue slot. It is not delivery and it is not
    ///   application on the remote side.
    ///
    /// It takes time from its caller, raises no callbacks, writes no log, and
    /// knows nothing about the transport, so it is not safe for concurrent use:
    /// one owner calls it from one thread.
    /// </summary>
    public sealed class ReliableSendScheduler<T> where T : class
    {
        private const int ClassCount = 3;
        private const int ControlIndex = 0;
        private const int GameplayIndex = 1;
        private const int BulkIndex = 2;
        private const int NoClass = -1;

        private const int CounterAccepted = 0;
        private const int CounterAcceptedBytes = 1;
        private const int CounterSent = 2;
        private const int CounterSentBytes = 3;
        private const int CounterDeferred = 4;
        private const int CounterCancelled = 5;
        private const int CounterCancelledBytes = 6;
        private const int CounterRejectedInvalid = 7;
        private const int CounterRejectedUnknownPeer = 8;
        private const int CounterRejectedClassCount = 9;
        private const int CounterRejectedClassBytes = 10;
        private const int CounterRejectedGlobalCount = 11;
        private const int CounterRejectedGlobalBytes = 12;
        private const int CounterStride = 13;

        internal sealed class Entry
        {
            internal readonly T Item;
            internal readonly int Bytes;

            internal Entry(T item, int bytes)
            {
                Item = item;
                Bytes = bytes;
            }
        }

        internal sealed class PeerState
        {
            internal readonly ulong Peer;
            internal readonly Queue<Entry>[] Queues = new Queue<Entry>[ClassCount];
            internal readonly long[] Bytes = new long[ClassCount];
            internal readonly bool[] GateClosed = new bool[ClassCount];
            internal readonly bool[] Deferred = new bool[ClassCount];
            internal readonly double[] DeferredFrom = new double[ClassCount];
            internal readonly double[] RetryAt = new double[ClassCount];

            // Deficit round robin between gameplay and bulk. Control never has
            // a deficit: it is always first.
            internal readonly long[] Deficit = new long[ClassCount];
            internal int Turn = GameplayIndex;
            internal bool TurnGranted;

            internal PeerState(ulong peer)
            {
                Peer = peer;
                for (int index = 0; index < ClassCount; index++)
                    Queues[index] = new Queue<Entry>();
            }
        }

        /// <summary>
        /// A loan of one head message. It names an exact queue entry, not a
        /// position, so it stops working the moment that entry is no longer the
        /// head of its queue: after it was completed or cancelled, after its peer
        /// was removed (even if the peer came back), and after Clear.
        /// </summary>
        public readonly struct Lease
        {
            internal readonly PeerState Owner;
            internal readonly Entry Head;
            internal readonly double IssuedAt;

            internal Lease(PeerState owner, Entry head, ReliableTrafficClass cls,
                double issuedAt)
            {
                Owner = owner;
                Head = head;
                Class = cls;
                IssuedAt = issuedAt;
            }

            /// <summary>False for a default lease, which no call accepts.</summary>
            public bool IsIssued => Head != null && Owner != null;

            public ulong Peer => Owner == null ? 0UL : Owner.Peer;
            public ReliableTrafficClass Class { get; }
            public T Item => Head == null ? null : Head.Item;
            public int Bytes => Head == null ? 0 : Head.Bytes;
        }

        private readonly ReliableSendLimits limits;
        private readonly int[] maxMessagesPerPeer = new int[ClassCount];
        private readonly long[] maxBytesPerPeer = new long[ClassCount];
        private readonly int[] maxMessagesTotal = new int[ClassCount];
        private readonly long[] maxBytesTotal = new long[ClassCount];
        private readonly long[] quantum = new long[ClassCount];

        private readonly Dictionary<ulong, PeerState> peers =
            new Dictionary<ulong, PeerState>();
        // Round-robin order is the order in which peers were added.
        private readonly List<PeerState> ring = new List<PeerState>();
        private int cursor;

        private readonly int[] totalMessages = new int[ClassCount];
        private readonly long[] totalBytes = new long[ClassCount];
        private readonly long[] counters = new long[ClassCount * CounterStride];
        private long rejectedUnclassified;
        private long staleLeases;
        private long refusedPeers;

        public ReliableSendScheduler() : this(ReliableSendLimits.CreateDefault())
        {
        }

        public ReliableSendScheduler(ReliableSendLimits limits)
        {
            if (!limits.IsValid(out string problem))
                throw new ArgumentException(problem, nameof(limits));

            this.limits = limits;
            CopyClassLimits(ControlIndex, limits.Control);
            CopyClassLimits(GameplayIndex, limits.Gameplay);
            CopyClassLimits(BulkIndex, limits.Bulk);
            quantum[GameplayIndex] = limits.GameplayQuantumBytes;
            quantum[BulkIndex] = limits.BulkQuantumBytes;
        }

        /// <summary>A copy of the bounds this scheduler was built with.</summary>
        public ReliableSendLimits Limits => limits;

        public int PeerCount => ring.Count;

        /// <summary>Messages currently held, over every peer and class.</summary>
        public int QueuedMessages =>
            totalMessages[ControlIndex] + totalMessages[GameplayIndex] +
            totalMessages[BulkIndex];

        public bool HasPeer(ulong peer) => peer != 0UL && peers.ContainsKey(peer);

        /// <summary>
        /// Registers a peer. True when the peer is registered after the call;
        /// adding a registered peer again keeps its queues, gates and position,
        /// so a repeated membership callback can never discard queued messages.
        /// False for the null peer and when the peer table is full: the table
        /// never evicts a peer to make room.
        /// </summary>
        public bool AddPeer(ulong peer)
        {
            if (peer == 0UL)
                return false;
            if (peers.ContainsKey(peer))
                return true;
            if (ring.Count >= limits.MaxPeers)
            {
                refusedPeers = ReliableSendCounters.Add(refusedPeers, 1L);
                return false;
            }

            var state = new PeerState(peer);
            peers.Add(peer, state);
            ring.Add(state);
            return true;
        }

        /// <summary>
        /// Forgets a peer and reports everything it still held, control first,
        /// then gameplay, then bulk, each in queue order. The messages are counted
        /// as cancelled whether or not a list is supplied. False when the peer
        /// was not registered.
        /// </summary>
        public bool RemovePeer(ulong peer, List<T> cancelled)
        {
            if (peer == 0UL || !peers.TryGetValue(peer, out PeerState state))
                return false;

            int slot = ring.IndexOf(state);
            peers.Remove(peer);
            if (slot >= 0)
            {
                ring.RemoveAt(slot);
                // Keep the cursor on the peer that was next in line.
                if (slot < cursor)
                    cursor--;
            }
            if (cursor >= ring.Count)
                cursor = 0;

            Drain(state, cancelled);
            return true;
        }

        /// <summary>
        /// Forgets every peer and reports everything held, peer by peer in
        /// round-robin order. Returns the number of messages reported. The
        /// lifetime counters are kept: the cancellations are part of them.
        /// </summary>
        public int Clear(List<T> cancelled)
        {
            int reported = 0;
            for (int slot = 0; slot < ring.Count; slot++)
                reported += Drain(ring[slot], cancelled);

            peers.Clear();
            ring.Clear();
            cursor = 0;
            return reported;
        }

        /// <summary>
        /// Offers one message. Everything is validated before anything changes,
        /// and a refusal changes nothing but its counter. The reasons are checked
        /// in a fixed order (invalid, unknown peer, class count, class bytes,
        /// total count, total bytes) so the same situation always reports the
        /// same reason.
        /// </summary>
        public ReliableAdmission TryEnqueue(ulong peer, ReliableTrafficClass cls,
            T item, int bytes)
        {
            int index = IndexOf(cls);
            if (index == NoClass)
            {
                rejectedUnclassified = ReliableSendCounters.Add(rejectedUnclassified, 1L);
                return ReliableAdmission.RejectedInvalid;
            }

            if (peer == 0UL || item == null || bytes < 1)
                return Reject(index, CounterRejectedInvalid,
                    ReliableAdmission.RejectedInvalid);
            if (!peers.TryGetValue(peer, out PeerState state))
                return Reject(index, CounterRejectedUnknownPeer,
                    ReliableAdmission.RejectedUnknownPeer);

            Queue<Entry> queue = state.Queues[index];
            if (queue.Count >= maxMessagesPerPeer[index])
                return Reject(index, CounterRejectedClassCount,
                    ReliableAdmission.RejectedClassCount);
            if (bytes > maxBytesPerPeer[index] ||
                state.Bytes[index] > maxBytesPerPeer[index] - bytes)
                return Reject(index, CounterRejectedClassBytes,
                    ReliableAdmission.RejectedClassBytes);
            if (totalMessages[index] >= maxMessagesTotal[index])
                return Reject(index, CounterRejectedGlobalCount,
                    ReliableAdmission.RejectedGlobalCount);
            if (bytes > maxBytesTotal[index] ||
                totalBytes[index] > maxBytesTotal[index] - bytes)
                return Reject(index, CounterRejectedGlobalBytes,
                    ReliableAdmission.RejectedGlobalBytes);

            // The only step that can fail is the allocation, and it happens
            // before any accounting changes.
            queue.Enqueue(new Entry(item, bytes));
            state.Bytes[index] += bytes;
            totalMessages[index]++;
            totalBytes[index] += bytes;
            Count(index, CounterAccepted, 1L);
            Count(index, CounterAcceptedBytes, bytes);
            return ReliableAdmission.Accepted;
        }

        /// <summary>
        /// Lends the next message to send, or returns false when nothing may be
        /// sent at <paramref name="now"/>. Nothing leaves the queue here.
        ///
        /// Peers take turns, one message per turn, in the order they were added.
        /// Within a peer control is always first; gameplay and bulk then share
        /// the bytes by deficit round robin. A class is skipped while its gate is
        /// closed, while its head is deferred, or when its bit is missing from
        /// <paramref name="allowedClassMask"/>, and a skipped class earns no
        /// credit for the time it was skipped.
        /// </summary>
        public bool TryBeginSend(double now, int allowedClassMask, out Lease lease)
        {
            lease = default(Lease);
            if (double.IsNaN(now) || double.IsInfinity(now))
                return false;

            int mask = allowedClassMask & ReliableTrafficClassMask.All;
            int count = ring.Count;
            if (mask == 0 || count == 0)
                return false;
            if (cursor >= count)
                cursor = 0;

            for (int step = 0; step < count; step++)
            {
                int slot = cursor + step;
                if (slot >= count)
                    slot -= count;

                PeerState state = ring[slot];
                int index = Select(state, now, mask);
                if (index == NoClass)
                    continue;

                cursor = slot + 1 >= count ? 0 : slot + 1;
                lease = new Lease(state, state.Queues[index].Peek(),
                    ClassOf(index), now);
                return true;
            }

            return false;
        }

        /// <summary>
        /// The lent message was handed to the transport: it leaves the queue and
        /// is counted as sent. False, with nothing changed, for a lease whose
        /// message is no longer the head of its queue.
        /// </summary>
        public bool CompleteSend(Lease lease)
        {
            if (!TryResolve(lease, out PeerState state, out int index))
                return false;

            int bytes = lease.Head.Bytes;
            if (index != ControlIndex)
            {
                // Selection only lends a head its class can pay for, and credit
                // does not shrink while that head stays in place. The guard
                // states that the credit is never negative instead of relying
                // on it.
                long remaining = state.Deficit[index] - bytes;
                state.Deficit[index] = remaining < 0L ? 0L : remaining;
            }

            RemoveHead(state, index);
            Count(index, CounterSent, 1L);
            Count(index, CounterSentBytes, bytes);
            return true;
        }

        /// <summary>
        /// The lent message could not be sent now. It stays the head of its
        /// queue, and its class is skipped for this peer until
        /// <paramref name="retryAt"/>; the peer's other classes and every other
        /// peer are unaffected, so a deferred bulk head never delays control or
        /// gameplay.
        ///
        /// The retry time is capped at MaxDeferSeconds after the lease was
        /// issued, and a clock that runs backwards releases the deferral, so no
        /// retry time can strand a message. False, with nothing changed, for a
        /// stale lease or a retry time that is not a finite number.
        /// </summary>
        public bool DeferSend(Lease lease, double retryAt)
        {
            if (!TryResolve(lease, out PeerState state, out int index))
                return false;
            if (double.IsNaN(retryAt) || double.IsInfinity(retryAt))
                return false;

            double latest = lease.IssuedAt + limits.MaxDeferSeconds;
            state.Deferred[index] = true;
            state.DeferredFrom[index] = lease.IssuedAt;
            state.RetryAt[index] = retryAt > latest ? latest : retryAt;
            Count(index, CounterDeferred, 1L);
            return true;
        }

        /// <summary>
        /// The lent message will never be sent (its context is no longer
        /// current). It leaves the queue and is counted as cancelled, and the
        /// caller, who holds the lease, is the one who knows. Its class is not
        /// charged for bytes that were never sent. False for a stale lease.
        /// </summary>
        public bool CancelHead(Lease lease)
        {
            if (!TryResolve(lease, out PeerState state, out int index))
                return false;

            int bytes = lease.Head.Bytes;
            RemoveHead(state, index);
            Count(index, CounterCancelled, 1L);
            Count(index, CounterCancelledBytes, bytes);
            return true;
        }

        /// <summary>
        /// Holds or releases one class of one peer without touching its queue,
        /// for an owner that knows the class cannot be sent for a while (for
        /// example bulk while the ordered lane is busy). Admission is unchanged
        /// while a gate is closed, and the gate is forgotten with the peer.
        /// False for an unknown peer or a value that is not a class.
        /// </summary>
        public bool SetClassGate(ulong peer, ReliableTrafficClass cls, bool open)
        {
            int index = IndexOf(cls);
            if (index == NoClass || peer == 0UL ||
                !peers.TryGetValue(peer, out PeerState state))
                return false;

            state.GateClosed[index] = !open;
            return true;
        }

        /// <summary>False for an unknown peer, a non-class, and a closed gate.</summary>
        public bool IsClassGateOpen(ulong peer, ReliableTrafficClass cls)
        {
            int index = IndexOf(cls);
            return index != NoClass && peer != 0UL &&
                peers.TryGetValue(peer, out PeerState state) &&
                !state.GateClosed[index];
        }

        public int QueuedMessagesFor(ulong peer, ReliableTrafficClass cls)
        {
            int index = IndexOf(cls);
            return index != NoClass && peers.TryGetValue(peer, out PeerState state)
                ? state.Queues[index].Count
                : 0;
        }

        public long QueuedBytesFor(ulong peer, ReliableTrafficClass cls)
        {
            int index = IndexOf(cls);
            return index != NoClass && peers.TryGetValue(peer, out PeerState state)
                ? state.Bytes[index]
                : 0L;
        }

        /// <summary>
        /// Send credit a class currently holds for one peer. It is zero for an
        /// empty queue and always below the head's size plus one quantum, which
        /// is what bounds the burst a class can send after it was held back.
        /// </summary>
        internal long DeficitFor(ulong peer, ReliableTrafficClass cls)
        {
            int index = IndexOf(cls);
            return index != NoClass && peers.TryGetValue(peer, out PeerState state)
                ? state.Deficit[index]
                : 0L;
        }

        /// <summary>A copy of the occupancy and the lifetime counters.</summary>
        public ReliableSendSnapshot Snapshot()
        {
            return new ReliableSendSnapshot
            {
                PeerCount = ring.Count,
                Control = SnapshotClass(ControlIndex),
                Gameplay = SnapshotClass(GameplayIndex),
                Bulk = SnapshotClass(BulkIndex),
                RejectedUnclassified = rejectedUnclassified,
                StaleLeases = staleLeases,
                RefusedPeers = refusedPeers
            };
        }

        private void CopyClassLimits(int index, ReliableClassLimits source)
        {
            maxMessagesPerPeer[index] = source.MaxMessagesPerPeer;
            maxBytesPerPeer[index] = source.MaxBytesPerPeer;
            maxMessagesTotal[index] = source.MaxMessagesTotal;
            maxBytesTotal[index] = source.MaxBytesTotal;
        }

        private static int IndexOf(ReliableTrafficClass cls)
        {
            switch (cls)
            {
                case ReliableTrafficClass.Control:
                    return ControlIndex;
                case ReliableTrafficClass.Gameplay:
                    return GameplayIndex;
                case ReliableTrafficClass.Bulk:
                    return BulkIndex;
                default:
                    return NoClass;
            }
        }

        private static ReliableTrafficClass ClassOf(int index)
        {
            switch (index)
            {
                case ControlIndex:
                    return ReliableTrafficClass.Control;
                case GameplayIndex:
                    return ReliableTrafficClass.Gameplay;
                case BulkIndex:
                    return ReliableTrafficClass.Bulk;
                default:
                    return ReliableTrafficClass.None;
            }
        }

        private static int MaskOf(int index)
        {
            switch (index)
            {
                case ControlIndex:
                    return ReliableTrafficClassMask.Control;
                case GameplayIndex:
                    return ReliableTrafficClassMask.Gameplay;
                case BulkIndex:
                    return ReliableTrafficClassMask.Bulk;
                default:
                    return ReliableTrafficClassMask.None;
            }
        }

        private ReliableAdmission Reject(int index, int counter,
            ReliableAdmission reason)
        {
            Count(index, counter, 1L);
            return reason;
        }

        private void Count(int index, int counter, long amount)
        {
            int offset = index * CounterStride + counter;
            counters[offset] = ReliableSendCounters.Add(counters[offset], amount);
        }

        private ReliableClassSnapshot SnapshotClass(int index)
        {
            int offset = index * CounterStride;
            return new ReliableClassSnapshot
            {
                QueuedMessages = totalMessages[index],
                QueuedBytes = totalBytes[index],
                Accepted = counters[offset + CounterAccepted],
                AcceptedBytes = counters[offset + CounterAcceptedBytes],
                Sent = counters[offset + CounterSent],
                SentBytes = counters[offset + CounterSentBytes],
                Deferred = counters[offset + CounterDeferred],
                Cancelled = counters[offset + CounterCancelled],
                CancelledBytes = counters[offset + CounterCancelledBytes],
                RejectedInvalid = counters[offset + CounterRejectedInvalid],
                RejectedUnknownPeer = counters[offset + CounterRejectedUnknownPeer],
                RejectedClassCount = counters[offset + CounterRejectedClassCount],
                RejectedClassBytes = counters[offset + CounterRejectedClassBytes],
                RejectedGlobalCount = counters[offset + CounterRejectedGlobalCount],
                RejectedGlobalBytes = counters[offset + CounterRejectedGlobalBytes]
            };
        }

        private bool TryResolve(Lease lease, out PeerState state, out int index)
        {
            state = lease.Owner;
            index = IndexOf(lease.Class);
            if (state != null && lease.Head != null && index != NoClass &&
                peers.TryGetValue(state.Peer, out PeerState current) &&
                ReferenceEquals(current, state))
            {
                Queue<Entry> queue = state.Queues[index];
                if (queue.Count != 0 && ReferenceEquals(queue.Peek(), lease.Head))
                    return true;
            }

            staleLeases = ReliableSendCounters.Add(staleLeases, 1L);
            state = null;
            index = NoClass;
            return false;
        }

        private void RemoveHead(PeerState state, int index)
        {
            Queue<Entry> queue = state.Queues[index];
            Entry removed = queue.Dequeue();
            state.Bytes[index] -= removed.Bytes;
            totalMessages[index]--;
            totalBytes[index] -= removed.Bytes;
            // A deferral belongs to the head it postponed, not to its successor.
            state.Deferred[index] = false;
            if (index == ControlIndex)
                return;

            if (queue.Count == 0)
            {
                // An emptied class forfeits its credit: credit is earned towards
                // a message, not banked for later. With no credit it cannot
                // continue a turn it holds, so the turn passes at the next send.
                // The turn itself is deliberately left alone here: it changes
                // hands only in SelectByDeficit.
                state.Deficit[index] = 0L;
                return;
            }

            // Credit earned towards a head that was cancelled is not carried
            // over to a smaller successor.
            long cap = queue.Peek().Bytes + quantum[index] - 1L;
            if (state.Deficit[index] > cap)
                state.Deficit[index] = cap;
        }

        private int Drain(PeerState state, List<T> cancelled)
        {
            int reported = 0;
            for (int index = 0; index < ClassCount; index++)
            {
                Queue<Entry> queue = state.Queues[index];
                while (queue.Count != 0)
                {
                    Entry removed = queue.Dequeue();
                    totalMessages[index]--;
                    totalBytes[index] -= removed.Bytes;
                    Count(index, CounterCancelled, 1L);
                    Count(index, CounterCancelledBytes, removed.Bytes);
                    if (cancelled != null)
                        cancelled.Add(removed.Item);
                    reported++;
                }
            }

            // The peer state is discarded by both callers; nothing else in it
            // is read again.
            return reported;
        }

        private static int Other(int index) =>
            index == GameplayIndex ? BulkIndex : GameplayIndex;

        private bool IsEligible(PeerState state, int index, double now, int mask)
        {
            if ((mask & MaskOf(index)) == 0 || state.GateClosed[index] ||
                state.Queues[index].Count == 0)
                return false;
            if (!state.Deferred[index])
                return true;

            // Deferred only inside [DeferredFrom, RetryAt). Outside it, including
            // when the clock went backwards, the deferral is over for good.
            if (now >= state.DeferredFrom[index] && now < state.RetryAt[index])
                return false;
            state.Deferred[index] = false;
            return true;
        }

        private int Select(PeerState state, double now, int mask)
        {
            if (IsEligible(state, ControlIndex, now, mask))
                return ControlIndex;

            bool gameplay = IsEligible(state, GameplayIndex, now, mask);
            bool bulk = IsEligible(state, BulkIndex, now, mask);
            if (!gameplay && !bulk)
                return NoClass;
            return SelectByDeficit(state, gameplay, bulk);
        }

        /// <summary>
        /// Deficit round robin between gameplay and bulk, one message per call.
        /// The class that holds the turn keeps sending while its credit covers
        /// its head; otherwise the turn passes, and each new turn earns one
        /// quantum. A class that can already pay for its head earns nothing, so
        /// credit never exceeds the head's size plus one quantum however often
        /// the class was deferred or gated. Turns in which neither class can pay
        /// are skipped arithmetically instead of one quantum at a time.
        ///
        /// This is the only place where the turn changes hands. A message that
        /// leaves never moves it: a holder whose queue was emptied stays the
        /// holder, without credit, so at the next send it cannot continue and
        /// the other class is asked first. After both queues were emptied, the
        /// class that did not hold the last turn therefore goes first,
        /// whichever of the two was emptied last. Moving the turn when a queue
        /// empties instead would let the order in which two already lent heads
        /// were resolved decide who sends next.
        /// </summary>
        private int SelectByDeficit(PeerState state, bool gameplayEligible,
            bool bulkEligible)
        {
            int first = state.Turn;
            bool firstEligible = first == GameplayIndex ? gameplayEligible : bulkEligible;
            bool secondEligible = first == GameplayIndex ? bulkEligible : gameplayEligible;

            if (state.TurnGranted)
            {
                if (firstEligible && CanAfford(state, first))
                    return first;

                // The holder cannot continue its turn.
                first = Other(first);
                bool swap = firstEligible;
                firstEligible = secondEligible;
                secondEligible = swap;
            }

            int second = Other(first);
            // Turns are numbered from one: first, second, first, second, ...
            long firstTurns = firstEligible ? TurnsToAfford(state, first) : long.MaxValue;
            long secondTurns = secondEligible ? TurnsToAfford(state, second) : long.MaxValue;

            int selected;
            if (firstTurns <= secondTurns)
            {
                // The second class had every earlier turn and could not pay.
                selected = first;
                Earn(state, first, firstTurns);
                if (secondEligible)
                    Earn(state, second, firstTurns - 1L);
            }
            else
            {
                selected = second;
                Earn(state, second, secondTurns);
                if (firstEligible)
                    Earn(state, first, secondTurns);
            }

            state.Turn = selected;
            state.TurnGranted = true;
            return selected;
        }

        private static bool CanAfford(PeerState state, int index) =>
            state.Queues[index].Peek().Bytes <= state.Deficit[index];

        /// <summary>The number of its own turns after which a class can pay for its head.</summary>
        private long TurnsToAfford(PeerState state, int index)
        {
            long missing = state.Queues[index].Peek().Bytes - state.Deficit[index];
            if (missing <= 0L)
                return 1L;
            return (missing + quantum[index] - 1L) / quantum[index];
        }

        /// <summary>Credit for a number of turns, none of it once the head is affordable.</summary>
        private void Earn(PeerState state, int index, long turns)
        {
            if (turns <= 0L || CanAfford(state, index))
                return;
            state.Deficit[index] += turns * quantum[index];
        }
    }
}
