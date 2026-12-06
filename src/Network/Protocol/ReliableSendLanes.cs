using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Counts of one traffic class in <see cref="ReliableSendLanes{T}"/>. Every
    /// accepted message is, at any time, sent, cancelled, timed out or queued.
    /// </summary>
    public struct ReliableLaneClassSnapshot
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
        public long TimedOut;
        public long TimedOutBytes;
        public long Rejected;
    }

    /// <summary>Copy of the lanes' state and counters.</summary>
    public struct ReliableLaneSnapshot
    {
        public int PeerCount;
        public int ReleasedPeerCount;
        public long RefusedPeers;
        public long StaleLeases;
        public long RejectedInvalid;
        public ReliableLaneClassSnapshot Control;
        public ReliableLaneClassSnapshot Gameplay;
        public ReliableLaneClassSnapshot Bulk;

        public ReliableLaneClassSnapshot For(ReliableTrafficClass cls)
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
                    return new ReliableLaneClassSnapshot();
            }
        }
    }

    /// <summary>
    /// Ordered per-peer send lanes for reliable traffic. This is the model that
    /// the 2026-10-30 revert of the native fallback queue calls for (see
    /// RELIABLE_TRAFFIC_SCHEDULING.md, decision T2 and T3).
    ///
    /// Per peer there are two lanes:
    /// - The ordered lane holds control and gameplay frames in one first-in-
    ///   first-out queue. A control frame never leaves before a gameplay frame
    ///   queued earlier to the same peer, and the reverse holds too.
    /// - The bulk lane holds save-transfer payload. A bulk frame is fenced: it is
    ///   offered only while no ordered frame queued before it to that peer
    ///   remains, whether that frame is held or not. Once it is eligible it waits
    ///   at most <see cref="ReliableSendLanes{T}"/>'s bulk share of ordered sends,
    ///   so a steady stream of gameplay cannot starve it.
    ///
    /// A refused send is deferred: the lane is held for a caller-chosen pause (at
    /// most the limits' MaxDeferSeconds) and the same frame is offered again. A
    /// frame that has been accepted for longer than the operation timeout is
    /// removed and reported through <see cref="TakeExpired"/>, so no frame is
    /// retried for ever.
    ///
    /// Releasing a peer refuses new frames for it, cancels its bulk and its
    /// unsent ordinary ordered frames, and keeps the frames that finish delivery
    /// (for example a host LobbyKick) until they are sent or time out. A peer is
    /// removed when nothing is left for it. Clear cancels everything and reports
    /// it.
    ///
    /// Time is passed in by the caller. A clock that runs backwards is treated as
    /// standing still, so deadlines and holds never move earlier. The class reads
    /// no clock, raises no callback, writes no log and takes no lock: one owner
    /// calls it from one thread. Nothing in the running mod constructs it yet.
    /// </summary>
    public sealed class ReliableSendLanes<T> where T : class
    {
        /// <summary>
        /// Ordered sends allowed to pass an eligible bulk frame before that frame
        /// is offered next.
        /// </summary>
        public const int DefaultBulkShareEvery = 4;

        /// <summary>Largest bulk share accepted at construction.</summary>
        public const int MaxBulkShareEvery = 1024;

        /// <summary>
        /// Operation timeout used when the caller does not state one. It equals the
        /// save-transfer stall window (SaveChunkPacer.StallSeconds, 30 s).
        /// </summary>
        public const double DefaultOperationTimeoutSeconds = 30.0;

        /// <summary>Largest operation timeout accepted at construction.</summary>
        public const double MaxOperationTimeoutSeconds = 600.0;

        private const int ClassCount = 3;
        private const int ControlIndex = 0;
        private const int GameplayIndex = 1;
        private const int BulkIndex = 2;

        private const int CounterAccepted = 0;
        private const int CounterAcceptedBytes = 1;
        private const int CounterSent = 2;
        private const int CounterSentBytes = 3;
        private const int CounterDeferred = 4;
        private const int CounterCancelled = 5;
        private const int CounterCancelledBytes = 6;
        private const int CounterTimedOut = 7;
        private const int CounterTimedOutBytes = 8;
        private const int CounterRejected = 9;
        private const int CounterCount = 10;

        /// <summary>One accepted frame.</summary>
        internal sealed class LaneEntry
        {
            internal readonly T Item;
            internal readonly int Bytes;
            internal readonly int ClassIndex;
            internal readonly bool FinishesDelivery;
            internal readonly long Sequence;
            internal readonly double Deadline;

            internal LaneEntry(T item, int bytes, int classIndex,
                bool finishesDelivery, long sequence, double deadline)
            {
                Item = item;
                Bytes = bytes;
                ClassIndex = classIndex;
                FinishesDelivery = finishesDelivery;
                Sequence = sequence;
                Deadline = deadline;
            }

            internal bool IsBulk => ClassIndex == BulkIndex;
        }

        /// <summary>One peer's lanes and accounting.</summary>
        internal sealed class LanePeer
        {
            internal readonly ulong Peer;
            internal readonly LinkedList<LaneEntry> Ordered = new LinkedList<LaneEntry>();
            internal readonly Queue<LaneEntry> Bulk = new Queue<LaneEntry>();
            internal readonly int[] QueuedMessages = new int[ClassCount];
            internal readonly long[] QueuedBytes = new long[ClassCount];
            internal double OrderedHeldUntil = double.NegativeInfinity;
            internal double BulkHeldUntil = double.NegativeInfinity;
            internal int BulkSkips;
            internal bool Released;
            internal bool Gone;

            internal LanePeer(ulong peer)
            {
                Peer = peer;
            }

            internal int Count => Ordered.Count + Bulk.Count;
        }

        /// <summary>
        /// A message lent by <see cref="TryBeginSend"/>. It stays queued until
        /// <see cref="CompleteSend"/>, <see cref="CancelHead"/> or the operation
        /// timeout removes it. It is refused once it is no longer the head of its
        /// lane, its peer was removed, or the lanes were cleared.
        /// </summary>
        public readonly struct Lease
        {
            internal readonly LanePeer Owner;
            internal readonly LaneEntry Head;

            internal Lease(LanePeer owner, LaneEntry head)
            {
                Owner = owner;
                Head = head;
            }

            public bool IsIssued => Head != null && Owner != null;

            public ulong Peer => Owner == null ? 0UL : Owner.Peer;

            public ReliableTrafficClass Class =>
                Head == null ? ReliableTrafficClass.None : ClassOf(Head.ClassIndex);

            public T Item => Head == null ? null : Head.Item;

            public int Bytes => Head == null ? 0 : Head.Bytes;
        }

        private readonly ReliableSendLimits limits;
        private readonly int bulkShareEvery;
        private readonly double operationTimeoutSeconds;
        private readonly Dictionary<ulong, LanePeer> peers = new Dictionary<ulong, LanePeer>();
        private readonly List<LanePeer> ring = new List<LanePeer>();
        private readonly List<T> expired = new List<T>();
        private readonly int[] totalMessages = new int[ClassCount];
        private readonly long[] totalBytes = new long[ClassCount];
        private readonly long[,] counters = new long[ClassCount, CounterCount];
        private int cursor;
        private long sequence;
        private double clock = double.NegativeInfinity;
        private long refusedPeers;
        private long staleLeases;
        private long rejectedInvalid;

        public ReliableSendLanes()
            : this(ReliableSendLimits.CreateDefault(), DefaultBulkShareEvery,
                DefaultOperationTimeoutSeconds)
        {
        }

        public ReliableSendLanes(ReliableSendLimits limits, int bulkShareEvery,
            double operationTimeoutSeconds)
        {
            string problem;
            if (!limits.IsValid(out problem))
                throw new ArgumentException("Invalid reliable send limits: " + problem,
                    nameof(limits));
            if (bulkShareEvery < 1 || bulkShareEvery > MaxBulkShareEvery)
                throw new ArgumentOutOfRangeException(nameof(bulkShareEvery));
            if (!(operationTimeoutSeconds > 0.0) ||
                operationTimeoutSeconds > MaxOperationTimeoutSeconds)
                throw new ArgumentOutOfRangeException(nameof(operationTimeoutSeconds));

            this.limits = limits;
            this.bulkShareEvery = bulkShareEvery;
            this.operationTimeoutSeconds = operationTimeoutSeconds;
        }

        /// <summary>Number of peers held, released ones included until they drain.</summary>
        public int PeerCount => peers.Count;

        public bool HasPeer(ulong peer) => peer != 0UL && peers.ContainsKey(peer);

        /// <summary>True when the peer is held and no longer accepts frames.</summary>
        public bool IsReleased(ulong peer) =>
            peer != 0UL && peers.TryGetValue(peer, out LanePeer found) && found.Released;

        /// <summary>
        /// Adds a peer. A peer that is already held keeps its frames. A released
        /// peer is refused until its finishing frames have drained, so a kick
        /// cannot be mixed with a later session. False when the table is full.
        /// </summary>
        public bool AddPeer(ulong peer)
        {
            if (peer == 0UL) return false;
            LanePeer existing;
            if (peers.TryGetValue(peer, out existing))
                return !existing.Released;
            if (peers.Count >= limits.MaxPeers)
            {
                refusedPeers = ReliableSendCounters.Add(refusedPeers, 1L);
                return false;
            }

            var created = new LanePeer(peer);
            peers.Add(peer, created);
            ring.Add(created);
            return true;
        }

        /// <summary>
        /// Offers one frame. Nothing changes unless it is accepted, except the
        /// refusal counters. <paramref name="finishesDelivery"/> marks a frame that
        /// must still leave after its peer is released.
        /// </summary>
        public ReliableAdmission TryEnqueue(ulong peer, ReliableTrafficClass cls,
            T item, int bytes, double now, bool finishesDelivery = false)
        {
            int index = IndexOf(cls);
            if (index < 0 || peer == 0UL || item == null || bytes <= 0 ||
                !IsFinite(now))
            {
                rejectedInvalid = ReliableSendCounters.Add(rejectedInvalid, 1L);
                return ReliableAdmission.RejectedInvalid;
            }

            now = Advance(now);
            ExpireDue(now);

            LanePeer owner;
            if (!peers.TryGetValue(peer, out owner) || owner.Released)
                return Refuse(index, ReliableAdmission.RejectedUnknownPeer);

            ReliableClassLimits bound = limits.For(cls);
            if (owner.QueuedMessages[index] >= bound.MaxMessagesPerPeer)
                return Refuse(index, ReliableAdmission.RejectedClassCount);
            if (bytes > bound.MaxBytesPerPeer - owner.QueuedBytes[index])
                return Refuse(index, ReliableAdmission.RejectedClassBytes);
            if (totalMessages[index] >= bound.MaxMessagesTotal)
                return Refuse(index, ReliableAdmission.RejectedGlobalCount);
            if (bytes > bound.MaxBytesTotal - totalBytes[index])
                return Refuse(index, ReliableAdmission.RejectedGlobalBytes);

            sequence++;
            var entry = new LaneEntry(item, bytes, index, finishesDelivery, sequence,
                now + operationTimeoutSeconds);
            if (entry.IsBulk)
                owner.Bulk.Enqueue(entry);
            else
                owner.Ordered.AddLast(entry);

            owner.QueuedMessages[index]++;
            owner.QueuedBytes[index] += bytes;
            totalMessages[index]++;
            totalBytes[index] += bytes;
            Count(index, CounterAccepted, 1L);
            Count(index, CounterAcceptedBytes, bytes);
            return ReliableAdmission.Accepted;
        }

        /// <summary>
        /// Lends the next frame that may leave, taking peers in turn. Nothing
        /// leaves the lanes. Returns false when no lane is ready. The
        /// <paramref name="classMask"/> names the classes the caller can send now;
        /// an ordered frame whose class is not in it blocks the ordered lane, so
        /// the order is kept.
        /// </summary>
        public bool TryBeginSend(double now, int classMask, out Lease lease)
        {
            lease = default(Lease);
            if (!IsFinite(now))
                return false;
            now = Advance(now);
            ExpireDue(now);

            int mask = classMask & ReliableTrafficClassMask.All;
            int peerCount = ring.Count;
            if (mask == 0 || peerCount == 0)
                return false;

            for (int offset = 0; offset < peerCount; offset++)
            {
                int position = (cursor + offset) % peerCount;
                LanePeer peer = ring[position];

                LaneEntry orderedHead = peer.Ordered.Count > 0
                    ? peer.Ordered.First.Value : null;
                LaneEntry bulkHead = peer.Bulk.Count > 0 ? peer.Bulk.Peek() : null;

                bool orderedReady = orderedHead != null &&
                    now >= peer.OrderedHeldUntil &&
                    (mask & ReliableTrafficClassMask.Of(ClassOf(orderedHead.ClassIndex))) != 0;
                // The fence looks at the oldest ordered frame whether or not it is
                // held or allowed by the mask: the bulk frame may not pass it.
                bool bulkReady = bulkHead != null &&
                    now >= peer.BulkHeldUntil &&
                    (mask & ReliableTrafficClassMask.Bulk) != 0 &&
                    (orderedHead == null || orderedHead.Sequence > bulkHead.Sequence);
                if (!orderedReady && !bulkReady)
                    continue;

                LaneEntry chosen;
                if (bulkReady && (!orderedReady || peer.BulkSkips >= bulkShareEvery))
                {
                    chosen = bulkHead;
                    peer.BulkSkips = 0;
                }
                else
                {
                    chosen = orderedHead;
                    if (bulkReady)
                        peer.BulkSkips++;
                }

                cursor = (position + 1) % peerCount;
                lease = new Lease(peer, chosen);
                return true;
            }

            return false;
        }

        /// <summary>
        /// The transport took the lent frame. It is removed and counted as sent.
        /// False, with nothing changed, for a stale lease.
        /// </summary>
        public bool CompleteSend(Lease lease)
        {
            if (!IsCurrent(lease))
            {
                staleLeases = ReliableSendCounters.Add(staleLeases, 1L);
                return false;
            }

            LanePeer peer = lease.Owner;
            LaneEntry entry = lease.Head;
            RemoveHead(peer, entry);
            Forget(peer, entry);
            Count(entry.ClassIndex, CounterSent, 1L);
            Count(entry.ClassIndex, CounterSentBytes, entry.Bytes);
            ClearHold(peer, entry.IsBulk);
            RemoveIfDrained(peer);
            return true;
        }

        /// <summary>
        /// The transport refused the lent frame for now. The frame stays the head
        /// of its lane and the lane is held for <paramref name="retryDelaySeconds"/>
        /// (capped at the limits' MaxDeferSeconds). A delay that is not a positive
        /// finite number, or one too small to move the clock, is refused with
        /// nothing changed. Once the operation timeout passes, the frame is
        /// reported through <see cref="TakeExpired"/> instead of being offered again.
        /// </summary>
        public bool DeferSend(Lease lease, double now, double retryDelaySeconds)
        {
            if (!IsFinite(now))
                return false;
            now = Advance(now);
            ExpireDue(now);

            if (!IsCurrent(lease))
            {
                staleLeases = ReliableSendCounters.Add(staleLeases, 1L);
                return false;
            }
            if (!IsFinite(retryDelaySeconds) || retryDelaySeconds <= 0.0)
                return false;

            double delay = Math.Min(retryDelaySeconds, limits.MaxDeferSeconds);
            double until = now + delay;
            if (!(until > now))
                return false;

            if (lease.Head.IsBulk)
                lease.Owner.BulkHeldUntil = until;
            else
                lease.Owner.OrderedHeldUntil = until;
            Count(lease.Head.ClassIndex, CounterDeferred, 1L);
            return true;
        }

        /// <summary>
        /// The lent frame will never be sent (the caller's guard says so). It is
        /// removed and counted as cancelled.
        /// </summary>
        public bool CancelHead(Lease lease)
        {
            if (!IsCurrent(lease))
            {
                staleLeases = ReliableSendCounters.Add(staleLeases, 1L);
                return false;
            }

            LanePeer peer = lease.Owner;
            LaneEntry entry = lease.Head;
            RemoveHead(peer, entry);
            Forget(peer, entry);
            Count(entry.ClassIndex, CounterCancelled, 1L);
            Count(entry.ClassIndex, CounterCancelledBytes, entry.Bytes);
            ClearHold(peer, entry.IsBulk);
            RemoveIfDrained(peer);
            return true;
        }

        /// <summary>
        /// Releases a peer. Its bulk frames and its ordered frames that do not
        /// finish delivery are cancelled and appended to
        /// <paramref name="cancelled"/> (ordered first, then bulk, each in queue
        /// order). Frames that finish delivery stay until sent or timed out. The
        /// peer is removed at once when nothing is left. Returns false for a peer
        /// that is not held.
        /// </summary>
        public bool ReleasePeer(ulong peer, double now, List<T> cancelled)
        {
            if (!IsFinite(now))
                return false;
            now = Advance(now);
            ExpireDue(now);

            LanePeer released;
            if (!peers.TryGetValue(peer, out released))
                return false;
            if (released.Released)
                return true;
            released.Released = true;

            LinkedListNode<LaneEntry> node = released.Ordered.First;
            while (node != null)
            {
                LinkedListNode<LaneEntry> next = node.Next;
                if (!node.Value.FinishesDelivery)
                {
                    LaneEntry entry = node.Value;
                    released.Ordered.Remove(node);
                    CancelEntry(released, entry, cancelled);
                }
                node = next;
            }

            while (released.Bulk.Count > 0)
                CancelEntry(released, released.Bulk.Dequeue(), cancelled);

            RemoveIfDrained(released);
            return true;
        }

        /// <summary>
        /// Drops every peer and cancels everything held, reporting it through
        /// <paramref name="cancelled"/>. Leases issued before are refused.
        /// </summary>
        public void Clear(double now, List<T> cancelled)
        {
            if (IsFinite(now))
            {
                now = Advance(now);
                ExpireDue(now);
            }

            foreach (LanePeer peer in ring)
            {
                LinkedListNode<LaneEntry> node = peer.Ordered.First;
                while (node != null)
                {
                    LinkedListNode<LaneEntry> next = node.Next;
                    LaneEntry entry = node.Value;
                    peer.Ordered.Remove(node);
                    CancelEntry(peer, entry, cancelled);
                    node = next;
                }

                while (peer.Bulk.Count > 0)
                    CancelEntry(peer, peer.Bulk.Dequeue(), cancelled);

                peer.Gone = true;
            }

            peers.Clear();
            ring.Clear();
            cursor = 0;
        }

        /// <summary>
        /// Appends the frames whose operation timeout passed since the last call,
        /// in the order they expired, and returns how many. The caller fails each
        /// of those operations.
        /// </summary>
        public int TakeExpired(List<T> into)
        {
            if (into == null)
                throw new ArgumentNullException(nameof(into));
            int count = expired.Count;
            into.AddRange(expired);
            expired.Clear();
            return count;
        }

        public ReliableLaneSnapshot Snapshot()
        {
            var snapshot = new ReliableLaneSnapshot
            {
                PeerCount = peers.Count,
                RefusedPeers = refusedPeers,
                StaleLeases = staleLeases,
                RejectedInvalid = rejectedInvalid
            };
            foreach (LanePeer peer in ring)
            {
                if (peer.Released)
                    snapshot.ReleasedPeerCount++;
            }

            snapshot.Control = ClassSnapshot(ControlIndex);
            snapshot.Gameplay = ClassSnapshot(GameplayIndex);
            snapshot.Bulk = ClassSnapshot(BulkIndex);
            return snapshot;
        }

        private ReliableLaneClassSnapshot ClassSnapshot(int index)
        {
            return new ReliableLaneClassSnapshot
            {
                QueuedMessages = totalMessages[index],
                QueuedBytes = totalBytes[index],
                Accepted = counters[index, CounterAccepted],
                AcceptedBytes = counters[index, CounterAcceptedBytes],
                Sent = counters[index, CounterSent],
                SentBytes = counters[index, CounterSentBytes],
                Deferred = counters[index, CounterDeferred],
                Cancelled = counters[index, CounterCancelled],
                CancelledBytes = counters[index, CounterCancelledBytes],
                TimedOut = counters[index, CounterTimedOut],
                TimedOutBytes = counters[index, CounterTimedOutBytes],
                Rejected = counters[index, CounterRejected]
            };
        }

        private ReliableAdmission Refuse(int index, ReliableAdmission reason)
        {
            Count(index, CounterRejected, 1L);
            return reason;
        }

        private void Count(int index, int counter, long amount)
        {
            counters[index, counter] =
                ReliableSendCounters.Add(counters[index, counter], amount);
        }

        private double Advance(double now)
        {
            if (now > clock)
                clock = now;
            return clock;
        }

        private void ExpireDue(double now)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                LanePeer peer = ring[i];
                while (peer.Ordered.Count > 0 &&
                       peer.Ordered.First.Value.Deadline <= now)
                {
                    LaneEntry entry = peer.Ordered.First.Value;
                    peer.Ordered.RemoveFirst();
                    TimeOut(peer, entry);
                }

                while (peer.Bulk.Count > 0 && peer.Bulk.Peek().Deadline <= now)
                    TimeOut(peer, peer.Bulk.Dequeue());
            }

            for (int i = ring.Count - 1; i >= 0; i--)
            {
                if (ring[i].Released && ring[i].Count == 0)
                    RemoveAt(i);
            }
        }

        private void TimeOut(LanePeer peer, LaneEntry entry)
        {
            Forget(peer, entry);
            Count(entry.ClassIndex, CounterTimedOut, 1L);
            Count(entry.ClassIndex, CounterTimedOutBytes, entry.Bytes);
            expired.Add(entry.Item);
        }

        private void CancelEntry(LanePeer peer, LaneEntry entry, List<T> into)
        {
            Forget(peer, entry);
            Count(entry.ClassIndex, CounterCancelled, 1L);
            Count(entry.ClassIndex, CounterCancelledBytes, entry.Bytes);
            if (into != null)
                into.Add(entry.Item);
        }

        private void Forget(LanePeer peer, LaneEntry entry)
        {
            int index = entry.ClassIndex;
            peer.QueuedMessages[index]--;
            peer.QueuedBytes[index] -= entry.Bytes;
            totalMessages[index]--;
            totalBytes[index] -= entry.Bytes;
        }

        private static void RemoveHead(LanePeer peer, LaneEntry entry)
        {
            if (entry.IsBulk)
                peer.Bulk.Dequeue();
            else
                peer.Ordered.RemoveFirst();
        }

        private static void ClearHold(LanePeer peer, bool bulk)
        {
            if (bulk)
                peer.BulkHeldUntil = double.NegativeInfinity;
            else
                peer.OrderedHeldUntil = double.NegativeInfinity;
        }

        private void RemoveIfDrained(LanePeer peer)
        {
            if (!peer.Released || peer.Count > 0)
                return;
            int position = ring.IndexOf(peer);
            if (position >= 0)
                RemoveAt(position);
        }

        private void RemoveAt(int position)
        {
            LanePeer peer = ring[position];
            ring.RemoveAt(position);
            peers.Remove(peer.Peer);
            peer.Gone = true;
            if (position < cursor)
                cursor--;
            if (cursor >= ring.Count)
                cursor = 0;
        }

        private bool IsCurrent(Lease lease)
        {
            LanePeer owner = lease.Owner;
            LaneEntry head = lease.Head;
            if (owner == null || head == null || owner.Gone)
                return false;
            if (head.IsBulk)
                return owner.Bulk.Count > 0 && ReferenceEquals(owner.Bulk.Peek(), head);
            return owner.Ordered.Count > 0 &&
                ReferenceEquals(owner.Ordered.First.Value, head);
        }

        private static bool IsFinite(double value) =>
            !double.IsNaN(value) && !double.IsInfinity(value);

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
                    return -1;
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
    }
}
