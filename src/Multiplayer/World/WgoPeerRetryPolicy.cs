using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Host-side retry rules for WGO publications (slice d-wgo4). Pure logic: no Steam and no Unity, so the
    // portable suite tests the same code the sync component runs.
    public static class WgoPeerRetryPolicy
    {
        // Keys one refused peer may be owed. Past this bound the peer's keys are dropped and it waits for
        // the next reconciliation, which is a full publication and carries every retained object.
        public const int MaxKeysPerPeer = 256;

        // The host reconciles the campaign-global WGO baseline at most this often while a remote peer is
        // admitted. A departure asks for one sooner, but never closer than the minimum spacing.
        public const float ReconcileIntervalSeconds = 120f;
        public const float ReconcileMinIntervalSeconds = 30f;

        // True when a reconciling full publication is due. Without an admitted remote peer nothing is due,
        // so a single-player session never sends one.
        public static bool IsBaselineCadenceDue(bool hasRemotePeers, float now, float lastReconcileAt, bool departureRequested)
        {
            if (!hasRemotePeers) return false;
            float wait = departureRequested ? ReconcileMinIntervalSeconds : ReconcileIntervalSeconds;
            return now - lastReconcileAt >= wait;
        }
    }

    // Per-peer keys that a refused publication still owes a peer. A peer keeps its keys until a publication
    // is accepted for it. The queue is keyed by Steam id and is bounded per peer.
    public sealed class WgoPeerRetryQueue
    {
        private sealed class PeerRetry
        {
            public readonly HashSet<string> Keys = new HashSet<string>(StringComparer.Ordinal);
            public uint FirstSequence;
        }

        private readonly int maxKeysPerPeer;
        private readonly Dictionary<ulong, PeerRetry> peers = new Dictionary<ulong, PeerRetry>();
        private bool fullRequired;

        public WgoPeerRetryQueue(int maxKeysPerPeer)
        {
            if (maxKeysPerPeer <= 0) throw new ArgumentOutOfRangeException(nameof(maxKeysPerPeer));
            this.maxKeysPerPeer = maxKeysPerPeer;
        }

        public int PeerCount => peers.Count;
        public bool HasWork => peers.Count > 0;

        // Set when a peer overflowed on a delta. The next publication must be full, because its keys were dropped.
        public bool FullRequired => fullRequired;

        public bool Contains(ulong peer) => peers.ContainsKey(peer);

        // A publication at this sequence was refused by the peer. Its keys are kept for that peer. A
        // full publication that overflows is not forced again: the next reconciliation covers it.
        // Returns false when the peer's keys were dropped on overflow.
        public bool NoteRefused(ulong peer, uint sequence, IEnumerable<string> keys, bool publicationWasFull)
        {
            if (peer == 0UL || keys == null) return false;
            if (!peers.TryGetValue(peer, out PeerRetry retry))
            {
                retry = new PeerRetry { FirstSequence = sequence };
                peers[peer] = retry;
            }
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                retry.Keys.Add(key);
                if (retry.Keys.Count <= maxKeysPerPeer) continue;
                peers.Remove(peer);
                if (!publicationWasFull) fullRequired = true;
                return false;
            }
            return true;
        }

        // A publication was accepted for the peer, so the peer no longer owes anything.
        public void NoteAccepted(ulong peer) => peers.Remove(peer);

        // The peer left: its keys are released with it.
        public void Release(ulong peer) => peers.Remove(peer);

        // Drops every peer that is no longer admitted. A departure can race a publication's refusal.
        public void PruneTo(IEnumerable<ulong> admitted)
        {
            var keep = new HashSet<ulong>(admitted ?? new ulong[0]);
            var stale = new List<ulong>();
            foreach (ulong peer in peers.Keys)
                if (!keep.Contains(peer)) stale.Add(peer);
            for (int i = 0; i < stale.Count; i++) peers.Remove(stale[i]);
        }

        public void ClearFullRequired() => fullRequired = false;

        // Teardown: a new world, a disabled sync, or a new session.
        public void Clear()
        {
            peers.Clear();
            fullRequired = false;
        }

        // Every key any peer is owed, for the next publication to carry.
        public void CopyKeys(ISet<string> into)
        {
            foreach (PeerRetry retry in peers.Values)
                foreach (string key in retry.Keys)
                    into.Add(key);
        }

        // The peers whose oldest refused publication is the given sequence.
        public void CopyPeersFirstRefusedAt(uint sequence, List<ulong> into)
        {
            foreach (KeyValuePair<ulong, PeerRetry> entry in peers)
                if (entry.Value.FirstSequence == sequence) into.Add(entry.Key);
        }
    }

    // The newest publication's exact envelope bytes, kept so a retry resends them without serializing again.
    // Immutable once stored. Any newer publication, or a different session, invalidates it.
    public sealed class WgoRetainedPublication
    {
        private bool held;
        private uint sequence;
        private string sessionKey;
        private byte[] envelope;

        public int StoreCount { get; private set; }
        public int ReuseCount { get; private set; }

        public void Retain(uint publicationSequence, string session, byte[] exactEnvelope)
        {
            if (exactEnvelope == null || string.IsNullOrEmpty(session)) { Invalidate(); return; }
            held = true;
            sequence = publicationSequence;
            sessionKey = session;
            envelope = exactEnvelope;
            StoreCount++;
        }

        // Returns the stored bytes only for the exact revision and session they were stored for.
        public bool TryReuse(uint publicationSequence, string session, out byte[] exactEnvelope)
        {
            exactEnvelope = null;
            if (!held || publicationSequence != sequence || session != sessionKey) return false;
            exactEnvelope = envelope;
            ReuseCount++;
            return true;
        }

        public void Invalidate()
        {
            held = false;
            sequence = 0U;
            sessionKey = null;
            envelope = null;
        }
    }
}
