namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum PlayerTradeRetryAction : byte
    {
        /// <summary>Not due yet.</summary>
        Wait = 0,

        /// <summary>Make one more attempt now.</summary>
        Retry = 1,

        /// <summary>The bounded retry is over; what is left stays held.</summary>
        GiveUp = 2
    }

    /// <summary>
    /// Bounded schedule for settling what a trade still owes its owner after a
    /// native step failed: a refund that could not finish, or the grant of a
    /// committed delivery. The first retry comes after two seconds, then one every
    /// five seconds, for at most sixty attempts. The bound counts attempts made
    /// while the game runs, not wall-clock time, so a loading screen cannot use it
    /// up. Pure: it decides when, never whether an attempt is allowed or what it
    /// does; the caller still admits the actor, session and ownership each time.
    /// </summary>
    internal static class PlayerTradeRetryPolicy
    {
        public const float FirstRetryAfterSeconds = 2f;
        public const float RetryIntervalSeconds = 5f;
        public const int MaximumAttempts = 60;
        /// <summary>
        /// The longest a held grant or refund can still be retried after its first failure: the first retry and
        /// every later attempt. Phase A SAVECUT uses it as a heuristic bound for a frame whose effect is still
        /// owed on the party's side, where no acknowledgement exists. Not a timeout of the retry itself.
        /// </summary>
        public const float DeliveryHorizonSeconds = FirstRetryAfterSeconds + RetryIntervalSeconds * MaximumAttempts;

        /// <param name="secondsSinceFailure">Time since the first failure.</param>
        /// <param name="secondsSinceLastAttempt">Time since the latest attempt (or the failure, before any).</param>
        /// <param name="attempts">Attempts made so far.</param>
        public static PlayerTradeRetryAction Evaluate(
            float secondsSinceFailure, float secondsSinceLastAttempt, int attempts)
        {
            if (attempts < 0)
                return PlayerTradeRetryAction.Wait;
            if (attempts >= MaximumAttempts)
                return PlayerTradeRetryAction.GiveUp;
            bool due = attempts == 0
                ? secondsSinceFailure >= FirstRetryAfterSeconds
                : secondsSinceLastAttempt >= RetryIntervalSeconds;
            return due ? PlayerTradeRetryAction.Retry : PlayerTradeRetryAction.Wait;
        }
    }

    /// <summary>The retry schedule of one held settlement; the caller owns the clock source.</summary>
    internal sealed class PlayerTradeRetryClock
    {
        private readonly float failedAt;
        private float lastAttemptAt;

        public int Attempts { get; private set; }

        public PlayerTradeRetryClock(float failedAt)
        {
            this.failedAt = failedAt;
            lastAttemptAt = failedAt;
        }

        public PlayerTradeRetryAction Next(float now) =>
            PlayerTradeRetryPolicy.Evaluate(now - failedAt, now - lastAttemptAt, Attempts);

        /// <summary>Records an attempt that was made, whether or not it settled anything.</summary>
        public void RecordAttempt(float now)
        {
            if (Attempts < int.MaxValue)
                Attempts++;
            lastAttemptAt = now;
        }
    }
}
