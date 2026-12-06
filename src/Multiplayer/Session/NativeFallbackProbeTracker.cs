using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Per-peer probe bookkeeping for the native fallback route: which probes we
    /// sent and have not had answered, the newest probe we accepted from the
    /// peer, and any loading hold the peer declared.
    ///
    /// The tracker turns probe traffic into the two facts the liveness ladder
    /// needs — when unexplained silence began, and whether only our direction is
    /// failing — and feeds them to the existing <see cref="PeerLivenessTracker"/>
    /// through <see cref="TryEvaluate"/>. Probe silence and platform session
    /// failures therefore share one episode per peer and each transition is
    /// reported once, on either route.
    ///
    /// What counts, and why:
    /// <list type="bullet">
    /// <item>An answer counts only if it names a probe that is still outstanding
    /// for that same peer, and only once. The identifier is chosen by the caller
    /// from a fresh unpredictable value, so a peer cannot answer a probe it never
    /// received, and a recorded answer cannot be replayed.</item>
    /// <item>An inbound probe counts only if its sequence number is higher than
    /// every one accepted before, so a replayed or reordered probe is neither
    /// evidence nor a reason to answer.</item>
    /// <item>A loading hold excuses silence until it runs out, at most once
    /// between two probes that declare ordinary play. A peer that only ever
    /// repeated the hold would otherwise never be judged.</item>
    /// </list>
    ///
    /// The caller authenticates first. It passes a peer only after it has
    /// established the sender, checked current lobby membership and matched the
    /// frame's lobby and session epoch; the tracker never creates an entry from
    /// traffic. Entries are created by <see cref="Begin"/> alone, the table
    /// refuses a peer beyond <see cref="MaxTrackedPeers"/> instead of evicting a
    /// live one, and each entry holds a fixed number of outstanding probes, so
    /// nothing a peer sends can grow this state.
    ///
    /// Main-thread state: it reads no clock, writes no log and calls nothing
    /// back. Every time is caller-supplied real-time seconds, and a refused time
    /// (non-finite or negative) changes nothing.
    /// </summary>
    public sealed class NativeFallbackProbeTracker
    {
        /// <summary>Defensive cap; a lobby-sized session tracks at most three remote peers.</summary>
        public const int MaxTrackedPeers = 16;

        private struct OutstandingProbe
        {
            public ulong Id;
            public float SentAt;
        }

        private sealed class ProbeState
        {
            // Zero means the sequence space is spent; nothing is issued after that.
            public uint NextSequence = 1U;

            // Ring in send order: the entry at Head is the oldest unanswered probe.
            public readonly OutstandingProbe[] Outstanding =
                new OutstandingProbe[NativeFallbackHealthPolicy.MaxOutstandingProbes];
            public int Head;
            public int Count;

            // NaN means "none" for every clock below.
            public float ObservedSince;
            public float LastProbeSentAt = float.NaN;
            public float UnansweredSince = float.NaN;
            public float LastRoundTripAt = float.NaN;
            public float LastInboundAt = float.NaN;

            // Survives an observation restart on purpose: forgetting it would
            // let a probe recorded before the restart count again.
            public uint HighestInboundSequence;

            public float HoldUntil = float.NaN;
            public bool HoldConsumed;

            // The observation window moved forward without evidence, so the
            // shared episode has to restart with it at the next judgement.
            public bool EpisodeRestartPending;
        }

        private readonly Dictionary<ulong, ProbeState> peers = new Dictionary<ulong, ProbeState>();

        /// <summary>Number of tracked peers, for diagnostics and tests.</summary>
        public int Count => peers.Count;

        /// <summary>Whether this peer has an entry.</summary>
        public bool IsTracked(ulong peerId) => peerId != 0UL && peers.ContainsKey(peerId);

        /// <summary>
        /// Start observing a peer whose native route has committed. True when the
        /// peer is tracked afterwards. Repeating the call changes nothing, so it
        /// can run every frame without restarting a clock, a sequence or a hold.
        /// A full table refuses the peer: it is then simply not judged by
        /// probes, which is today's behaviour, rather than costing a live peer
        /// its record.
        /// </summary>
        public bool Begin(ulong peerId, float now)
        {
            if (peerId == 0UL)
                return false;
            if (peers.ContainsKey(peerId))
                return true;
            if (!NativeFallbackHealthPolicy.IsUsableTime(now) || peers.Count >= MaxTrackedPeers)
                return false;

            peers.Add(peerId, new ProbeState { ObservedSince = now });
            return true;
        }

        /// <summary>
        /// Issue the next periodic probe if one is due. The caller supplies a
        /// fresh, unpredictable, non-zero identifier and sends the returned
        /// sequence with it. Nothing is issued while the peer's declared hold is
        /// active: a peer blocked in a load cannot answer, and the unanswered
        /// probes would read as a failing direction the moment it came back.
        /// </summary>
        public bool TryIssueProbe(ulong peerId, float now, ulong freshNonzeroId, out uint sequence)
        {
            return Issue(peerId, now, freshNonzeroId, true, out sequence);
        }

        /// <summary>
        /// Whether <see cref="TryIssueProbe"/> would issue a periodic probe now,
        /// so a caller can draw a fresh identifier only when one is due. Reading
        /// it changes nothing.
        /// </summary>
        public bool IsProbeDue(ulong peerId, float now)
        {
            return NativeFallbackHealthPolicy.IsUsableTime(now) &&
                TryGet(peerId, out ProbeState state) &&
                !IsHoldActive(state, now) &&
                NativeFallbackHealthPolicy.IsProbeDue(state.LastProbeSentAt, now);
        }

        /// <summary>
        /// Issue a probe now, regardless of the cadence and of the peer's own
        /// hold. This is for the one statement that cannot wait for the next
        /// interval: announcing our own loading hold immediately before we stop
        /// servicing packets. Only local code can call it, so it is not a way for
        /// a peer to make us send.
        /// </summary>
        public bool TryIssueUrgentProbe(ulong peerId, float now, ulong freshNonzeroId, out uint sequence)
        {
            return Issue(peerId, now, freshNonzeroId, false, out sequence);
        }

        private bool Issue(
            ulong peerId,
            float now,
            ulong freshNonzeroId,
            bool periodic,
            out uint sequence)
        {
            sequence = 0U;
            if (freshNonzeroId == 0UL ||
                !NativeFallbackHealthPolicy.IsUsableTime(now) ||
                !TryGet(peerId, out ProbeState state))
            {
                return false;
            }

            if (periodic &&
                (IsHoldActive(state, now) ||
                    !NativeFallbackHealthPolicy.IsProbeDue(state.LastProbeSentAt, now)))
            {
                return false;
            }

            // A repeated identifier would let one answer stand for two probes.
            if (state.NextSequence == 0U || IndexOfOutstanding(state, freshNonzeroId) >= 0)
                return false;

            int capacity = state.Outstanding.Length;
            if (state.Count == capacity)
            {
                // The oldest probe has waited through the whole ring; an answer
                // to it could only prove a moment that no longer matters.
                state.Outstanding[state.Head] = default(OutstandingProbe);
                state.Head = (state.Head + 1) % capacity;
                state.Count--;
            }

            state.Outstanding[(state.Head + state.Count) % capacity] =
                new OutstandingProbe { Id = freshNonzeroId, SentAt = now };
            state.Count++;

            sequence = state.NextSequence;
            state.NextSequence = sequence == uint.MaxValue ? 0U : sequence + 1U;
            state.LastProbeSentAt = now;
            if (float.IsNaN(state.UnansweredSince))
                state.UnansweredSince = now;
            return true;
        }

        /// <summary>
        /// Record the peer's answer to one of our probes. True only for an
        /// identifier that is outstanding for this peer, and only the first time.
        /// The answer also retires every older probe: an answer to one of those
        /// could only prove an earlier moment than this one already has.
        /// </summary>
        public bool ObserveAck(ulong peerId, ulong probeId, float now, out float roundTripSeconds)
        {
            roundTripSeconds = 0f;
            if (probeId == 0UL ||
                !NativeFallbackHealthPolicy.IsUsableTime(now) ||
                !TryGet(peerId, out ProbeState state))
            {
                return false;
            }

            int offset = IndexOfOutstanding(state, probeId);
            if (offset < 0)
                return false;

            int capacity = state.Outstanding.Length;
            float sentAt = state.Outstanding[(state.Head + offset) % capacity].SentAt;
            // An answer cannot precede its question. The probe stays outstanding.
            if (now < sentAt)
                return false;

            for (int i = 0; i <= offset; i++)
                state.Outstanding[(state.Head + i) % capacity] = default(OutstandingProbe);
            state.Head = (state.Head + offset + 1) % capacity;
            state.Count -= offset + 1;
            state.UnansweredSince = state.Count > 0
                ? state.Outstanding[state.Head].SentAt
                : float.NaN;

            if (float.IsNaN(state.LastRoundTripAt) || now > state.LastRoundTripAt)
                state.LastRoundTripAt = now;
            roundTripSeconds = now - sentAt;
            return true;
        }

        /// <summary>
        /// Record a probe from the peer. True when it is fresh, which is also the
        /// only case in which the caller should answer it: answering a replay
        /// would make us a reflector. Everything is checked before anything
        /// changes, so a refused probe does not use up its sequence number.
        ///
        /// A loading hold is armed only when none is active and none has been
        /// used since the peer last declared ordinary play; a hold therefore
        /// cannot be extended or chained. A probe that declares ordinary play
        /// ends an active hold at once, because the peer has just said it is
        /// answering again.
        /// </summary>
        public bool ObserveProbe(
            ulong peerId,
            uint sequence,
            PeerHealthPhase phase,
            byte holdSeconds,
            float now)
        {
            if (sequence == 0U ||
                !NativeFallbackHealthPolicy.IsUsableTime(now) ||
                !TryGet(peerId, out ProbeState state) ||
                !NativeFallbackHealthPolicy.IsValidDeclaration(phase, holdSeconds) ||
                sequence <= state.HighestInboundSequence)
            {
                return false;
            }

            state.HighestInboundSequence = sequence;
            if (float.IsNaN(state.LastInboundAt) || now > state.LastInboundAt)
                state.LastInboundAt = now;

            if (phase == PeerHealthPhase.Gameplay)
            {
                state.HoldUntil = float.NaN;
                state.HoldConsumed = false;
            }
            else if (!state.HoldConsumed && !IsHoldActive(state, now))
            {
                state.HoldUntil = now + NativeFallbackHealthPolicy.HoldDurationSeconds(holdSeconds);
                state.HoldConsumed = true;
                state.EpisodeRestartPending = true;
                // The peer is about to stop answering. Probes still in flight
                // would otherwise look like a failing direction when it returns.
                ClearOutstanding(state);
            }

            return true;
        }

        /// <summary>
        /// The peer's health right now. Reading it changes nothing. An unknown
        /// peer and a refused time both yield the unmonitored sample.
        /// </summary>
        public NativeHealthSample Sample(ulong peerId, float now)
        {
            if (!NativeFallbackHealthPolicy.IsUsableTime(now) ||
                !TryGet(peerId, out ProbeState state))
            {
                return default(NativeHealthSample);
            }

            bool holdActive = IsHoldActive(state, now);
            float observedSince = state.ObservedSince;
            // A hold that ran out explains the silence up to its end and no
            // further: the normal deadlines start there.
            if (!holdActive && !float.IsNaN(state.HoldUntil) && state.HoldUntil > observedSince)
                observedSince = state.HoldUntil;

            bool hasEvidence = false;
            float lastEvidenceAt = 0f;
            if (!float.IsNaN(state.LastRoundTripAt))
            {
                hasEvidence = true;
                lastEvidenceAt = state.LastRoundTripAt;
            }

            if (!float.IsNaN(state.LastInboundAt) &&
                (!hasEvidence || state.LastInboundAt > lastEvidenceAt))
            {
                hasEvidence = true;
                lastEvidenceAt = state.LastInboundAt;
            }

            bool stalled = !holdActive && NativeFallbackHealthPolicy.IsOutboundOnlyStalled(
                state.LastInboundAt,
                state.UnansweredSince,
                now);

            return new NativeHealthSample(
                true,
                hasEvidence,
                lastEvidenceAt,
                observedSince,
                stalled,
                holdActive,
                holdActive ? state.HoldUntil : 0f,
                state.Count);
        }

        /// <summary>
        /// Judge one peer through the shared episode table and report only a
        /// change, so the caller logs and escalates once per episode exactly as
        /// it does for a committed channel.
        ///
        /// Inside a declared hold nothing is judged and the episode is left as it
        /// was. When the observation window has moved forward with nothing heard
        /// since — observation was restarted after a local stall, or a hold ran
        /// out in silence — the episode's deadline restarts at the start of that
        /// window, and nothing else about it changes. The start of a window is
        /// not handed over as evidence, and a state already reported is carried
        /// into the new window as it was: nothing was heard then, and evidence is
        /// the only thing allowed to clear a reported failure. Dropping the
        /// reported state instead would report the same degradation twice, and
        /// would swallow the recovery report when the peer then answers.
        /// </summary>
        public bool TryEvaluate(
            PeerLivenessTracker episodes,
            ulong peerId,
            float now,
            out PeerLiveness state,
            out float silenceSeconds,
            out bool outboundOnlyStalled)
        {
            state = PeerLiveness.Live;
            silenceSeconds = 0f;
            outboundOnlyStalled = false;
            if (episodes == null ||
                !NativeFallbackHealthPolicy.IsUsableTime(now) ||
                !TryGet(peerId, out ProbeState probe))
            {
                return false;
            }

            NativeHealthSample sample = Sample(peerId, now);
            if (sample.HoldActive)
                return false;

            if (probe.EpisodeRestartPending)
            {
                probe.EpisodeRestartPending = false;
                if (!sample.HasEvidence || sample.LastEvidenceAt < sample.ObservedSince)
                {
                    bool hadEpisode = episodes.TryGetReportedState(peerId, out PeerLiveness reported);
                    episodes.Forget(peerId);
                    episodes.EnsureMonitoring(peerId, sample.ObservedSince);
                    if (hadEpisode && reported != PeerLiveness.Live)
                    {
                        // Re-enter the failure the peer was already reported in,
                        // dated at the window start and marked as unheard, so only
                        // traffic from inside the new window can report it live.
                        episodes.ReportSessionFailure(
                            peerId,
                            sample.ObservedSince,
                            reported == PeerLiveness.Lost,
                            out _);
                    }
                }
            }

            // If the episode table was cleared by its owner, the peer gets a fresh
            // allowance from now rather than being blamed for an old window.
            episodes.EnsureMonitoring(peerId, now);
            if (sample.HasEvidence)
                episodes.Observe(peerId, sample.LastEvidenceAt);

            outboundOnlyStalled = sample.OutboundOnlyStalled;
            return episodes.TryEvaluate(
                peerId,
                now,
                sample.OutboundOnlyStalled,
                out state,
                out silenceSeconds);
        }

        /// <summary>
        /// Our own update loop stopped for a while (a blocking load, a suspend),
        /// so we observed nobody. Every peer gets a fresh window from
        /// <paramref name="now"/>: outstanding probes are dropped, because their
        /// answers may have waited in the receive queue and would be stamped with
        /// a time long after they were sent, and the evidence clocks are cleared.
        /// Sequence numbers in both directions and declared holds are kept.
        /// </summary>
        public void RestartObservation(float now)
        {
            if (!NativeFallbackHealthPolicy.IsUsableTime(now))
                return;

            foreach (ProbeState state in peers.Values)
                Restart(state, now);
        }

        /// <summary>
        /// The same fresh window for one peer: one this player starts judging
        /// only now although its entry is older, so the time it went unjudged is
        /// not counted as its silence. Sequence numbers and a declared hold are
        /// kept, as above. An unknown peer and a refused time change nothing.
        /// </summary>
        public void RestartObservation(ulong peerId, float now)
        {
            if (NativeFallbackHealthPolicy.IsUsableTime(now) && TryGet(peerId, out ProbeState state))
                Restart(state, now);
        }

        private static void Restart(ProbeState state, float now)
        {
            ClearOutstanding(state);
            state.LastProbeSentAt = float.NaN;
            state.LastRoundTripAt = float.NaN;
            state.LastInboundAt = float.NaN;
            if (now > state.ObservedSince)
                state.ObservedSince = now;
            state.EpisodeRestartPending = true;
        }

        /// <summary>
        /// Drop one peer (lobby leave, kick or loss). A peer that is tracked again
        /// later starts from nothing, so a restarted rejoiner's first sequence
        /// number is not refused against its previous process's last one.
        /// </summary>
        public void Forget(ulong peerId)
        {
            if (peerId != 0UL)
                peers.Remove(peerId);
        }

        /// <summary>Drop every peer (session start or teardown).</summary>
        public void Clear() => peers.Clear();

        private bool TryGet(ulong peerId, out ProbeState state)
        {
            state = null;
            return peerId != 0UL && peers.TryGetValue(peerId, out state);
        }

        private static bool IsHoldActive(ProbeState state, float now)
        {
            return !float.IsNaN(state.HoldUntil) && now < state.HoldUntil;
        }

        /// <summary>Distance from the oldest outstanding probe, or -1.</summary>
        private static int IndexOfOutstanding(ProbeState state, ulong probeId)
        {
            int capacity = state.Outstanding.Length;
            for (int i = 0; i < state.Count; i++)
            {
                if (state.Outstanding[(state.Head + i) % capacity].Id == probeId)
                    return i;
            }

            return -1;
        }

        private static void ClearOutstanding(ProbeState state)
        {
            for (int i = 0; i < state.Outstanding.Length; i++)
                state.Outstanding[i] = default(OutstandingProbe);
            state.Head = 0;
            state.Count = 0;
            state.UnansweredSince = float.NaN;
        }
    }
}
