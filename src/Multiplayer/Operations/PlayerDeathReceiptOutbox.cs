using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Sends one death receipt from the injected send delegate. It is the
    /// victim's copy until the host answers. The receipt carries the victim's
    /// nonce, so a resend is duplicate-safe: the host records the death once.
    /// The sender reports a request it gave up on as an outcome without a
    /// committed answer; the outbox then sends the same receipt again under a
    /// fresh operation ID, on the next pump. It stops when the session epoch
    /// changes or the sender is gone: the death is then released. A resend
    /// after a reconnect in the same epoch is the same outbox, rebound to the
    /// new sender.
    /// </summary>
    internal delegate bool PlayerDeathReceiptSend(
        byte[] payload,
        Action<HostCommandOutcome> onOutcome,
        out string reason);

    internal sealed class PlayerDeathReceiptOutbox
    {
        private readonly PlayerDeathReceipt receipt;
        private readonly ulong sessionEpoch;
        private readonly Action<string> log;
        private readonly byte[] payload;
        private bool needsSend = true;

        public PlayerDeathReceiptOutbox(PlayerDeathReceipt receipt, ulong sessionEpoch, Action<string> log)
        {
            if (receipt == null || !PlayerDeathReceiptWire.TryEncodePayload(receipt, out payload))
                throw new ArgumentException("the death receipt is not well formed", nameof(receipt));
            this.receipt = receipt;
            this.sessionEpoch = sessionEpoch;
            this.log = log ?? (_ => { });
        }

        public PlayerDeathReceipt Receipt => receipt;

        public ulong SessionEpoch => sessionEpoch;

        /// <summary>True once the host gave a committed answer (applied or duplicate, or refused).</summary>
        public bool Answered { get; private set; }

        /// <summary>The answer code, valid when <see cref="Answered"/> is true.</summary>
        public byte AnswerCode { get; private set; }

        /// <summary>True when the death is released: the session ended or the epoch changed, before an answer.</summary>
        public bool Released { get; private set; }

        /// <summary>How many times this receipt was handed to the sender.</summary>
        public int Submissions { get; private set; }

        /// <summary>True while the outbox still has work: no answer, and not released.</summary>
        public bool IsPending => !Answered && !Released;

        /// <summary>True when the receipt is pending and waits for its next send (none is in flight).</summary>
        public bool ResendDue => IsPending && needsSend;

        /// <summary>
        /// One step, called at the start and then once per frame. The caller
        /// states the current epoch and whether a sender is open and bound to
        /// it. Returns true when a request was handed to the sender.
        /// </summary>
        public bool Pump(ulong currentEpoch, bool senderOpen, PlayerDeathReceiptSend send, out string reason)
        {
            reason = null;
            if (!IsPending)
                return false;
            if (!senderOpen || currentEpoch != sessionEpoch)
            {
                Released = true;
                log("[PlayerDeath] A death receipt was released before the host answered: the session ended.");
                return false;
            }

            if (!needsSend || send == null)
                return false;

            needsSend = false;
            Submissions++;
            if (!send(payload, ApplyOutcome, out reason))
            {
                needsSend = true;
                return false;
            }

            return true;
        }

        /// <summary>The sender's answer for this receipt, or the give-up that asks for a resend.</summary>
        internal void ApplyOutcome(HostCommandOutcome outcome)
        {
            if (!IsPending)
                return;
            if (outcome != null && outcome.Kind == HostCommandOutcomeKind.Completed && outcome.Result != null &&
                (outcome.Result.Disposition == HostCommandDisposition.Committed ||
                 outcome.Result.Disposition == HostCommandDisposition.Rejected) &&
                PlayerDeathReceiptWire.TryReadAnswer(outcome.Result.GetCanonicalResult(), out byte code))
            {
                Answered = true;
                AnswerCode = code;
                return;
            }

            // The sender gave up, or the host did not commit: send again on the next pump.
            needsSend = true;
        }
    }
}
