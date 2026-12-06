using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Same-session cancellation decision gate. The manager authenticates host
    /// messages and revalidates the captured character before touching escrow.
    /// This is not a durable settlement record or proof that native writes succeed.
    /// </summary>
    internal sealed class PlayerTradeCancellationGate
    {
        private enum State
        {
            Open,
            Pending,
            Cancel,
            Refunding,
            Commit,
            Quarantined,
            RefundRetry,
            Kept
        }

        private State state;
        private bool lateCommitAccepted;
        private bool lateCancelled;
        public ulong SessionId { get; }
        public bool CanEdit => state == State.Open;
        public bool IsPending => state == State.Pending;
        public bool IsQuarantined => state == State.Quarantined;
        public bool CanRefund => state == State.Cancel;
        public bool IsRefunding => state == State.Refunding;
        public bool CanKeepWithoutVerdict => state == State.Open || state == State.Pending;
        public bool KeptWithoutVerdict { get; private set; }

        /// <summary>The permission was consumed and the refund did not finish: the rest is still owed.</summary>
        public bool IsRefundRetry => state == State.RefundRetry;

        /// <summary>The kept escrow is back with its owner.</summary>
        public bool IsKept => state == State.Kept;

        public bool LateCommitAccepted => lateCommitAccepted;
        public bool LateCancelled => lateCancelled;

        /// <summary>
        /// A kept trade may still receive the host's commit, once. It is not offered
        /// while a refund callback is in flight, and never after a late cancellation.
        /// </summary>
        public bool CanAcceptLateCommit =>
            KeptWithoutVerdict && !lateCommitAccepted && !lateCancelled &&
            state != State.Refunding;

        public PlayerTradeCancellationGate(ulong sessionId)
        {
            if (sessionId == 0)
                throw new ArgumentOutOfRangeException(nameof(sessionId));
            SessionId = sessionId;
        }

        public bool TryRequestCancellation(ulong sessionId)
        {
            if (sessionId != SessionId || state != State.Open)
                return false;
            state = State.Pending;
            return true;
        }

        public bool TryAcceptHostCancellation(ulong sessionId)
        {
            if (!CanAcceptDecision(sessionId))
                return false;
            // Reserve the decision before any native refund callback can reenter.
            state = State.Cancel;
            return true;
        }

        public bool TryAcceptHostCommit(ulong sessionId)
        {
            if (!CanAcceptDecision(sessionId))
                return false;
            state = State.Commit;
            return true;
        }

        public bool TryBeginRefund(ulong sessionId)
        {
            if (sessionId != SessionId || state != State.Cancel)
                return false;
            state = State.Refunding;
            return true;
        }

        /// <summary>
        /// "Never lose items" for an unknown outcome: no authenticated host
        /// decision exists and none can be waited for any longer (the bounded wait
        /// ended, or the session is closing). The owner keeps its own escrow. This
        /// grants the same one-shot refund permission a host cancellation would,
        /// but only from Open or Pending: a committed trade is never refunded and
        /// a host cancellation already holds its own permission. The worst case is
        /// a duplicate when the host had committed; a loss is not acceptable. Once
        /// taken, both host decisions are refused, so the escrow is returned at
        /// most once and is never both returned and consumed.
        /// </summary>
        public bool TryKeepWithoutVerdict(ulong sessionId)
        {
            if (sessionId != SessionId || !CanKeepWithoutVerdict)
                return false;
            state = State.Refunding;
            KeptWithoutVerdict = true;
            return true;
        }

        /// <summary>
        /// A refund that consumed its one-shot permission did not finish. What is
        /// still in escrow stays owed to the owner, and a bounded later attempt may
        /// resume it. Nothing else is granted by this state.
        /// </summary>
        public bool MarkRefundIncomplete(ulong sessionId)
        {
            if (sessionId != SessionId || state != State.Refunding)
                return false;
            state = State.RefundRetry;
            return true;
        }

        /// <summary>One attempt at a time: the permission is consumed before any native callback.</summary>
        public bool TryBeginRefundRetry(ulong sessionId)
        {
            if (sessionId != SessionId || state != State.RefundRetry)
                return false;
            state = State.Refunding;
            return true;
        }

        /// <summary>The keep's refund finished: the escrow is back with its owner.</summary>
        public bool MarkKeepSettled(ulong sessionId)
        {
            if (sessionId != SessionId || state != State.Refunding || !KeptWithoutVerdict)
                return false;
            state = State.Kept;
            return true;
        }

        /// <summary>
        /// The host's commit arrives after the owner kept its escrow. Exactly one
        /// late commit is accepted, so the partner's items are delivered once and
        /// the owner keeps its own ("never lose items": a duplicate is acceptable,
        /// a loss is not). It does not touch the refund state, and a late
        /// cancellation excludes it.
        /// </summary>
        public bool TryAcceptLateCommit(ulong sessionId)
        {
            if (sessionId != SessionId || !CanAcceptLateCommit)
                return false;
            lateCommitAccepted = true;
            return true;
        }

        /// <summary>The host cancelled after all: the first verdict stands and no late commit can follow.</summary>
        public bool TryAcceptLateCancellation(ulong sessionId)
        {
            if (sessionId != SessionId || !KeptWithoutVerdict || lateCommitAccepted || lateCancelled)
                return false;
            lateCancelled = true;
            return true;
        }

        public void Quarantine(ulong sessionId)
        {
            if (sessionId == SessionId)
                state = State.Quarantined;
        }

        private bool CanAcceptDecision(ulong sessionId)
        {
            return sessionId == SessionId &&
                (state == State.Open || state == State.Pending);
        }
    }
}
