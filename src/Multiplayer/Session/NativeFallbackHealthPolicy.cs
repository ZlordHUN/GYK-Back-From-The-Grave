namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a peer declares about itself in a health probe. The values are wire
    /// values: a probe frame carries one of them in a single byte.
    /// </summary>
    public enum PeerHealthPhase : byte
    {
        /// <summary>Ordinary play: the peer expects to keep answering.</summary>
        Gameplay = 0,

        /// <summary>
        /// The peer is about to stop servicing packets for a blocking load and
        /// says for how many seconds. Silence inside that window is explained;
        /// silence after it is judged like any other.
        /// </summary>
        LoadingHold = 1
    }

    /// <summary>
    /// One peer's native-route health at one moment, copied out of the probe
    /// tracker. The default value is the unmonitored sample, so a caller that
    /// skips unmonitored peers can never be made to judge with a refused input.
    /// </summary>
    public readonly struct NativeHealthSample
    {
        public NativeHealthSample(
            bool monitored,
            bool hasEvidence,
            float lastEvidenceAt,
            float observedSince,
            bool outboundOnlyStalled,
            bool holdActive,
            float holdUntil,
            int outstandingProbes)
        {
            Monitored = monitored;
            HasEvidence = hasEvidence;
            LastEvidenceAt = lastEvidenceAt;
            ObservedSince = observedSince;
            OutboundOnlyStalled = outboundOnlyStalled;
            HoldActive = holdActive;
            HoldUntil = holdUntil;
            OutstandingProbes = outstandingProbes;
        }

        /// <summary>False for a peer the tracker does not hold, and for a refused time.</summary>
        public bool Monitored { get; }

        /// <summary>
        /// Whether an answer to one of our probes, or a fresh probe from the peer,
        /// was accepted in the current observation window.
        /// </summary>
        public bool HasEvidence { get; }

        /// <summary>
        /// When that evidence last arrived: the later of the last round trip and
        /// the last inbound probe. Meaningful only with <see cref="HasEvidence"/>.
        /// It is real traffic only, so it is safe to hand to the shared episode
        /// table as evidence of life.
        /// </summary>
        public float LastEvidenceAt { get; }

        /// <summary>
        /// When the current observation window began: when the peer was first
        /// tracked, when observation was restarted after a local stall, or when a
        /// declared hold ran out. Silence before this moment is explained, and it
        /// is deliberately not evidence: nothing was heard at that moment.
        /// </summary>
        public float ObservedSince { get; }

        /// <summary>The moment unexplained silence is measured from.</summary>
        public float SilentSince =>
            HasEvidence && LastEvidenceAt > ObservedSince ? LastEvidenceAt : ObservedSince;

        /// <summary>
        /// The peer's probes are still arriving, yet ours have gone unanswered for
        /// <see cref="NativeFallbackHealthPolicy.OneWayAfterSeconds"/>. Only our
        /// direction is failing, so this degrades and never ends a session.
        /// </summary>
        public bool OutboundOnlyStalled { get; }

        /// <summary>The peer declared a loading hold that has not run out yet.</summary>
        public bool HoldActive { get; }

        /// <summary>When the active hold runs out; zero when no hold is active.</summary>
        public float HoldUntil { get; }

        /// <summary>Probes sent and not yet answered, for diagnostics.</summary>
        public int OutstandingProbes { get; }
    }

    /// <summary>
    /// The reviewed constants and predicates of the native-fallback health
    /// contract.
    ///
    /// A committed reliable channel carries a keepalive, so silence there is a
    /// measurement. A peer on the native fallback route has no keepalive, so
    /// without this contract it would never be judged by silence at all: a hung
    /// native-route peer would stay in the session until the platform's own,
    /// much longer, timeout. This contract gives that route its own measurement: a small probe every
    /// <see cref="ProbeIntervalSeconds"/> that the peer answers by echoing an
    /// identifier only the prober knew.
    ///
    /// What the two kinds of evidence prove, and what they do not:
    /// <list type="bullet">
    /// <item>An answer to our own fresh identifier proves that our probe reached
    /// the peer and that its answer reached us, both after the probe was
    /// sent.</item>
    /// <item>A fresh probe from the peer proves that its process is running and
    /// that its direction to us works. It says nothing about our direction to
    /// it.</item>
    /// <item>Neither proves that any gameplay message was applied. Probe health
    /// is transport responsiveness only.</item>
    /// </list>
    ///
    /// The silence thresholds are not repeated here.
    /// <see cref="PeerLivenessPolicy"/> stays the only place that decides them,
    /// so the native route and the committed channel cannot drift apart: no
    /// evidence for the degraded threshold degrades, no evidence for the lost
    /// threshold is loss, and a one-way failure in our direction is degradation
    /// only, exactly like a stalled reliable lane. The peer that cannot hear us
    /// reaches its own lost threshold and ends the session from its side.
    ///
    /// Every input is caller-supplied real-time seconds. Nothing here reads a
    /// clock, so a paused or time-scale-zero game cannot manufacture silence, and
    /// an idle player keeps answering because probes do not depend on gameplay
    /// traffic.
    /// </summary>
    public static class NativeFallbackHealthPolicy
    {
        /// <summary>
        /// Seconds between probes to one peer. The same cadence as the committed
        /// channel's keepalive, so the shared thresholds mean the same number of
        /// missed messages on either route.
        /// </summary>
        public const float ProbeIntervalSeconds = 2f;

        /// <summary>
        /// Unanswered probes remembered per peer. At the probe cadence this spans
        /// the whole lost threshold, so an answer that arrives before a peer would
        /// be declared lost still finds its probe.
        /// </summary>
        public const int MaxOutstandingProbes = 16;

        /// <summary>
        /// How long our probes may go unanswered, while the peer's keep arriving,
        /// before our direction is reported as stalled.
        /// </summary>
        public const float OneWayAfterSeconds = PeerLivenessPolicy.DegradedAfterSeconds;

        /// <summary>
        /// Longest hold a peer can declare. Equal to the running-join attempt
        /// budget: a load that outlasts the attempt has failed anyway, so no
        /// declaration may excuse more silence than that.
        /// </summary>
        public const int MaxDeclaredHoldSeconds = 180;

        /// <summary>
        /// A time this contract will act on. A non-finite or negative time changes
        /// nothing anywhere, so a bad clock reading cannot open, close or extend
        /// an observation.
        /// </summary>
        public static bool IsUsableTime(float seconds)
        {
            return !float.IsNaN(seconds) && !float.IsInfinity(seconds) && seconds >= 0f;
        }

        /// <summary>An undeclared phase value is refused rather than read as play.</summary>
        public static bool IsKnownPhase(PeerHealthPhase phase)
        {
            return phase == PeerHealthPhase.Gameplay || phase == PeerHealthPhase.LoadingHold;
        }

        /// <summary>
        /// Whether a phase and a hold length say one coherent thing. A hold length
        /// outside a loading hold, and a loading hold of no length, have no
        /// meaning; refusing them keeps one encoding per statement and leaves the
        /// field free for a later version.
        /// </summary>
        public static bool IsValidDeclaration(PeerHealthPhase phase, int holdSeconds)
        {
            switch (phase)
            {
                case PeerHealthPhase.Gameplay:
                    return holdSeconds == 0;
                case PeerHealthPhase.LoadingHold:
                    return holdSeconds >= 1 && holdSeconds <= byte.MaxValue;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The silence a declared hold actually excuses. A declaration above the
        /// cap is clamped, not refused: the peer is alive and about to load, and
        /// the cap is what bounds the wait.
        /// </summary>
        public static float HoldDurationSeconds(int declaredSeconds)
        {
            if (declaredSeconds <= 0)
                return 0f;
            return declaredSeconds > MaxDeclaredHoldSeconds ? MaxDeclaredHoldSeconds : declaredSeconds;
        }

        /// <summary>
        /// Whether the next periodic probe may be sent. A never-probed peer is due
        /// at once; a time that ran backwards is not due.
        /// </summary>
        public static bool IsProbeDue(float lastProbeSentAt, float now)
        {
            if (!IsUsableTime(now))
                return false;
            if (float.IsNaN(lastProbeSentAt))
                return true;
            return now - lastProbeSentAt >= ProbeIntervalSeconds;
        }

        /// <summary>
        /// The one-way rule. <paramref name="lastInboundAt"/> is when the peer's
        /// last fresh probe arrived and <paramref name="unansweredSince"/> is when
        /// the oldest probe of the current unanswered run was sent; either is NaN
        /// when there is none. Without probes of our own in flight, missing
        /// answers mean nothing, and without the peer's probes still arriving the
        /// failure is not one-way: plain silence already covers it.
        /// </summary>
        public static bool IsOutboundOnlyStalled(float lastInboundAt, float unansweredSince, float now)
        {
            if (!IsUsableTime(now) || float.IsNaN(lastInboundAt) || float.IsNaN(unansweredSince))
                return false;
            return now - lastInboundAt < OneWayAfterSeconds &&
                now - unansweredSince >= OneWayAfterSeconds;
        }

        /// <summary>
        /// The state one sample adds up to, with no memory of what was reported
        /// before. An unmonitored peer and a peer inside a declared hold are not
        /// judged; everything else is the shared ladder.
        /// </summary>
        public static PeerLiveness Evaluate(NativeHealthSample sample, float now)
        {
            if (!sample.Monitored || sample.HoldActive || !IsUsableTime(now))
                return PeerLiveness.Live;
            return PeerLivenessPolicy.Evaluate(now - sample.SilentSince, sample.OutboundOnlyStalled);
        }

        /// <summary>One diagnostic line for a native-route liveness transition.</summary>
        public static string DescribeState(
            PeerLiveness state,
            float silenceSeconds,
            bool outboundOnlyStalled)
        {
            string name;
            switch (state)
            {
                case PeerLiveness.Degraded:
                    name = "degraded";
                    break;
                case PeerLiveness.Lost:
                    name = "lost";
                    break;
                default:
                    name = "live";
                    break;
            }

            return $"{name} on the native route (no probe evidence for {silenceSeconds:F1}s, " +
                $"our probes {(outboundOnlyStalled ? "unanswered" : "not overdue")})";
        }
    }
}
