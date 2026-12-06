using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How far one terminal operation got on the host. Zero is the refused
    /// value, so a receipt that was never assigned a state reads as nothing.
    /// </summary>
    internal enum InteractionTerminalReceiptState : byte
    {
        None = 0,
        Reserved = 1,
        Committed = 2,
        Indeterminate = 3
    }

    /// <summary>
    /// The ledger's answer to "may this operation run". Only
    /// <see cref="Execute"/> permits the mutation; <see cref="Candidate"/> is
    /// the same answer from a look that reserved nothing.
    /// </summary>
    internal enum InteractionTerminalLedgerDisposition : byte
    {
        None = 0,
        Candidate = 1,
        Execute = 2,
        ReplayReserved = 3,
        ReplayCommitted = 4,
        ReplayIndeterminate = 5,
        Conflict = 6,
        SessionMismatch = 7,
        CapacityExceeded = 8,
        ActorCapacityExceeded = 9,
        InvalidOperation = 10
    }

    /// <summary>
    /// Why a request for the one side-effect grant of a committed terminal was
    /// or was not honoured. Only <see cref="Consumed"/> grants anything.
    /// </summary>
    internal enum InteractionTerminalEvidenceResult : byte
    {
        None = 0,
        Consumed = 1,
        SessionMismatch = 2,
        Ambiguous = 3,
        Missing = 4,
        IncarnationMismatch = 5,
        InvalidActor = 6
    }

    /// <summary>The acting peer together with the operation id it chose.</summary>
    internal struct InteractionTerminalOperationKey :
        IEquatable<InteractionTerminalOperationKey>
    {
        public InteractionTerminalOperationKey(
            ulong actorSteamId,
            ulong operationId)
        {
            ActorSteamId = actorSteamId;
            OperationId = operationId;
        }

        public ulong ActorSteamId { get; }
        public ulong OperationId { get; }

        public bool Equals(InteractionTerminalOperationKey other)
        {
            return ActorSteamId == other.ActorSteamId &&
                   OperationId == other.OperationId;
        }

        public override bool Equals(object obj)
        {
            return obj is InteractionTerminalOperationKey &&
                   Equals((InteractionTerminalOperationKey)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) ^ (int)ActorSteamId ^
                       (int)(ActorSteamId >> 32);
                hash = (hash * 31) ^ (int)OperationId ^
                       (int)(OperationId >> 32);
                return hash;
            }
        }
    }

    /// <summary>
    /// One world object, named by both its unique id and its object id so a
    /// reused unique id under a different definition is a different target.
    /// </summary>
    internal struct InteractionTerminalObjectKey :
        IEquatable<InteractionTerminalObjectKey>
    {
        public InteractionTerminalObjectKey(long uniqueId, string objectId)
        {
            UniqueId = uniqueId;
            ObjectId = objectId;
        }

        public long UniqueId { get; }
        public string ObjectId { get; }

        public bool Equals(InteractionTerminalObjectKey other)
        {
            return UniqueId == other.UniqueId &&
                   string.Equals(
                       ObjectId,
                       other.ObjectId,
                       StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is InteractionTerminalObjectKey &&
                   Equals((InteractionTerminalObjectKey)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) ^ (int)UniqueId ^
                       (int)(UniqueId >> 32);
                hash = (hash * 31) ^
                       StringComparer.Ordinal.GetHashCode(ObjectId ?? "");
                return hash;
            }
        }
    }

    /// <summary>
    /// The host's memory of terminal operations for one session: which
    /// operation of which player claimed which object, and how far it got.
    ///
    /// A terminal transition destroys or transforms a shared object, so it must
    /// run at most once however often its request arrives and whoever sends it.
    /// The ledger is what makes that true:
    ///
    /// <list type="bullet">
    /// <item>An operation is the pair of acting player and operation id. The
    /// same pair naming the same object is the same request again and is
    /// reported as a replay in whatever state the first one reached; it never
    /// runs twice. The same pair naming another object is a conflict.</item>
    /// <item>An object is claimed by the first operation that reserves it. A
    /// different operation, from the same or another player, is a conflict for
    /// as long as the session lasts: two players digging at the same thing get
    /// one transition, not two.</item>
    /// <item>Receipts are never evicted. A claim that could be pushed out
    /// could be run again. The table is bounded in total and per player
    /// instead, and a full table refuses new operations.</item>
    /// <item>A receipt moves from reserved to committed or indeterminate once
    /// and never back. Indeterminate means the call threw part-way: the object
    /// may or may not have changed, so it stays claimed.</item>
    /// <item>The ledger belongs to one session epoch, bound by the first use.
    /// Any other epoch is refused, so a request minted for an earlier session
    /// cannot land in this one.</item>
    /// <item>A committed receipt grants exactly one follow-up side effect, to
    /// the same player in the same admission. The packet asking for it carries
    /// no operation id, so two open candidates are ambiguous and both stay
    /// unconsumed rather than one being guessed.</item>
    /// </list>
    ///
    /// The ledger records decisions; it does not make the actor current. The
    /// caller resolves and enters the actor first. It reads no clock and is not
    /// synchronized: its owner serializes access. It is memory only and proves
    /// nothing after a crash.
    /// </summary>
    internal sealed class InteractionTerminalLedger
    {
        public const int ReceiptCapacity = 2048;
        public const int ReceiptPerActorCapacity = 256;

        private sealed class Receipt
        {
            public InteractionTerminalObjectKey ObjectKey;
            public InteractionTerminalReceiptState State;
            public PeerSessionKey ActorIncarnation;
            public bool SideEffectEvidenceConsumed;
        }

        private readonly Dictionary<InteractionTerminalOperationKey, Receipt>
            receipts =
                new Dictionary<InteractionTerminalOperationKey, Receipt>();
        private readonly Dictionary<
            InteractionTerminalObjectKey,
            InteractionTerminalOperationKey> claims =
                new Dictionary<
                    InteractionTerminalObjectKey,
                    InteractionTerminalOperationKey>();
        private readonly Dictionary<ulong, int> receiptCountsByActor =
            new Dictionary<ulong, int>();

        private ulong epoch;

        /// <summary>The session epoch the ledger is bound to, or zero before first use.</summary>
        public ulong Epoch => epoch;

        /// <summary>Receipts held. Never larger than <see cref="ReceiptCapacity"/>.</summary>
        public int Count => receipts.Count;

        /// <summary>Receipts held for one player, counted towards that player's quota.</summary>
        public int GetActorReceiptCount(ulong actorSteamId)
        {
            return receiptCountsByActor.TryGetValue(
                actorSteamId,
                out int count)
                ? count
                : 0;
        }

        /// <summary>
        /// The state of one operation's receipt, or false and
        /// <see cref="InteractionTerminalReceiptState.None"/> when there is none.
        /// </summary>
        public bool TryGetState(
            InteractionTerminalOperationKey operationKey,
            out InteractionTerminalReceiptState state)
        {
            if (receipts.TryGetValue(operationKey, out Receipt receipt))
            {
                state = receipt.State;
                return true;
            }

            state = InteractionTerminalReceiptState.None;
            return false;
        }

        /// <summary>
        /// Say what a reservation would answer without making one. It exists
        /// so a replay or a conflict can be turned away before the target is
        /// looked up; it is not a promise, and
        /// <see cref="Reserve"/> decides again.
        /// </summary>
        public InteractionTerminalLedgerDisposition Inspect(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey)
        {
            if (!IsWellFormed(operationKey, objectKey))
                return InteractionTerminalLedgerDisposition.InvalidOperation;
            if (!TryBindEpoch(sessionEpoch))
                return InteractionTerminalLedgerDisposition.SessionMismatch;
            return InspectBound(operationKey, objectKey);
        }

        /// <summary>
        /// Reserve the object for the operation. Only
        /// <see cref="InteractionTerminalLedgerDisposition.Execute"/> means a
        /// receipt was added and the caller may run the transition.
        ///
        /// <paramref name="actorIncarnation"/> is the acting player's lobby and
        /// admission incarnation. The default key leaves the receipt unbound,
        /// which is how a caller without an incarnation behaves as before. A
        /// valid key must name the same player as the operation: a receipt is
        /// never filed for one player under another's admission.
        /// </summary>
        public InteractionTerminalLedgerDisposition Reserve(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey,
            PeerSessionKey actorIncarnation)
        {
            if (!IsWellFormed(operationKey, objectKey) ||
                (actorIncarnation.IsValid &&
                 actorIncarnation.SteamId != operationKey.ActorSteamId))
            {
                return InteractionTerminalLedgerDisposition.InvalidOperation;
            }

            if (!TryBindEpoch(sessionEpoch))
                return InteractionTerminalLedgerDisposition.SessionMismatch;

            InteractionTerminalLedgerDisposition existing =
                InspectBound(operationKey, objectKey);
            if (existing != InteractionTerminalLedgerDisposition.Candidate)
                return existing;

            if (receipts.Count >= ReceiptCapacity)
                return InteractionTerminalLedgerDisposition.CapacityExceeded;

            receiptCountsByActor.TryGetValue(
                operationKey.ActorSteamId,
                out int actorCount);
            if (actorCount >= ReceiptPerActorCapacity)
            {
                return InteractionTerminalLedgerDisposition
                    .ActorCapacityExceeded;
            }

            receipts.Add(
                operationKey,
                new Receipt
                {
                    ObjectKey = objectKey,
                    State = InteractionTerminalReceiptState.Reserved,
                    ActorIncarnation = actorIncarnation.IsValid
                        ? actorIncarnation
                        : default(PeerSessionKey)
                });
            claims.Add(objectKey, operationKey);
            receiptCountsByActor[operationKey.ActorSteamId] =
                actorCount + 1;
            return InteractionTerminalLedgerDisposition.Execute;
        }

        /// <summary>
        /// Record how a reserved operation ended. The only moves are reserved
        /// to committed and reserved to indeterminate, in the ledger's own
        /// epoch; anything else changes nothing and returns false, so an
        /// outcome can be recorded once and a finished receipt cannot be
        /// rewritten.
        /// </summary>
        public bool TryMark(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalReceiptState state)
        {
            if (state != InteractionTerminalReceiptState.Committed &&
                state != InteractionTerminalReceiptState.Indeterminate)
            {
                return false;
            }

            if (sessionEpoch == 0UL || epoch != sessionEpoch ||
                !receipts.TryGetValue(operationKey, out Receipt receipt) ||
                receipt.State != InteractionTerminalReceiptState.Reserved)
            {
                return false;
            }

            receipt.State = state;
            return true;
        }

        /// <summary>
        /// Spend the one side-effect grant of this player's committed terminal
        /// on <paramref name="objectId"/>.
        ///
        /// The request does not say which operation it follows, so the ledger
        /// looks for the single committed, unspent receipt of this player for
        /// that object. Two of them is ambiguous and nothing is spent. A
        /// receipt bound to an admission can be spent only by that exact
        /// admission: after the player leaves and returns, the earlier
        /// incarnation's receipt is not evidence for the new one, and it does
        /// not make the new one's own receipt ambiguous either. An unbound
        /// receipt keeps the earlier behaviour and matches the player alone.
        /// </summary>
        public InteractionTerminalEvidenceResult TryConsumeSideEffectEvidence(
            ulong sessionEpoch,
            ulong actorSteamId,
            string objectId,
            PeerSessionKey actorIncarnation)
        {
            if (actorSteamId == 0UL || string.IsNullOrEmpty(objectId) ||
                (actorIncarnation.IsValid &&
                 actorIncarnation.SteamId != actorSteamId))
            {
                return InteractionTerminalEvidenceResult.InvalidActor;
            }

            if (sessionEpoch == 0UL || epoch != sessionEpoch)
                return InteractionTerminalEvidenceResult.SessionMismatch;

            Receipt candidate = null;
            bool otherIncarnation = false;
            foreach (KeyValuePair<InteractionTerminalOperationKey, Receipt>
                     pair in receipts)
            {
                Receipt receipt = pair.Value;
                if (pair.Key.ActorSteamId != actorSteamId ||
                    receipt == null ||
                    receipt.State !=
                        InteractionTerminalReceiptState.Committed ||
                    receipt.SideEffectEvidenceConsumed ||
                    !string.Equals(
                        receipt.ObjectKey.ObjectId,
                        objectId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                if (receipt.ActorIncarnation.IsValid &&
                    receipt.ActorIncarnation != actorIncarnation)
                {
                    otherIncarnation = true;
                    continue;
                }

                // More than one open candidate cannot be told apart by a
                // request that carries no operation id: fail closed.
                if (candidate != null)
                    return InteractionTerminalEvidenceResult.Ambiguous;
                candidate = receipt;
            }

            if (candidate == null)
            {
                return otherIncarnation
                    ? InteractionTerminalEvidenceResult.IncarnationMismatch
                    : InteractionTerminalEvidenceResult.Missing;
            }

            candidate.SideEffectEvidenceConsumed = true;
            return InteractionTerminalEvidenceResult.Consumed;
        }

        /// <summary>
        /// Forget everything, including the bound epoch. Only a session
        /// boundary may call this: inside a session it would let every claimed
        /// object be run again.
        /// </summary>
        public void Reset()
        {
            receipts.Clear();
            claims.Clear();
            receiptCountsByActor.Clear();
            epoch = 0UL;
        }

        /// <summary>
        /// True for the three answers that mean "this exact request was seen
        /// before". They are dropped without a diagnostic: a retransmission is
        /// not an attack and must not spend the diagnostic budget.
        /// </summary>
        public static bool IsExactReplay(
            InteractionTerminalLedgerDisposition disposition)
        {
            return disposition ==
                       InteractionTerminalLedgerDisposition.ReplayReserved ||
                   disposition ==
                       InteractionTerminalLedgerDisposition.ReplayCommitted ||
                   disposition ==
                       InteractionTerminalLedgerDisposition
                           .ReplayIndeterminate;
        }

        /// <summary>
        /// The fixed diagnostic code for a refusal. Codes are constants so a
        /// log line never carries anything a peer chose.
        /// </summary>
        public static string GetDiagnosticCode(
            InteractionTerminalLedgerDisposition disposition)
        {
            switch (disposition)
            {
                case InteractionTerminalLedgerDisposition.Conflict:
                    return "receipt_conflict";
                case InteractionTerminalLedgerDisposition.SessionMismatch:
                    return "receipt_session";
                case InteractionTerminalLedgerDisposition.CapacityExceeded:
                    return "receipt_capacity";
                case InteractionTerminalLedgerDisposition
                    .ActorCapacityExceeded:
                    return "receipt_actor_capacity";
                case InteractionTerminalLedgerDisposition.InvalidOperation:
                    return "receipt_invalid";
                default:
                    return "receipt_rejected";
            }
        }

        /// <summary>The fixed diagnostic code for a refused evidence request.</summary>
        public static string GetDiagnosticCode(
            InteractionTerminalEvidenceResult result)
        {
            switch (result)
            {
                case InteractionTerminalEvidenceResult.SessionMismatch:
                    return "ledger_epoch";
                case InteractionTerminalEvidenceResult.Ambiguous:
                    return "ambiguous_receipt";
                case InteractionTerminalEvidenceResult.Missing:
                    return "missing_committed_receipt";
                case InteractionTerminalEvidenceResult.IncarnationMismatch:
                    return "receipt_incarnation";
                case InteractionTerminalEvidenceResult.InvalidActor:
                    return "invalid_host_or_actor";
                default:
                    return "invalid_evidence";
            }
        }

        private static bool IsWellFormed(
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey)
        {
            return operationKey.ActorSteamId != 0UL &&
                   operationKey.OperationId != 0UL &&
                   objectKey.UniqueId != 0L &&
                   !string.IsNullOrEmpty(objectKey.ObjectId);
        }

        private InteractionTerminalLedgerDisposition InspectBound(
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey)
        {
            if (receipts.TryGetValue(operationKey, out Receipt receipt))
            {
                if (!receipt.ObjectKey.Equals(objectKey))
                    return InteractionTerminalLedgerDisposition.Conflict;

                switch (receipt.State)
                {
                    case InteractionTerminalReceiptState.Reserved:
                        return InteractionTerminalLedgerDisposition
                            .ReplayReserved;
                    case InteractionTerminalReceiptState.Committed:
                        return InteractionTerminalLedgerDisposition
                            .ReplayCommitted;
                    case InteractionTerminalReceiptState.Indeterminate:
                        return InteractionTerminalLedgerDisposition
                            .ReplayIndeterminate;
                    default:
                        return InteractionTerminalLedgerDisposition.Conflict;
                }
            }

            if (claims.TryGetValue(
                    objectKey,
                    out InteractionTerminalOperationKey claimedBy) &&
                !claimedBy.Equals(operationKey))
            {
                return InteractionTerminalLedgerDisposition.Conflict;
            }

            return InteractionTerminalLedgerDisposition.Candidate;
        }

        private bool TryBindEpoch(ulong sessionEpoch)
        {
            if (sessionEpoch == 0UL)
                return false;
            if (epoch == 0UL)
            {
                epoch = sessionEpoch;
                return true;
            }

            return epoch == sessionEpoch;
        }
    }
}
