using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a carry press does on this machine. Native runs the game's own
    /// carry. Hold skips it and asks nothing. HoldAndAsk skips it and sends
    /// one drop claim to the host; the native carry runs only on the grant.
    /// </summary>
    internal enum CarryPressAction
    {
        Native = 0,
        Hold,
        HoldAndAsk
    }

    /// <summary>
    /// Phase D decision 76. An overhead carry pickup goes through the host's
    /// drop claim, like other pickups. Only an online member that is not the
    /// host asks. The host, offline play and local split-screen co-op keep the
    /// native carry (local co-op is refused with online guests by decision 71,
    /// so it has no remote host to ask).
    /// </summary>
    internal static class CarryHoldPolicy
    {
        // The host is the arbiter of a contested carry. Its own press runs the native carry only when no member's claim
        // for the drop is queued, pending or granted (memberClaimOpen); otherwise the press is held quietly.
        internal static CarryPressAction Decide(
            bool onlineSession,
            bool hostRole,
            bool localCoopSession,
            bool carryClassItem,
            bool claimableDrop,
            bool memberClaimOpen = false)
        {
            if (!onlineSession || localCoopSession || !carryClassItem)
                return CarryPressAction.Native;
            if (hostRole)
                return memberClaimOpen ? CarryPressAction.Hold : CarryPressAction.Native;
            return claimableDrop ? CarryPressAction.HoldAndAsk : CarryPressAction.Hold;
        }
    }

    internal enum CarryHoldState
    {
        Idle = 0,
        Pending,
        Granted,
        Refused,
        TimedOut,
        Carried,
        Released
    }

    /// <summary>
    /// What the member does with a host answer for its carry attempt.
    /// Apply runs the native carry once. Release answers the grant with a
    /// decline, so the host frees it. Ignored changes nothing.
    /// </summary>
    internal enum CarryGrantVerdict
    {
        Ignored = 0,
        Apply,
        Release
    }

    /// <summary>
    /// The member's single outstanding carry claim. It holds no game objects:
    /// the caller passes the canonical drop key and the attempt token, and
    /// decides the native carry. Pending waits for the host. A refusal or a
    /// timeout leaves the member unchanged. A grant that arrives after the
    /// member gave up is released. At most one carry is pending at a time.
    /// </summary>
    internal sealed class CarryPickupHold
    {
        internal const float TimeoutSeconds = 5f;

        private ulong attempt;
        private string dropKey = string.Empty;
        private float requestedAt;

        internal CarryHoldState State { get; private set; } = CarryHoldState.Idle;
        internal ulong Attempt => attempt;
        internal string DropKey => dropKey;
        internal bool IsActive =>
            State == CarryHoldState.Pending || State == CarryHoldState.Granted;

        /// <summary>
        /// Starts a carry claim. Refused while a carry is pending or granted,
        /// and for an attempt that is not newer than the last one.
        /// </summary>
        internal bool TryStart(ulong newAttempt, string key, float now)
        {
            if (newAttempt == 0 || newAttempt <= attempt || string.IsNullOrEmpty(key) || IsActive)
                return false;
            attempt = newAttempt;
            dropKey = key;
            requestedAt = now;
            State = CarryHoldState.Pending;
            return true;
        }

        /// <summary>
        /// The host's grant. Only the pending attempt for its own drop applies.
        /// A grant for an attempt this member gave up, refused or finished is
        /// released. A duplicate grant while granted is ignored.
        /// </summary>
        internal CarryGrantVerdict Grant(ulong grantAttempt, string key)
        {
            if (grantAttempt == 0 || grantAttempt != attempt)
                return CarryGrantVerdict.Ignored;
            switch (State)
            {
                case CarryHoldState.Pending:
                    if (!string.Equals(key, dropKey, StringComparison.Ordinal))
                        return CarryGrantVerdict.Ignored;
                    State = CarryHoldState.Granted;
                    return CarryGrantVerdict.Apply;
                case CarryHoldState.TimedOut:
                case CarryHoldState.Refused:
                case CarryHoldState.Carried:
                case CarryHoldState.Released:
                    return CarryGrantVerdict.Release;
                default:
                    return CarryGrantVerdict.Ignored;
            }
        }

        /// <summary>The host refused this pending attempt. Nothing is carried.</summary>
        internal bool Refuse(ulong refusedAttempt)
        {
            if (State != CarryHoldState.Pending || refusedAttempt != attempt)
                return false;
            State = CarryHoldState.Refused;
            return true;
        }

        /// <summary>
        /// Gives up a pending attempt that has waited longer than the timeout.
        /// The caller withdraws the claim. Returns true only at that moment.
        /// </summary>
        internal bool Tick(float now)
        {
            if (State != CarryHoldState.Pending ||
                !DropClaimPolicy.IsExpired(now, requestedAt, TimeoutSeconds))
                return false;
            State = CarryHoldState.TimedOut;
            return true;
        }

        /// <summary>The native carry ran for the granted attempt.</summary>
        internal bool Carried(ulong grantAttempt)
        {
            if (State != CarryHoldState.Granted || grantAttempt != attempt)
                return false;
            State = CarryHoldState.Carried;
            return true;
        }

        /// <summary>The grant could not be applied. The caller declines it.</summary>
        internal bool ApplyFailed(ulong grantAttempt)
        {
            if (State != CarryHoldState.Granted || grantAttempt != attempt)
                return false;
            State = CarryHoldState.Released;
            return true;
        }

        /// <summary>
        /// The member stops wanting the carry (session change, shutdown). Returns
        /// true when a pending or granted attempt was released.
        /// </summary>
        internal bool Abandon()
        {
            if (!IsActive)
                return false;
            State = CarryHoldState.Released;
            return true;
        }
    }
}
