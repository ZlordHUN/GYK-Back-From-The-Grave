using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Per-peer liveness episodes: when evidence last arrived from a peer and what
    /// was last reported for it.
    ///
    /// A transition is reported once. A peer that stays silent keeps its reported
    /// state, so a hung session produces one warning and one escalation rather than
    /// one per frame, while the first packet after a silence reports the recovery.
    /// A Steam-reported session failure reports through the same state machine, so
    /// a failure followed by silence cannot escalate twice, and a verdict reached
    /// without any traffic from the peer can only get worse until evidence arrives.
    ///
    /// The table holds one entry per current lobby member (at most four), is
    /// released per peer on lobby leave, and is cleared with the session; the
    /// capacity guard is a defensive bound that a lobby-sized session cannot reach.
    /// </summary>
    public sealed class PeerLivenessTracker
    {
        /// <summary>Defensive cap; a lobby-sized session tracks at most four peers.</summary>
        public const int MaxTrackedPeers = 16;

        private struct Entry
        {
            public float LastEvidenceAt;
            public PeerLiveness Reported;

            /// <summary>
            /// Whether this episode was opened by real traffic. An episode opened by
            /// a Steam session failure has heard nothing from the peer, so its verdict
            /// can only get worse until evidence arrives — otherwise the very next
            /// evaluation would read the fresh entry as "recovered".
            /// </summary>
            public bool HasEvidence;
        }

        private readonly Dictionary<ulong, Entry> peers = new Dictionary<ulong, Entry>();

        /// <summary>Number of tracked peers, for diagnostics and tests.</summary>
        public int Count => peers.Count;

        /// <summary>Start the silence clock when a channel commits, even if no
        /// application message has been delivered. Repeated ticks do not reset it.</summary>
        public void EnsureMonitoring(ulong peerId, float now)
        {
            if (peerId == 0UL || float.IsNaN(now) || float.IsInfinity(now) || peers.ContainsKey(peerId))
                return;
            EvictOldestIfFull();
            peers[peerId] = new Entry { LastEvidenceAt = now, Reported = PeerLiveness.Live };
        }

        /// <summary>
        /// Record evidence of life: a validated current-session transport frame.
        /// The reported state is deliberately left alone so the next evaluation
        /// reports the recovery once.
        /// </summary>
        public void Observe(ulong peerId, float now)
        {
            if (peerId == 0UL || float.IsNaN(now) || float.IsInfinity(now))
                return;

            if (peers.TryGetValue(peerId, out Entry entry))
            {
                // The transport timestamp is sampled each frame. Reading the same
                // pre-failure evidence again is not a recovery or a new heartbeat.
                if (now <= entry.LastEvidenceAt)
                    return;
                entry.LastEvidenceAt = now;
                entry.HasEvidence = true;
                peers[peerId] = entry;
                return;
            }

            EvictOldestIfFull();
            peers[peerId] = new Entry
            {
                LastEvidenceAt = now,
                Reported = PeerLiveness.Live,
                HasEvidence = true
            };
        }

        /// <summary>
        /// Evaluate one peer and report only when its state changed, so a caller can
        /// log and escalate exactly once per episode. False for an unknown or null
        /// peer, which has no episode to judge.
        /// </summary>
        public bool TryEvaluate(
            ulong peerId,
            float now,
            bool stalledDelivery,
            out PeerLiveness state,
            out float silenceSeconds)
        {
            state = PeerLiveness.Live;
            silenceSeconds = 0f;
            if (peerId == 0UL || !peers.TryGetValue(peerId, out Entry entry))
                return false;

            silenceSeconds = now - entry.LastEvidenceAt;
            PeerLiveness next = PeerLivenessPolicy.Evaluate(silenceSeconds, stalledDelivery);
            if (!entry.HasEvidence && next < entry.Reported)
            {
                // A verdict about a peer we have heard nothing from cannot improve;
                // only real evidence clears a session-failure report.
                next = entry.Reported;
            }

            if (next == entry.Reported)
                return false;

            entry.Reported = next;
            peers[peerId] = entry;
            state = next;
            return true;
        }

        /// <summary>
        /// Report a Steam P2P session failure through the same episode state. A
        /// terminal failure reports loss immediately; a timeout only degrades, arms
        /// the silence clock and lets the deadline decide if the peer comes back.
        /// </summary>
        public bool ReportSessionFailure(ulong peerId, float now, bool terminal, out PeerLiveness state)
        {
            state = PeerLiveness.Live;
            if (peerId == 0UL)
                return false;

            PeerLiveness target = terminal ? PeerLiveness.Lost : PeerLiveness.Degraded;
            if (!peers.TryGetValue(peerId, out Entry entry))
            {
                EvictOldestIfFull();
                entry = new Entry
                {
                    LastEvidenceAt = now,
                    Reported = PeerLiveness.Live,
                    HasEvidence = false
                };
            }
            else if (entry.Reported == PeerLiveness.Lost ||
                (!terminal && entry.Reported == PeerLiveness.Degraded))
            {
                // Already reported at this level or worse; a repeat would be noise.
                return false;
            }

            entry.Reported = target;
            entry.HasEvidence = false;
            // An already-observed frame cannot heal this callback on the next tick.
            entry.LastEvidenceAt = System.Math.Max(entry.LastEvidenceAt, now);
            peers[peerId] = entry;
            state = target;
            return true;
        }

        /// <summary>Drop one peer's episode (lobby leave, or a session that ended).</summary>
        public void Forget(ulong peerId)
        {
            if (peerId != 0UL)
                peers.Remove(peerId);
        }

        /// <summary>Drop every episode (session teardown).</summary>
        public void Clear() => peers.Clear();

        /// <summary>The state last reported for a peer, if it has an episode.</summary>
        public bool TryGetReportedState(ulong peerId, out PeerLiveness state)
        {
            if (peers.TryGetValue(peerId, out Entry entry))
            {
                state = entry.Reported;
                return true;
            }

            state = PeerLiveness.Live;
            return false;
        }

        private void EvictOldestIfFull()
        {
            if (peers.Count < MaxTrackedPeers)
                return;

            ulong oldest = 0UL;
            float oldestAt = float.MaxValue;
            foreach (KeyValuePair<ulong, Entry> pair in peers)
            {
                if (pair.Value.LastEvidenceAt <= oldestAt)
                {
                    oldestAt = pair.Value.LastEvidenceAt;
                    oldest = pair.Key;
                }
            }

            if (oldest != 0UL)
                peers.Remove(oldest);
        }
    }
}
