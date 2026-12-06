namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The one pending pre-lobby lookup of a host's lobby, started by a Steam
    /// Rich Presence join: the expected host, the request generation sent with
    /// the LobbyRequest, and the deadline for the host's LobbyInfo. A reply
    /// counts only for exactly the current lookup. A new lookup, even of the
    /// same host, or a cancellation retires the old one, so a late reply to it
    /// matches nothing. Free of Steam and Unity: the transport supplies the
    /// clock and the request IDs.
    /// </summary>
    internal sealed class LobbyLookupCorrelator
    {
        /// <summary>How long a lookup waits for the host's LobbyInfo.</summary>
        internal const double TimeoutSeconds = 30.0;

        internal enum Reply
        {
            /// <summary>The reply answers the current lookup, which ends.</summary>
            Matched,
            /// <summary>The expected host answered without a request ID: an older
            /// build that cannot be correlated. The lookup ends and nothing is
            /// joined; only the host's compatibility details may be shown.</summary>
            OlderHost,
            /// <summary>The expected host answered an earlier, cancelled or
            /// superseded lookup; the current one keeps waiting.</summary>
            Stale,
            /// <summary>No lookup of this sender is pending.</summary>
            Unsolicited,
            /// <summary>The deadline passed before the reply; the lookup ends.</summary>
            Expired
        }

        /// <summary>What the transport does with one decoded reply.</summary>
        internal enum ReplyAction
        {
            /// <summary>The reply is not for the current lookup; nothing happens.</summary>
            Ignore,
            /// <summary>The lookup's deadline passed: tell the player the host did not answer.</summary>
            TimedOut,
            /// <summary>The local DLC does not meet the host's requirements: say so, do not join.</summary>
            RejectDlc,
            /// <summary>The host's versions do not match: name them, do not join.</summary>
            RejectCompatibility,
            /// <summary>An older host's reply looked compatible but carried no request ID,
            /// so it cannot be tied to this lookup: say so, do not join.</summary>
            RejectUncorrelated,
            /// <summary>Join the lobby the host named.</summary>
            Join
        }

        /// <summary>
        /// Decides what one decoded reply does, from its verdict and the local DLC
        /// and version checks of its contents. Only the reply to the current
        /// lookup can join; an older host's reply can only explain itself.
        /// </summary>
        internal static ReplyAction Decide(Reply reply, bool dlcAccepted, bool compatible)
        {
            switch (reply)
            {
                case Reply.Matched:
                case Reply.OlderHost:
                    if (!dlcAccepted) return ReplyAction.RejectDlc;
                    if (!compatible) return ReplyAction.RejectCompatibility;
                    return reply == Reply.Matched ? ReplyAction.Join : ReplyAction.RejectUncorrelated;
                case Reply.Expired:
                    return ReplyAction.TimedOut;
                default:
                    return ReplyAction.Ignore;
            }
        }

        /// <summary>
        /// Whether a reply's contents (DLC requirements and versions) are worth
        /// checking: only a reply that can join, or explain why it does not. The
        /// others decide nothing from their contents, and a stale reply is the
        /// one a host can repeat while the lookup waits.
        /// </summary>
        internal static bool NeedsContentChecks(Reply reply) =>
            reply == Reply.Matched || reply == Reply.OlderHost;

        private ulong host;
        private ulong requestId;
        private double expiresAt;

        /// <summary>
        /// Starts a lookup of <paramref name="hostSteamId"/>'s lobby with a new
        /// request ID, retiring any earlier lookup.
        /// </summary>
        internal bool Begin(ulong hostSteamId, ulong newRequestId, double now)
        {
            if (hostSteamId == 0UL || newRequestId == 0UL ||
                double.IsNaN(now) || double.IsInfinity(now))
                return false;
            host = hostSteamId;
            requestId = newRequestId;
            expiresAt = now + TimeoutSeconds;
            return true;
        }

        /// <summary>Retires the pending lookup, if any.</summary>
        internal void Cancel()
        {
            host = 0UL;
            requestId = 0UL;
            expiresAt = 0.0;
        }

        /// <summary>Retires the pending lookup only while it is exactly <paramref name="expectedRequestId"/>.</summary>
        internal void Cancel(ulong expectedRequestId)
        {
            if (expectedRequestId != 0UL && requestId == expectedRequestId) Cancel();
        }

        /// <summary>True while a lookup of exactly <paramref name="sender"/> waits within its deadline.</summary>
        internal bool IsPendingFrom(ulong sender, double now) =>
            host != 0UL && sender == host && now <= expiresAt;

        /// <summary>Classifies one LobbyInfo reply against the pending lookup.</summary>
        internal Reply Match(ulong sender, bool hasRequestId, ulong replyRequestId, double now)
        {
            if (host == 0UL || sender != host) return Reply.Unsolicited;
            if (!(now <= expiresAt))
            {
                Cancel();
                return Reply.Expired;
            }
            if (!hasRequestId)
            {
                Cancel();
                return Reply.OlderHost;
            }
            if (replyRequestId != requestId) return Reply.Stale;
            Cancel();
            return Reply.Matched;
        }

        /// <summary>Ends a lookup whose deadline has passed; true once for that lookup.</summary>
        internal bool TryExpire(double now, out ulong expiredHost)
        {
            expiredHost = 0UL;
            if (host == 0UL || now <= expiresAt) return false;
            expiredHost = host;
            Cancel();
            return true;
        }
    }
}
