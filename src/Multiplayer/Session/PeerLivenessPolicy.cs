namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How reachable a session peer is right now. The ladder is monotone: a peer
    /// that has gone quiet degrades before it is declared lost, and any evidence
    /// returns it to <see cref="Live"/>.
    /// </summary>
    public enum PeerLiveness
    {
        /// <summary>Recent evidence, or nothing to judge yet.</summary>
        Live = 0,

        /// <summary>
        /// No evidence for a few heartbeat intervals, or reliable delivery to the
        /// peer has stopped making progress. The session is kept.
        /// </summary>
        Degraded = 1,

        /// <summary>
        /// No evidence for many heartbeat intervals on a committed channel, or Steam
        /// reported a terminal session failure. The peer is treated as gone.
        /// </summary>
        Lost = 2
    }

    /// <summary>
    /// The reviewed liveness thresholds and the Steam P2P session-failure
    /// vocabulary.
    ///
    /// A committed reliable channel already carries one keepalive every two seconds
    /// (<c>ReliableTransport.HeartbeatInterval</c>), so silence on a committed
    /// channel is a direct measurement rather than an inference from gameplay
    /// traffic — which is why this policy judges a committed channel by its
    /// keepalive, and a route locked native only by the health probes that give
    /// it the same cadence. An idle player still heartbeats; a stopped process
    /// does not.
    ///
    /// <list type="bullet">
    /// <item>Three missed keepalives (6 s) is degradation: log once, keep playing,
    /// keep retransmitting.</item>
    /// <item>Fifteen missed keepalives (30 s) on a committed channel is loss. The
    /// Steam-lobby-membership check this complements cannot see a hung process,
    /// because Steam keeps the membership until its own much longer timeout.</item>
    /// <item>A one-way reliable stall is degradation on its own, never loss: the
    /// peer is still sending, so it is alive; only our acknowledgements are
    /// missing.</item>
    /// </list>
    ///
    /// All arithmetic is on caller-supplied real-time seconds, so a paused or
    /// time-scale-zero game cannot manufacture silence.
    /// </summary>
    public static class PeerLivenessPolicy
    {
        /// <summary>Silence after which a peer is reported as degraded.</summary>
        public const float DegradedAfterSeconds = 6f;

        /// <summary>Silence after which a peer on a committed channel is lost.</summary>
        public const float LostAfterSeconds = 30f;

        // EP2PSessionError values (Steamworks). Kept as bytes so this policy stays
        // free of Steamworks types and directly testable.
        public const byte SessionErrorNone = 0;
        public const byte SessionErrorNotRunningApp = 1;
        public const byte SessionErrorNoRightsToApp = 2;
        public const byte SessionErrorDestinationNotLoggedIn = 3;
        public const byte SessionErrorTimeout = 4;
        public const byte SessionErrorMax = 5;

        /// <summary>
        /// The state this much silence and this delivery health add up to. A lost
        /// verdict needs silence only: on a committed channel, nothing at all for
        /// thirty seconds cannot be explained by an idle player.
        /// </summary>
        public static PeerLiveness Evaluate(float silenceSeconds, bool stalledDelivery)
        {
            if (float.IsNaN(silenceSeconds))
                return PeerLiveness.Live;

            if (silenceSeconds >= LostAfterSeconds)
                return PeerLiveness.Lost;

            if (stalledDelivery || silenceSeconds >= DegradedAfterSeconds)
                return PeerLiveness.Degraded;

            return PeerLiveness.Live;
        }

        /// <summary>
        /// Whether a Steam P2P session failure is a session we should act on, and
        /// whether it can heal by itself. An unknown code is not evidence: Steam may
        /// add codes, and acting on a value we do not understand would end sessions
        /// on a guess.
        /// </summary>
        public static bool TryClassifySessionFailure(byte errorCode, out bool terminal, out string reason)
        {
            switch (errorCode)
            {
                case SessionErrorTimeout:
                    // Steam gave up on this session, but the peer may come back and
                    // the transport may re-establish the channel, so this degrades
                    // rather than ends the session.
                    terminal = false;
                    reason = "Steam timed out the P2P session";
                    return true;

                case SessionErrorNotRunningApp:
                    terminal = true;
                    reason = "the peer is not running the game";
                    return true;

                case SessionErrorNoRightsToApp:
                    terminal = true;
                    reason = "the peer does not own the game";
                    return true;

                case SessionErrorDestinationNotLoggedIn:
                    terminal = true;
                    reason = "the peer is not logged in to Steam";
                    return true;

                default:
                    terminal = false;
                    reason = string.Empty;
                    return false;
            }
        }

        /// <summary>One diagnostic line for a liveness transition.</summary>
        public static string DescribeState(
            PeerLiveness state,
            float silenceSeconds,
            bool stalledDelivery)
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

            return $"{name} (silent for {silenceSeconds:F1}s, " +
                $"reliable delivery {(stalledDelivery ? "stalled" : "progressing")})";
        }

        /// <summary>One diagnostic line for a Steam-reported session failure.</summary>
        public static string DescribeSessionFailure(byte errorCode, string reason)
        {
            return $"Steam P2P session failure 0x{errorCode:X2}: {reason}";
        }
    }
}
