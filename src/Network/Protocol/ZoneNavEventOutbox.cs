using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    internal enum ZoneNavOutboxAppendResult { Owned, Rejected, Faulted }

    // Owns historical event frames after the external native/session admission
    // proof. It neither invokes leases nor sends/replays anything. Only the
    // current head may retire, after the transport owns that exact frame.
    // Faults are retained barriers: later navigation must not overtake a lost
    // operation merely because its frame is no longer dispatchable.
    internal sealed class ZoneNavEventOutbox
    {
        internal const int MaxPeers = 3;
        internal const int MaxFramesPerPeer = 64;
        internal const int MaxBytesPerPeer = 512 * 1024;
        internal const int MaxFrameBytes = 256 * 1024;

        private readonly Dictionary<ulong, Stream> streams = new Dictionary<ulong, Stream>();

        private sealed class Stream
        {
            internal readonly ulong Peer;
            internal readonly object Lifetime;
            internal readonly Queue<Entry> Pending = new Queue<Entry>();
            internal int Bytes;
            internal bool Faulted, HasSequence;
            internal uint LastOwnedSequence;
            internal Stream(ulong peer, object lifetime) { Peer = peer; Lifetime = lifetime; }
        }

        internal sealed class Entry
        {
            internal readonly object Owner;
            private readonly byte[] frame;
            internal ulong Peer { get; }
            internal object Lifetime { get; }
            internal uint Sequence { get; }
            internal Func<bool> HistoricalLease { get; }
            internal int FrameLength => frame.Length;
            internal Entry(object owner, ulong peer, object lifetime, uint sequence, byte[] frame, Func<bool> historicalLease)
            {
                Owner = owner;
                Peer = peer;
                Lifetime = lifetime;
                Sequence = sequence;
                this.frame = (byte[])frame.Clone();
                HistoricalLease = historicalLease;
            }
            internal byte[] CopyFrame() => (byte[])frame.Clone();
            internal bool MatchesFrame(byte[] other) => SameBytes(frame, other);
        }

        // The caller has already sealed its complete original-result proof.
        // No lease, native, network, logger or caller callback runs in Append.
        // A same-sequence pending byte-identical record is already owned: keep
        // its ORIGINAL lease/token. Contradictory or otherwise backward records
        // fault the stream rather than renumbering/coalescing native operations.
        internal ZoneNavOutboxAppendResult Append(ulong peer, object lifetime, uint sequence,
            byte[] frame, Func<bool> historicalLease)
        {
            if (peer == 0 || lifetime == null) return ZoneNavOutboxAppendResult.Rejected;
            if (!streams.TryGetValue(peer, out var stream))
            {
                if (streams.Count >= MaxPeers) return ZoneNavOutboxAppendResult.Rejected;
                stream = new Stream(peer, lifetime);
                streams.Add(peer, stream);
            }
            else if (!ReferenceEquals(stream.Lifetime, lifetime))
            {
                // Explicit connection-lifetime replacement discards the old
                // incarnation's backlog/fault; it must never rebind old entries.
                stream = new Stream(peer, lifetime);
                streams[peer] = stream;
            }
            if (stream.Faulted) return ZoneNavOutboxAppendResult.Faulted;
            if (frame == null || frame.Length == 0 || frame.Length > MaxFrameBytes || historicalLease == null)
                return FaultStream(stream);
            foreach (Entry pending in stream.Pending)
                if (pending.Sequence == sequence)
                    return pending.MatchesFrame(frame) ? ZoneNavOutboxAppendResult.Owned : FaultStream(stream);
            if ((stream.HasSequence && sequence <= stream.LastOwnedSequence) ||
                stream.Pending.Count >= MaxFramesPerPeer || stream.Bytes > MaxBytesPerPeer - frame.Length)
                return FaultStream(stream);
            try
            {
                var entry = new Entry(stream, peer, lifetime, sequence, frame, historicalLease);
                stream.Pending.Enqueue(entry);
                stream.Bytes += frame.Length;
                stream.LastOwnedSequence = sequence;
                stream.HasSequence = true;
                return ZoneNavOutboxAppendResult.Owned;
            }
            catch (Exception)
            {
                // Once this identifiable stream misses an operation, retain its
                // barrier instead of admitting newer traffic after allocation failure.
                return FaultStream(stream);
            }
        }

        internal bool TryPeek(ulong peer, out Entry entry)
        {
            entry = null;
            if (!streams.TryGetValue(peer, out var stream) || stream.Faulted || stream.Pending.Count == 0) return false;
            entry = stream.Pending.Peek();
            return true;
        }

        internal bool IsHead(Entry entry) => entry != null &&
            streams.TryGetValue(entry.Peer, out var stream) && ReferenceEquals(stream, entry.Owner) &&
            !stream.Faulted && stream.Pending.Count != 0 && ReferenceEquals(stream.Pending.Peek(), entry);

        internal bool Retire(Entry entry)
        {
            if (!IsHead(entry)) return false;
            Stream stream = (Stream)entry.Owner;
            stream.Pending.Dequeue();
            stream.Bytes -= entry.FrameLength;
            // Keep the sequence high-water mark even when empty. RemovePeer,
            // Clear or an explicit new lifetime is required to reset a stream.
            return true;
        }

        internal bool Fault(Entry entry)
        {
            if (!IsHead(entry)) return false;
            FaultStream((Stream)entry.Owner);
            return true;
        }

        internal bool FaultPeer(ulong peer, object lifetime)
        {
            if (peer == 0 || lifetime == null) return false;
            if (streams.TryGetValue(peer, out var stream))
            {
                // An old drain callback cannot fault a replacement connection.
                if (!ReferenceEquals(stream.Lifetime, lifetime)) return false;
            }
            else
            {
                if (streams.Count >= MaxPeers) return false;
                stream = new Stream(peer, lifetime);
                streams.Add(peer, stream);
            }
            FaultStream(stream);
            return true;
        }

        private static ZoneNavOutboxAppendResult FaultStream(Stream stream)
        {
            stream.Faulted = true;
            // A fault is not retryable within this incarnation. Release owned
            // payload/lease references, but retain an explicit tombstone so no
            // later event or baseline can silently pass the missing operation.
            stream.Pending.Clear();
            stream.Bytes = 0;
            return ZoneNavOutboxAppendResult.Faulted;
        }

        internal bool HasPending(ulong peer) => streams.TryGetValue(peer, out var stream) &&
            (stream.Faulted || stream.Pending.Count != 0);
        internal bool IsFaulted(ulong peer) => streams.TryGetValue(peer, out var stream) && stream.Faulted;
        internal int PendingCount(ulong peer) => streams.TryGetValue(peer, out var stream) ? stream.Pending.Count : 0;
        internal int PendingBytes(ulong peer) => streams.TryGetValue(peer, out var stream) ? stream.Bytes : 0;
        internal bool HasAny
        {
            get
            {
                foreach (Stream stream in streams.Values)
                    if (stream.Faulted || stream.Pending.Count != 0) return true;
                return false;
            }
        }

        // Snapshot only pending/faulted peers; empty sequence-history entries do
        // not cause an idle drain scan. Returned storage is owned by the caller.
        internal ulong[] GetPeers()
        {
            var peers = new List<ulong>(streams.Count);
            foreach (Stream stream in streams.Values)
                if (stream.Faulted || stream.Pending.Count != 0) peers.Add(stream.Peer);
            peers.Sort();
            return peers.ToArray();
        }

        internal void RemovePeer(ulong peer) { streams.Remove(peer); }
        internal bool RemovePeer(ulong peer, object lifetime)
        {
            if (!streams.TryGetValue(peer, out var stream) || !ReferenceEquals(stream.Lifetime, lifetime)) return false;
            return streams.Remove(peer);
        }
        internal void Clear() { streams.Clear(); }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }
}
