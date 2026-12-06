using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Frozen identity and one-shot application of a same-session delivery.
    /// Applied means the supplied callback returned, not that native mutations
    /// were atomic, durable, or independently proved correct. A failed first
    /// attempt may be resumed a bounded number of times by the owner's own retry
    /// (the caller keeps a progress ledger so a resumed attempt grants only what
    /// is still owed); a duplicate delivery never starts an attempt.
    /// </summary>
    internal sealed class PlayerTradeCommitReceipt
    {
        private const int MaximumOfferSlots = 6;
        private const int MaximumItemJsonLength = 128 * 1024;
        private const int MaximumOfferJsonLength = 384 * 1024;
        private const int MaximumMoneyBronze = 999999999;

        /// <summary>The first attempt plus at most this many in all, resumed or not.</summary>
        public const int MaximumAttempts = 64;

        private enum State
        {
            Fresh,
            Applying,
            Applied,
            Failed
        }

        private readonly string[] incoming;
        private readonly ItemDocumentFingerprint[] incomingDocuments;
        private State state;
        private Exception applicationFailure;

        public ulong SessionId { get; }
        public ulong Recipient { get; }
        public int ExpectedRevision { get; }
        public int IncomingMoneyBronze { get; }
        public bool IsApplying => state == State.Applying;
        public bool IsApplied => state == State.Applied;
        public bool IsFailed => state == State.Failed;

        /// <summary>Application attempts started so far, the first included.</summary>
        public int Attempts { get; private set; }

        /// <summary>A failed delivery the owner's own bounded retry may resume.</summary>
        public bool CanRetryApply => state == State.Failed && Attempts < MaximumAttempts;

        private PlayerTradeCommitReceipt(
            ulong sessionId, ulong recipient, int expectedRevision,
            string[] incoming, ItemDocumentFingerprint[] incomingDocuments,
            int incomingMoneyBronze)
        {
            SessionId = sessionId;
            Recipient = recipient;
            ExpectedRevision = expectedRevision;
            this.incoming = incoming;
            this.incomingDocuments = incomingDocuments;
            IncomingMoneyBronze = incomingMoneyBronze;
        }

        /// <summary>
        /// A detached view of the exact ordered offer documents this receipt
        /// froze. The fingerprints are raw-input evidence independent of the Item
        /// decoder; they are not a JSON semantic decode and carry no authority.
        /// </summary>
        internal IList<ItemDocumentFingerprint> CopyDocumentFingerprints()
            => new List<ItemDocumentFingerprint>(incomingDocuments);

        public static bool TryCreate(
            ulong sessionId, ulong recipient, int expectedRevision,
            IList<string> incoming, int incomingMoneyBronze,
            out PlayerTradeCommitReceipt receipt)
        {
            receipt = null;
            if (sessionId == 0 || recipient == 0 || expectedRevision <= 0 ||
                incomingMoneyBronze < 0 || incomingMoneyBronze > MaximumMoneyBronze ||
                incoming == null)
                return false;

            int count = incoming.Count;
            if (count < 0 || count > MaximumOfferSlots)
                return false;
            var frozen = new string[count];
            var documents = new ItemDocumentFingerprint[count];
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                string json = incoming[i];
                if (string.IsNullOrEmpty(json) || json.Length > MaximumItemJsonLength)
                    return false;
                total += json.Length;
                if (total > MaximumOfferJsonLength)
                    return false;
                if (!ItemDocumentFingerprint.TryCreate(json, null,
                        out ItemDocumentFingerprint document, out _))
                    return false;
                frozen[i] = json;
                documents[i] = document;
            }

            receipt = new PlayerTradeCommitReceipt(
                sessionId, recipient, expectedRevision, frozen, documents,
                incomingMoneyBronze);
            return true;
        }

        public bool Matches(
            ulong recipient, int expectedRevision,
            IList<string> incoming, int incomingMoneyBronze)
        {
            if (recipient != Recipient || expectedRevision != ExpectedRevision ||
                incomingMoneyBronze != IncomingMoneyBronze ||
                incoming == null || incoming.Count != this.incoming.Length)
                return false;

            for (int i = 0; i < this.incoming.Length; i++)
            {
                if (!string.Equals(this.incoming[i], incoming[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        public bool TryApply(Action<IList<string>> apply, out Exception failure)
        {
            failure = null;
            if (state != State.Fresh)
            {
                if (state == State.Failed)
                    failure = applicationFailure;
                return false;
            }
            if (apply == null)
            {
                failure = new ArgumentNullException(nameof(apply));
                return false;
            }

            // Reserve before allocating or invoking anything that can reenter.
            // The detached list cannot change the receipt's replay identity.
            state = State.Applying;
            Attempts = 1;
            try
            {
                apply(new List<string>(incoming));
                state = State.Applied;
                return true;
            }
            catch (Exception ex)
            {
                applicationFailure = ex;
                state = State.Failed;
                failure = ex;
                return false;
            }
        }

        /// <summary>
        /// Resumes a delivery whose attempt failed. Only the owner's retry calls
        /// this, never a received frame: a duplicate delivery goes through
        /// <see cref="Matches"/> and acknowledges at most. The reserve-before-callback
        /// rule is the same as the first attempt's, and the attempts are bounded.
        /// </summary>
        public bool TryRetryApply(Action<IList<string>> apply, out Exception failure)
        {
            failure = null;
            if (state != State.Failed)
                return false;
            if (apply == null)
            {
                failure = new ArgumentNullException(nameof(apply));
                return false;
            }
            if (Attempts >= MaximumAttempts)
            {
                failure = applicationFailure;
                return false;
            }

            state = State.Applying;
            Attempts++;
            try
            {
                apply(new List<string>(incoming));
                state = State.Applied;
                return true;
            }
            catch (Exception ex)
            {
                applicationFailure = ex;
                state = State.Failed;
                failure = ex;
                return false;
            }
        }
    }
}
