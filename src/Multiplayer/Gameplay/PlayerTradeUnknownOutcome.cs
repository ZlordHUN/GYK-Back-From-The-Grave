namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a participant does while its cancellation request is unanswered.</summary>
    internal enum PlayerTradeVerdictWaitAction : byte
    {
        /// <summary>Keep waiting; the host's decision may still arrive.</summary>
        Wait = 0,

        /// <summary>Ask the host once more. It replays the decision it retained.</summary>
        Rerequest = 1,

        /// <summary>Stop waiting: the owner keeps its escrow.</summary>
        Keep = 2
    }

    /// <summary>
    /// Why a participant cannot know the host's decision right now. A timeout is
    /// not listed here; <see cref="PlayerTradeUnknownOutcome.EvaluateWait"/> owns it.
    /// </summary>
    internal enum PlayerTradeUnknownBoundary : byte
    {
        /// <summary>The other participant left; the host may still decide.</summary>
        PartnerLeft = 1,

        /// <summary>The cancellation request could not be sent.</summary>
        CancellationSendFailed = 2,

        /// <summary>The application session is ending: nothing can arrive later.</summary>
        SessionClosing = 3
    }

    internal enum PlayerTradeUnknownResolution : byte
    {
        /// <summary>Ask the host for its decision and wait, bounded, for the reply.</summary>
        AskHostAndWait = 0,

        /// <summary>No decision can arrive: the owner keeps its escrow now.</summary>
        KeepNow = 1
    }

    /// <summary>
    /// Pure policy for a trade whose terminal decision is unknown to a participant.
    /// <para>
    /// The user's rule is "never lose items": on uncertainty the owner keeps its
    /// own escrow, so the worst outcome is a duplicate (when the host had in fact
    /// committed) and never a loss. An authenticated host decision that arrives
    /// while the wait lasts still settles the trade exactly (cancel refunds,
    /// commit applies); the host retains every terminal decision and replays it
    /// to a participant who repeats its request. Only when nothing can arrive any
    /// longer, or the bounded wait has ended, does the owner keep.
    /// </para>
    /// <para>
    /// This decides nothing about authenticity. The caller still admits the
    /// sender, session, actor and gate state before any escrow moves.
    /// </para>
    /// </summary>
    internal static class PlayerTradeUnknownOutcome
    {
        /// <summary>Seconds after the first request at which the host is asked once more.</summary>
        public const float RerequestAfterSeconds = 30f;

        /// <summary>Seconds after the first request at which the owner keeps its escrow.</summary>
        public const float KeepAfterSeconds = 60f;

        /// <summary>
        /// Decides from the time waited since the cancellation request. The repeat
        /// is offered at most once; the keep ends the wait. A non-finite or
        /// negative time cannot end a wait.
        /// </summary>
        public static PlayerTradeVerdictWaitAction EvaluateWait(
            float waitedSeconds, bool alreadyRerequested)
        {
            if (!(waitedSeconds >= RerequestAfterSeconds))
                return PlayerTradeVerdictWaitAction.Wait;
            if (waitedSeconds >= KeepAfterSeconds)
                return PlayerTradeVerdictWaitAction.Keep;
            return alreadyRerequested
                ? PlayerTradeVerdictWaitAction.Wait
                : PlayerTradeVerdictWaitAction.Rerequest;
        }

        /// <summary>
        /// What to do at a boundary where the decision is unknown. A reachable
        /// host is asked and may still answer; an unreachable one cannot, and a
        /// closing session never receives another frame. An undefined boundary
        /// fails toward keeping, which can only duplicate.
        /// </summary>
        public static PlayerTradeUnknownResolution Resolve(
            PlayerTradeUnknownBoundary boundary, bool hostReachable)
        {
            switch (boundary)
            {
                case PlayerTradeUnknownBoundary.PartnerLeft:
                case PlayerTradeUnknownBoundary.CancellationSendFailed:
                    return hostReachable
                        ? PlayerTradeUnknownResolution.AskHostAndWait
                        : PlayerTradeUnknownResolution.KeepNow;
                case PlayerTradeUnknownBoundary.SessionClosing:
                default:
                    return PlayerTradeUnknownResolution.KeepNow;
            }
        }
    }
}
