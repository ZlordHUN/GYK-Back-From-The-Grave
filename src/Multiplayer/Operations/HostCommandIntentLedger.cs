using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What the intent ledger says about the semantic intent ID one request
    /// carries. The set is closed and carries nothing a peer wrote, so it is
    /// safe to count and to log.
    /// </summary>
    public enum HostCommandIntentVerdict : byte
    {
        /// <summary>
        /// The ledger was not consulted (a route that forbids an intent ID, or
        /// a frame refused before it got that far), or the request carries no
        /// intent ID it can key.
        /// </summary>
        None = 0,

        /// <summary>
        /// The intent is not remembered and there is room for it: the first
        /// attempt goes on to the receipt gate.
        /// </summary>
        New = 1,

        /// <summary>
        /// The intent is remembered for this very command and was applied
        /// once: the stored outcome is the answer.
        /// </summary>
        Replay = 2,

        /// <summary>
        /// The intent is remembered for this very command and its first
        /// attempt has not ended.
        /// </summary>
        Running = 3,

        /// <summary>
        /// The intent is remembered for this very command and its first
        /// attempt ended with an unknown outcome.
        /// </summary>
        Indeterminate = 4,

        /// <summary>
        /// The intent is remembered for another route or another payload.
        /// </summary>
        Conflict = 5,

        /// <summary>
        /// The intent is not remembered and the ledger has no room for it,
        /// for the session or for this actor. Nothing is evicted to make
        /// room.
        /// </summary>
        Full = 6
    }

    /// <summary>
    /// Where a remembered intent stands. A Running intent has been admitted by
    /// the receipt gate and its handler may be executing; Applied holds the
    /// terminal receipt; Unknown is an attempt that may or may not have
    /// changed the host and never will be asked again.
    /// </summary>
    internal enum HostCommandIntentState : byte
    {
        Running = 1,
        Applied = 2,
        Unknown = 3
    }

    /// <summary>
    /// The identity one intent is remembered under: the session epoch, the
    /// authenticated actor and the 16 bytes of the intent ID, so one player's
    /// intent can never be another's, and one session's can never be
    /// another's.
    /// </summary>
    internal struct HostCommandIntentKey : IEquatable<HostCommandIntentKey>
    {
        public HostCommandIntentKey(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong intentHigh,
            ulong intentLow)
        {
            SessionEpoch = sessionEpoch;
            ActorSteamId = actorSteamId;
            IntentHigh = intentHigh;
            IntentLow = intentLow;
        }

        public ulong SessionEpoch { get; }
        public ulong ActorSteamId { get; }
        public ulong IntentHigh { get; }
        public ulong IntentLow { get; }

        public bool Equals(HostCommandIntentKey other)
        {
            return SessionEpoch == other.SessionEpoch &&
                   ActorSteamId == other.ActorSteamId &&
                   IntentHigh == other.IntentHigh &&
                   IntentLow == other.IntentLow;
        }

        public override bool Equals(object obj)
        {
            return obj is HostCommandIntentKey &&
                   Equals((HostCommandIntentKey)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = Combine(hash, SessionEpoch);
                hash = Combine(hash, ActorSteamId);
                hash = Combine(hash, IntentHigh);
                hash = Combine(hash, IntentLow);
                return hash;
            }
        }

        private static int Combine(int hash, ulong value)
        {
            return (hash * 31) ^ (int)value ^ (int)(value >> 32);
        }
    }

    /// <summary>
    /// One remembered intent. The dispatcher holds it from the moment the gate
    /// authorizes the first attempt until that attempt ends, and hands it
    /// back to the ledger to settle; nothing else reads or writes it.
    /// </summary>
    internal sealed class HostCommandIntentTicket
    {
        internal HostCommandIntentKey Key;
        internal string HandlerToken;
        internal byte[] PayloadFingerprint;
        internal ulong OperationId;
        internal HostCommandIntentState State;
        internal ActorOperationReceipt Receipt;
    }

    /// <summary>
    /// Decision D3, step 2: within one session epoch, one player action is
    /// applied once. For a route that requires a semantic intent ID, the
    /// ledger remembers (session epoch, authenticated actor, intent ID) with
    /// the identity of the command it was first used for, the route and the
    /// fingerprint of its payload, and with how its first attempt ended. A
    /// later request that carries the same intent is judged against that
    /// memory before the receipt gate is asked anything, so the same
    /// command under a fresh operation ID is answered with the original
    /// outcome and is never executed again.
    ///
    /// <list type="bullet">
    /// <item>Same command, applied: <see cref="HostCommandIntentVerdict.Replay"/>.
    /// The outcome is the first attempt's own receipt, whether it committed
    /// or was deterministically rejected.</item>
    /// <item>Same command, first attempt still running:
    /// <see cref="HostCommandIntentVerdict.Running"/>. The dispatcher is
    /// synchronous, so a request can meet a running attempt only from inside
    /// the handler (a command the handler dispatches itself), and it must not
    /// start a second execution of the same action.</item>
    /// <item>Same command, first attempt ended unknown:
    /// <see cref="HostCommandIntentVerdict.Indeterminate"/>, for every later
    /// operation ID. The handler may have changed the host, so the action is
    /// never tried again under this intent.</item>
    /// <item>Another route or another payload under the same intent:
    /// <see cref="HostCommandIntentVerdict.Conflict"/>. An intent names one
    /// command.</item>
    /// <item>An intent nobody remembers is <see cref="HostCommandIntentVerdict.New"/>.
    /// An attempt the host refused before the gate authorized it leaves
    /// nothing here: it never ran, and the same intent may be sent again
    /// under any operation ID.</item>
    /// </list>
    ///
    /// The ledger is bounded per actor and for the session, and it never
    /// evicts. At the bound a new intent is turned away
    /// (<see cref="HostCommandIntentVerdict.Full"/>, which the dispatcher
    /// answers as a capacity refusal) instead of making room by forgetting an
    /// old one, because a forgotten intent is one that a resend can apply
    /// again. The bounds default to the receipt gate's own: every remembered
    /// intent is the first attempt of one receipt, so the ledger can never
    /// hold more than the gate does, and it adds no way to run out that the
    /// gate does not have. An entry stays when its player leaves, because a
    /// player who rejoins in the same epoch can resend an action that
    /// applied; the whole ledger goes with the epoch, which the dispatcher
    /// signals by clearing it.
    ///
    /// Memory only, so it knows nothing across a host restart: that is the
    /// durable index, a later step. It does not bind operation IDs to
    /// intents; an operation ID that a sender reuses under another intent is
    /// still judged by the receipt gate as the same request. Not
    /// synchronized: it belongs to the one thread that dispatches host
    /// commands, and its methods call out to nothing, so a handler that
    /// dispatches a child command from inside Execute meets it consistently.
    /// </summary>
    public sealed class HostCommandIntentLedger
    {
        /// <summary>
        /// Taken from the gate rather than restated: a ledger as large as the
        /// receipt table can never refuse an intent before the gate would.
        /// </summary>
        public const int DefaultCapacity =
            ActorOperationReceiptGate.DefaultCapacity;

        public const int DefaultPerActorCapacity =
            ActorOperationReceiptGate.DefaultPerActorCapacity;

        public const int MaximumCapacity =
            ActorOperationReceiptGate.MaximumCapacity;

        private readonly Dictionary<HostCommandIntentKey, HostCommandIntentTicket>
            entries =
                new Dictionary<HostCommandIntentKey, HostCommandIntentTicket>();
        private readonly int capacity;
        private readonly int perActorCapacity;

        public HostCommandIntentLedger()
            : this(DefaultCapacity, DefaultPerActorCapacity)
        {
        }

        public HostCommandIntentLedger(int capacity, int perActorCapacity)
        {
            if (capacity <= 0 || capacity > MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (perActorCapacity <= 0 || perActorCapacity > capacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(perActorCapacity));
            }

            this.capacity = capacity;
            this.perActorCapacity = perActorCapacity;
        }

        /// <summary>How many intents the session may remember.</summary>
        public int Capacity => capacity;

        /// <summary>How many of them one actor may hold.</summary>
        public int PerActorCapacity => perActorCapacity;

        /// <summary>How many intents are remembered now, in any state.</summary>
        public int Count => entries.Count;

        /// <summary>How many of the remembered intents belong to the actor.</summary>
        public int GetCount(ulong actorSteamId)
        {
            int count = 0;
            foreach (HostCommandIntentKey key in entries.Keys)
            {
                if (key.ActorSteamId == actorSteamId)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Forget everything. This is the only way an intent leaves the
        /// ledger: a new session epoch starts empty, and a frame of an earlier
        /// epoch is refused before it can reach the ledger.
        /// </summary>
        public void Clear()
        {
            entries.Clear();
        }

        /// <summary>
        /// What the ledger says about this request's intent. It changes
        /// nothing. The outcome is set only for
        /// <see cref="HostCommandIntentVerdict.Replay"/>.
        /// </summary>
        internal HostCommandIntentVerdict Check(
            HostCommandRequest request,
            out ActorOperationReceipt outcome)
        {
            return Classify(
                request,
                out HostCommandIntentKey _,
                out byte[] _,
                out HostCommandIntentTicket _,
                out outcome);
        }

        /// <summary>
        /// Remember a new intent as running. It is called only after the
        /// receipt gate has authorized the first attempt, so the actor, the
        /// session, the route and the heads have all been judged before the
        /// ledger holds anything. Anything but
        /// <see cref="HostCommandIntentVerdict.New"/> means nothing was
        /// remembered and the attempt must not run.
        /// </summary>
        internal HostCommandIntentVerdict Begin(
            HostCommandRequest request,
            out HostCommandIntentTicket ticket)
        {
            ticket = null;
            HostCommandIntentVerdict verdict = Classify(
                request,
                out HostCommandIntentKey key,
                out byte[] fingerprint,
                out HostCommandIntentTicket _,
                out ActorOperationReceipt _);
            if (verdict != HostCommandIntentVerdict.New)
                return verdict;

            ticket = new HostCommandIntentTicket
            {
                Key = key,
                HandlerToken = request.HandlerToken,
                PayloadFingerprint = fingerprint,
                OperationId = request.OperationId,
                State = HostCommandIntentState.Running
            };
            entries.Add(key, ticket);
            return HostCommandIntentVerdict.New;
        }

        /// <summary>
        /// End a running intent with the attempt's terminal receipt, or with
        /// none when the attempt ended without one. A receipt is kept only if
        /// it is the first attempt's own: committed or deterministically
        /// rejected, for the same session epoch, actor, operation, route and
        /// payload. Anything else, and no receipt at all, leaves the intent
        /// unknown for good. A ticket that is not the ledger's live one, or
        /// that has already ended, is ignored. It never throws.
        /// </summary>
        internal void Settle(
            HostCommandIntentTicket ticket,
            ActorOperationReceipt receipt)
        {
            if (ticket == null ||
                ticket.State != HostCommandIntentState.Running ||
                !entries.TryGetValue(
                    ticket.Key,
                    out HostCommandIntentTicket live) ||
                !object.ReferenceEquals(live, ticket))
            {
                return;
            }

            if (receipt != null && BelongsTo(ticket, receipt))
            {
                ticket.Receipt = receipt;
                ticket.State = HostCommandIntentState.Applied;
            }
            else
            {
                ticket.State = HostCommandIntentState.Unknown;
            }
        }

        public static string GetDiagnosticCode(HostCommandIntentVerdict verdict)
        {
            switch (verdict)
            {
                case HostCommandIntentVerdict.None:
                    return "host_command_intent.none";
                case HostCommandIntentVerdict.New:
                    return "host_command_intent.new";
                case HostCommandIntentVerdict.Replay:
                    return "host_command_intent.replay";
                case HostCommandIntentVerdict.Running:
                    return "host_command_intent.running";
                case HostCommandIntentVerdict.Indeterminate:
                    return "host_command_intent.indeterminate";
                case HostCommandIntentVerdict.Conflict:
                    return "host_command_intent.conflict";
                case HostCommandIntentVerdict.Full:
                    return "host_command_intent.full";
                default:
                    return "host_command_intent.unknown";
            }
        }

        private HostCommandIntentVerdict Classify(
            HostCommandRequest request,
            out HostCommandIntentKey key,
            out byte[] fingerprint,
            out HostCommandIntentTicket known,
            out ActorOperationReceipt outcome)
        {
            key = default(HostCommandIntentKey);
            fingerprint = null;
            known = null;
            outcome = null;
            if (request == null || !request.HasSemanticIntentId)
                return HostCommandIntentVerdict.None;

            byte[] intent = request.GetSemanticIntentId();
            key = new HostCommandIntentKey(
                request.SessionEpoch,
                request.ActorSteamId,
                ReadUInt64(intent, 0),
                ReadUInt64(intent, 8));
            fingerprint = request.ComputePayloadFingerprint();

            if (!entries.TryGetValue(key, out known))
            {
                return entries.Count < capacity &&
                       GetCount(request.ActorSteamId) < perActorCapacity
                    ? HostCommandIntentVerdict.New
                    : HostCommandIntentVerdict.Full;
            }

            if (!string.Equals(
                    known.HandlerToken,
                    request.HandlerToken,
                    StringComparison.Ordinal) ||
                !HostCommandContract.BytesEqual(
                    known.PayloadFingerprint,
                    fingerprint))
            {
                return HostCommandIntentVerdict.Conflict;
            }

            switch (known.State)
            {
                case HostCommandIntentState.Running:
                    return HostCommandIntentVerdict.Running;
                case HostCommandIntentState.Applied:
                    outcome = known.Receipt;
                    return HostCommandIntentVerdict.Replay;
                default:
                    return HostCommandIntentVerdict.Indeterminate;
            }
        }

        private static bool BelongsTo(
            HostCommandIntentTicket ticket,
            ActorOperationReceipt receipt)
        {
            return (receipt.State == ActorOperationReceiptState.Committed ||
                    receipt.State ==
                        ActorOperationReceiptState.DeterministicallyRejected) &&
                   receipt.Metadata != null &&
                   receipt.Metadata.SessionEpoch == ticket.Key.SessionEpoch &&
                   receipt.Metadata.ActorSteamId == ticket.Key.ActorSteamId &&
                   receipt.Metadata.OperationId == ticket.OperationId &&
                   string.Equals(
                       receipt.Metadata.TriggerIdentity.HandlerToken,
                       ticket.HandlerToken,
                       StringComparison.Ordinal) &&
                   HostCommandContract.BytesEqual(
                       receipt.GetPayloadFingerprint(),
                       ticket.PayloadFingerprint);
        }

        private static ulong ReadUInt64(byte[] bytes, int offset)
        {
            ulong value = 0UL;
            for (int index = 7; index >= 0; index--)
                value = (value << 8) | bytes[offset + index];
            return value;
        }
    }
}
