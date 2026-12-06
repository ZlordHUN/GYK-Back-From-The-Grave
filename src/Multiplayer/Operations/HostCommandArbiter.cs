using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Why the arbiter did not commit a command, as the host knows it. This
    /// is the host-side reason and says more than the wire may: the wire
    /// answer is still a <see cref="HostCommandRefusal"/> or a status
    /// disposition, and <see cref="HostCommandArbiter.GetWireRefusal"/> is
    /// the one table that maps this set onto it. The set is closed, carries
    /// nothing a peer wrote, and zero means that nothing was refused.
    /// </summary>
    public enum HostCommandRejection : byte
    {
        None = 0,
        InvalidRequest = 1,
        ActorMismatch = 2,
        SessionEpochMismatch = 3,
        CapacityExceeded = 4,
        RateLimited = 5,
        ArbiterBusy = 6,
        ResourceHeld = 7,
        LostArbitration = 8,
        ResourceRetired = 9,
        ResourceIndeterminate = 10,
        StaleResourceRevision = 11,
        FutureResourceRevision = 12,
        StaleCampaignRevision = 13,
        FutureCampaignRevision = 14,
        StaleCharacterRevision = 15,
        FutureCharacterRevision = 16,
        TriggerMismatch = 17,
        ParentUnavailable = 18,
        PayloadInvalid = 19,
        AuthorityUnavailable = 20,
        DuplicateInFlight = 21,
        DuplicateConflict = 22,
        DuplicateIndeterminate = 23,
        OutcomeUnknown = 24
    }

    /// <summary>
    /// What the typed host handler derived from one command before it is
    /// queued: which resource the command contends for, how that resource
    /// excludes concurrent commands, and how to read the authority's current
    /// heads and trigger for the actor. The key and the authority reader are
    /// the host's own; the only value that originates with the sender is the
    /// resource revision it claims to have seen, and that is compared, never
    /// applied. Each combination has one representation, so two handlers
    /// cannot describe the same intent in two ways.
    /// </summary>
    public sealed class HostCommandResolution
    {
        private HostCommandResolution(
            HostCommandResourceKey key,
            HostCommandResourceMode mode,
            ulong expectedResourceRevision,
            Func<ActorOperationIdentityContext,
                ActorOperationAuthoritySnapshot> resolveAuthority,
            bool releaseHoldOnCommit,
            bool retireOnCommit)
        {
            Key = key;
            Mode = mode;
            ExpectedResourceRevision = expectedResourceRevision;
            ResolveAuthority = resolveAuthority;
            ReleaseHoldOnCommit = releaseHoldOnCommit;
            RetireOnCommit = retireOnCommit;
        }

        public HostCommandResourceKey Key { get; }
        public HostCommandResourceMode Mode { get; }

        /// <summary>
        /// The resource revision the sender acted on. Only an optimistic
        /// command has one; an exclusive hold is not conditional on it.
        /// </summary>
        public ulong ExpectedResourceRevision { get; }

        /// <summary>A commit ends the actor's hold instead of keeping it.</summary>
        public bool ReleaseHoldOnCommit { get; }

        /// <summary>
        /// A commit consumes the resource: no later command may act on it
        /// for the rest of the session epoch.
        /// </summary>
        public bool RetireOnCommit { get; }

        internal Func<ActorOperationIdentityContext,
            ActorOperationAuthoritySnapshot> ResolveAuthority { get; }

        /// <summary>
        /// The general form: the caller supplies the authority reader the
        /// receipt gate will call. It is called once before admission, again
        /// before execution and again before the result is recorded, so it
        /// must read the live heads every time and must not begin, complete
        /// or abandon an operation.
        /// </summary>
        public static bool TryCreate(
            HostCommandResourceKey key,
            HostCommandResourceMode mode,
            ulong expectedResourceRevision,
            Func<ActorOperationIdentityContext,
                ActorOperationAuthoritySnapshot> resolveAuthority,
            bool releaseHoldOnCommit,
            bool retireOnCommit,
            out HostCommandResolution resolution)
        {
            resolution = null;
            if (!key.IsValid ||
                !HostCommandResources.IsDefined(mode) ||
                resolveAuthority == null)
            {
                return false;
            }
            if (mode == HostCommandResourceMode.OptimisticRevision &&
                releaseHoldOnCommit)
            {
                // An optimistic command never takes a hold, so it has none
                // to give back.
                return false;
            }
            if (mode == HostCommandResourceMode.ExclusiveHold &&
                (expectedResourceRevision != 0UL ||
                 (releaseHoldOnCommit && retireOnCommit)))
            {
                return false;
            }

            resolution = new HostCommandResolution(
                key,
                mode,
                expectedResourceRevision,
                resolveAuthority,
                releaseHoldOnCommit,
                retireOnCommit);
            return true;
        }

        /// <summary>
        /// The usual form: heads and epoch come from the session's authority
        /// (the head ledger), and the trigger is the one the handler derived
        /// from the payload. The reader refuses an actor the authority does
        /// not currently admit, so a command queued by a player who has
        /// since left cannot be admitted against that player's old heads.
        /// </summary>
        public static bool TryCreate(
            HostCommandResourceKey key,
            HostCommandResourceMode mode,
            ulong expectedResourceRevision,
            IHostCommandAuthority authority,
            ActorOperationTriggerIdentity expectedTrigger,
            bool releaseHoldOnCommit,
            bool retireOnCommit,
            out HostCommandResolution resolution)
        {
            resolution = null;
            if (authority == null ||
                !ActorOperationTriggerIdentity.IsValid(expectedTrigger))
            {
                return false;
            }

            return TryCreate(
                key,
                mode,
                expectedResourceRevision,
                delegate(ActorOperationIdentityContext identity)
                {
                    ulong actorSteamId = identity.AuthenticatedActorSteamId;
                    if (!authority.IsAdmittedActor(actorSteamId))
                        return null;
                    ulong sessionEpoch = authority.CurrentSessionEpoch;
                    if (!authority.TryGetHeads(
                            actorSteamId,
                            out ulong campaignRevision,
                            out ulong characterRevision))
                    {
                        return null;
                    }
                    return ActorOperationAuthoritySnapshot.TryCreate(
                        sessionEpoch,
                        campaignRevision,
                        characterRevision,
                        expectedTrigger,
                        out ActorOperationAuthoritySnapshot snapshot)
                        ? snapshot
                        : null;
                },
                releaseHoldOnCommit,
                retireOnCommit,
                out resolution);
        }
    }

    /// <summary>
    /// One authenticated command waiting for its round. A ticket exists only
    /// after the claimed actor was bound to the transport sender and the
    /// host's epoch, so everything the round reads from it is already an
    /// authenticated identity and not a peer's claim.
    /// </summary>
    public sealed class HostCommandTicket
    {
        internal HostCommandTicket(
            HostCommandRequest request,
            ActorOperationIdentityContext identity,
            HostCommandResolution resolution,
            byte[] payloadFingerprint,
            ulong sequence)
        {
            Request = request;
            Identity = identity;
            Resolution = resolution;
            PayloadFingerprint = payloadFingerprint;
            Sequence = sequence;
        }

        public HostCommandRequest Request { get; }
        public HostCommandResolution Resolution { get; }
        public ulong ActorSteamId => Identity.AuthenticatedActorSteamId;
        public ulong SessionEpoch => Identity.SessionEpoch;
        public ulong OperationId => Identity.OperationId;
        public HostCommandResourceKey Key => Resolution.Key;

        internal ActorOperationIdentityContext Identity { get; }
        internal byte[] PayloadFingerprint { get; }
        internal ulong Sequence { get; }
        internal byte[] Rank { get; set; }
    }

    /// <summary>
    /// What became of one ticket. Committed and Rejected carry the gate's
    /// receipt, and a replay carries the very receipt the first answer was
    /// built from. Every other disposition names its reason in
    /// <see cref="Rejection"/> and states the heads and the resource
    /// revision the host had when it decided, so a sender that may try
    /// again knows what to refresh. Gate failures and a thrown exception are
    /// kept for the host's own log and never go to a peer.
    /// </summary>
    public sealed class HostCommandDecision
    {
        internal HostCommandDecision(HostCommandTicket ticket)
        {
            Ticket = ticket;
        }

        public HostCommandTicket Ticket { get; }
        public HostCommandDisposition Disposition { get; internal set; }
        public HostCommandRejection Rejection { get; internal set; }

        /// <summary>True when the receipt predates this round.</summary>
        public bool Replayed { get; internal set; }

        /// <summary>The receipt of a Committed or Rejected decision; otherwise null.</summary>
        public ActorOperationReceipt Receipt { get; internal set; }

        /// <summary>
        /// Campaign head to state with the answer: the receipt's resulting
        /// head, or the current head when nothing was recorded. Zero when
        /// the authority could not state it; both heads are known or both
        /// are zero.
        /// </summary>
        public ulong CampaignRevision { get; internal set; }

        public ulong CharacterRevision { get; internal set; }

        /// <summary>
        /// The resource's revision after this decision; zero for a resource
        /// that has been retired.
        /// </summary>
        public ulong ResourceRevision { get; internal set; }

        public ActorOperationGateFailure GateFailure { get; internal set; }
        public ActorOperationFailure AuthorityFailure { get; internal set; }

        /// <summary>
        /// True once the command's own execution was entered. It separates
        /// an unknown outcome in which host state may have changed from one
        /// in which nothing ran.
        /// </summary>
        public bool HandlerInvoked { get; internal set; }

        /// <summary>
        /// An exception host code threw while this ticket was resolved. Its
        /// message may quote payload values and must not be relayed.
        /// </summary>
        public Exception Fault { get; internal set; }

        /// <summary>
        /// Whether the same intent may succeed if it is submitted again
        /// after the cause clears or the sender refreshes its view.
        /// </summary>
        public bool IsRetryable => HostCommandArbiter.IsRetryable(Rejection);

        /// <summary>
        /// The wire answer for this decision, built with the existing result
        /// factories so it obeys every rule a dispatcher answer obeys. The
        /// wire has no value for a resource-level reason yet; see
        /// <see cref="HostCommandArbiter.GetWireRefusal"/> for what the
        /// sender is told instead.
        /// </summary>
        public bool TryCreateResult(
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            switch (Disposition)
            {
                case HostCommandDisposition.Committed:
                case HostCommandDisposition.Rejected:
                    return HostCommandResult.TryFromReceipt(
                        Receipt,
                        Replayed,
                        out result,
                        out failure);
                case HostCommandDisposition.Refused:
                    return HostCommandResult.TryCreateRefusal(
                        Ticket.Request.Metadata,
                        HostCommandArbiter.GetWireRefusal(Rejection),
                        CampaignRevision,
                        CharacterRevision,
                        Ticket.PayloadFingerprint,
                        out result,
                        out failure);
                case HostCommandDisposition.Busy:
                case HostCommandDisposition.Conflict:
                case HostCommandDisposition.Indeterminate:
                    return HostCommandResult.TryCreateStatus(
                        Ticket.Request.Metadata,
                        Disposition,
                        CampaignRevision,
                        CharacterRevision,
                        Ticket.PayloadFingerprint,
                        out result,
                        out failure);
                default:
                    result = null;
                    failure = HostCommandCodecFailure.InvalidDisposition;
                    return false;
            }
        }
    }

    /// <summary>
    /// Decides, for every command of one round, who may act on a contended
    /// resource. It adds exactly two things to the Phase A receipt gate and
    /// forks neither: a bounded table of per-resource revisions and holds,
    /// and an order of resolution that does not depend on arrival. Identity
    /// is still bound by the Phase A identity context, replay, conflict and
    /// the exact-equality head rule are still the gate's, and a commit is
    /// still whatever the gate recorded.
    ///
    /// A round is the set of commands queued since the last one. The host
    /// queues its own actions like everyone else's, then resolves the round:
    /// tickets are grouped by resource, the groups are taken in key order
    /// and the members of a group in tie-break order, so the same set of
    /// commands produces the same decisions whatever order it arrived in,
    /// and being the host or having the lowest Steam ID wins nothing.
    ///
    /// The resource check runs inside the authority reader the gate calls
    /// on a receipt miss. That placement is the point: an exact retry is
    /// answered from its receipt before any resource state is looked at, and
    /// a command that loses on the resource makes the reader decline, so the
    /// gate reserves nothing for it. A refusal never leaves a receipt.
    ///
    /// Not synchronized. The gate binds a reservation to the thread that
    /// made it, so every member must be called from the one thread that
    /// applies host commands. Nothing here reads a clock.
    /// </summary>
    public sealed class HostCommandArbiter
    {
        public const int DefaultMaximumResources = 4096;
        public const int DefaultMaximumPendingPerRound = 256;
        public const int DefaultMaximumPendingPerActor = 32;
        public const int DefaultMaximumRetired = 1024;
        public const int MaximumTableCapacity = 65536;

        /// <summary>
        /// One resource's arbitration state. The record exists only for a
        /// resource that has been committed or left in an unknown state, and
        /// its revision is never reused: every change takes the next value
        /// of one counter shared by all resources.
        /// </summary>
        private sealed class ResourceRecord
        {
            public ulong Revision;
            public ulong HoldOwnerSteamId;
            public ulong HoldOperationId;
            public ulong HoldRound;
            public bool Indeterminate;
            public ulong PinnedRound;
        }

        private sealed class CanonicalOrder : IComparer<HostCommandTicket>
        {
            public int Compare(HostCommandTicket left, HostCommandTicket right)
            {
                int byKey = left.Key.CompareTo(right.Key);
                if (byKey != 0)
                    return byKey;
                int byRank = HostCommandTieBreak.Compare(
                    left.Rank,
                    left.ActorSteamId,
                    left.OperationId,
                    right.Rank,
                    right.ActorSteamId,
                    right.OperationId);
                if (byRank != 0)
                    return byRank;
                int byPayload = HostCommandResources.CompareBytes(
                    left.PayloadFingerprint,
                    right.PayloadFingerprint);
                if (byPayload != 0)
                    return byPayload;
                // Only two submissions of the very same request reach this
                // point; whichever is taken first, one executes and the
                // other replays it.
                if (left.Sequence == right.Sequence)
                    return 0;
                return left.Sequence < right.Sequence ? -1 : 1;
            }
        }

        private static readonly CanonicalOrder Order = new CanonicalOrder();

        private readonly ActorOperationReceiptGate gate;
        private readonly int maximumResources;
        private readonly int maximumPendingPerRound;
        private readonly int maximumPendingPerActor;
        private readonly int maximumRetired;
        private readonly Dictionary<HostCommandResourceKey, ResourceRecord>
            records =
                new Dictionary<HostCommandResourceKey, ResourceRecord>();
        private readonly HashSet<HostCommandResourceKey> retired =
            new HashSet<HostCommandResourceKey>();
        private readonly List<HostCommandTicket> pending =
            new List<HostCommandTicket>();
        private ulong sessionEpoch;
        private ulong revisionCounter;
        private ulong evictedFloor;
        private ulong round;
        private ulong nextSequence;
        private bool resolving;

        public HostCommandArbiter(ActorOperationReceiptGate gate)
            : this(
                gate,
                DefaultMaximumResources,
                DefaultMaximumPendingPerRound,
                DefaultMaximumPendingPerActor,
                DefaultMaximumRetired)
        {
        }

        public HostCommandArbiter(
            ActorOperationReceiptGate gate,
            int maxResources,
            int maxPendingPerRound,
            int maxPendingPerActor,
            int maxRetired)
        {
            if (gate == null)
                throw new ArgumentNullException(nameof(gate));
            if (maxResources <= 0 || maxResources > MaximumTableCapacity)
                throw new ArgumentOutOfRangeException(nameof(maxResources));
            if (maxPendingPerRound <= 0 ||
                maxPendingPerRound > MaximumTableCapacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxPendingPerRound));
            }
            if (maxPendingPerActor <= 0 ||
                maxPendingPerActor > maxPendingPerRound)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxPendingPerActor));
            }
            if (maxRetired <= 0 || maxRetired > MaximumTableCapacity)
                throw new ArgumentOutOfRangeException(nameof(maxRetired));

            this.gate = gate;
            maximumResources = maxResources;
            maximumPendingPerRound = maxPendingPerRound;
            maximumPendingPerActor = maxPendingPerActor;
            maximumRetired = maxRetired;
        }

        public int MaximumResources => maximumResources;
        public int MaximumPendingPerRound => maximumPendingPerRound;
        public int MaximumPendingPerActor => maximumPendingPerActor;
        public int MaximumRetired => maximumRetired;
        public int PendingCount => pending.Count;
        public int ResourceCount => records.Count;
        public int RetiredCount => retired.Count;

        /// <summary>
        /// The epoch whose holds and revisions this arbiter currently keeps,
        /// or zero before the first accepted command and after a reset.
        /// </summary>
        public ulong SessionEpoch => sessionEpoch;

        /// <summary>
        /// Queue one command for the next round. The claimed actor is bound
        /// to the authenticated transport sender and the host's epoch first;
        /// a command that fails that is never queued and never judged
        /// against a resource. The host's own actions come through here with
        /// the host's Steam ID as the sender. No resource state is read or
        /// changed: every decision about the resource is taken when the
        /// round is resolved, which is what keeps the outcome independent of
        /// the order in which commands were queued.
        /// </summary>
        public HostCommandRejection Submit(
            HostCommandRequest request,
            ulong authenticatedSenderSteamId,
            ulong currentSessionEpoch,
            HostCommandResolution resolution,
            out HostCommandTicket ticket)
        {
            ticket = null;
            if (resolving)
                return HostCommandRejection.ArbiterBusy;
            if (request == null || resolution == null)
                return HostCommandRejection.InvalidRequest;
            if (!ActorOperationIdentityContext.TryAuthenticate(
                    request.Metadata,
                    authenticatedSenderSteamId,
                    currentSessionEpoch,
                    out ActorOperationIdentityContext identity,
                    out ActorOperationFailure identityFailure))
            {
                if (identityFailure == ActorOperationFailure.ActorMismatch)
                    return HostCommandRejection.ActorMismatch;
                return identityFailure ==
                       ActorOperationFailure.SessionEpochMismatch
                    ? HostCommandRejection.SessionEpochMismatch
                    : HostCommandRejection.InvalidRequest;
            }

            if (sessionEpoch != currentSessionEpoch)
            {
                // A new application session has a new roster and a new
                // world: no hold, revision or queued command of the previous
                // one may follow anyone into it.
                ClearState();
                sessionEpoch = currentSessionEpoch;
            }

            if (pending.Count >= maximumPendingPerRound)
                return HostCommandRejection.CapacityExceeded;
            int queuedByActor = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].ActorSteamId == authenticatedSenderSteamId)
                    queuedByActor++;
            }
            if (queuedByActor >= maximumPendingPerActor)
                return HostCommandRejection.RateLimited;

            ticket = new HostCommandTicket(
                request,
                identity,
                resolution,
                request.ComputePayloadFingerprint(),
                nextSequence++);
            pending.Add(ticket);
            return HostCommandRejection.None;
        }

        /// <summary>
        /// Resolve every queued command and return one decision per ticket,
        /// in the order they were resolved. execute performs the mutation of
        /// one admitted command inside the gate's execution scope and
        /// returns its terminal result; it runs at most once per operation.
        /// publish, when given, receives each decision after the whole round
        /// is settled, so a publisher may queue commands or release holds.
        /// A publisher that throws does not cost the other decisions their
        /// publication; the first such exception is rethrown, wrapped, after
        /// all of them were offered.
        /// </summary>
        public HostCommandDecision[] ResolveRound(
            Func<HostCommandTicket, ActorOperationContext,
                ActorOperationTerminalResult> execute,
            Action<HostCommandDecision> publish)
        {
            if (execute == null)
                throw new ArgumentNullException(nameof(execute));
            if (resolving)
            {
                throw new InvalidOperationException(
                    "A host command round is already being resolved.");
            }

            HostCommandTicket[] tickets = pending.ToArray();
            pending.Clear();
            var decisions = new HostCommandDecision[tickets.Length];
            if (tickets.Length == 0)
                return decisions;

            round++;
            resolving = true;
            try
            {
                // Ranks are taken from the state every contender could have
                // seen: the revision each resource had before this round
                // changed anything.
                for (int i = 0; i < tickets.Length; i++)
                {
                    HostCommandTicket ticket = tickets[i];
                    if (records.TryGetValue(
                            ticket.Key,
                            out ResourceRecord existing))
                    {
                        existing.PinnedRound = round;
                    }
                    HostCommandTieBreak.TryRank(
                        ticket.SessionEpoch,
                        ticket.Key,
                        CurrentRevision(ticket.Key),
                        ticket.ActorSteamId,
                        out byte[] rank);
                    ticket.Rank = rank;
                }
                Array.Sort(tickets, Order);

                ulong groupStartRevision = 0UL;
                for (int i = 0; i < tickets.Length; i++)
                {
                    HostCommandTicket ticket = tickets[i];
                    if (i == 0 || tickets[i - 1].Key != ticket.Key)
                        groupStartRevision = CurrentRevision(ticket.Key);
                    decisions[i] = Resolve(
                        ticket,
                        groupStartRevision,
                        execute);
                }
            }
            finally
            {
                resolving = false;
            }

            if (publish != null)
            {
                Exception publishFault = null;
                for (int i = 0; i < decisions.Length; i++)
                {
                    try
                    {
                        publish(decisions[i]);
                    }
                    catch (Exception fault)
                    {
                        if (publishFault == null)
                            publishFault = fault;
                    }
                }
                if (publishFault != null)
                {
                    throw new InvalidOperationException(
                        "A host command decision publisher threw.",
                        publishFault);
                }
            }
            return decisions;
        }

        /// <summary>
        /// End one hold. The operation ID is the token: only the operation
        /// that acquired the hold names it, so a late release for an earlier
        /// hold cannot free a hold the same player has taken since. A hold
        /// left by an unknown outcome is not released this way.
        /// </summary>
        public bool Release(
            HostCommandResourceKey key,
            ulong actorSteamId,
            ulong operationId)
        {
            if (resolving ||
                actorSteamId == 0UL ||
                operationId == 0UL ||
                !key.IsValid ||
                !records.TryGetValue(key, out ResourceRecord record) ||
                record.Indeterminate ||
                record.HoldOwnerSteamId != actorSteamId ||
                record.HoldOperationId != operationId)
            {
                return false;
            }

            ClearHold(record);
            return true;
        }

        /// <summary>
        /// A player left: end that player's holds and drop that player's
        /// queued commands, and say how many of each. A hold left by an
        /// unknown outcome stays, because the departure of the player says
        /// nothing about what the interrupted command did to the resource.
        /// Returns -1 and changes nothing while a round is being resolved.
        /// </summary>
        public int ReleaseActor(ulong actorSteamId, out int droppedPending)
        {
            droppedPending = 0;
            if (resolving)
                return -1;
            if (actorSteamId == 0UL)
                return 0;

            for (int i = pending.Count - 1; i >= 0; i--)
            {
                if (pending[i].ActorSteamId == actorSteamId)
                {
                    pending.RemoveAt(i);
                    droppedPending++;
                }
            }

            int released = 0;
            foreach (KeyValuePair<HostCommandResourceKey, ResourceRecord> pair
                     in records)
            {
                ResourceRecord record = pair.Value;
                if (record.HoldOwnerSteamId == actorSteamId &&
                    !record.Indeterminate)
                {
                    ClearHold(record);
                    released++;
                }
            }
            return released;
        }

        /// <summary>
        /// The authority declares a resource gone for the rest of the epoch.
        /// It is also the way out of an unknown outcome: once the host has
        /// established that the resource no longer exists, nothing may act
        /// on it again. Retiring twice is not an error. A full table is a
        /// typed refusal; a retired resource is never forgotten to make
        /// room, because forgetting it would make it claimable again.
        /// </summary>
        public HostCommandRejection Retire(HostCommandResourceKey key)
        {
            if (resolving)
                return HostCommandRejection.ArbiterBusy;
            if (!key.IsValid)
                return HostCommandRejection.InvalidRequest;
            if (retired.Contains(key))
                return HostCommandRejection.None;
            if (retired.Count >= maximumRetired)
                return HostCommandRejection.CapacityExceeded;

            records.Remove(key);
            retired.Add(key);
            return HostCommandRejection.None;
        }

        /// <summary>
        /// Forget every hold, revision, retirement and queued command. Used
        /// when the application session ends. Issued revisions are not
        /// reused afterwards: the counter keeps counting. False, and nothing
        /// changes, while a round is being resolved.
        /// </summary>
        public bool Reset()
        {
            if (resolving)
                return false;
            ClearState();
            sessionEpoch = 0UL;
            return true;
        }

        public bool IsRetired(HostCommandResourceKey key)
        {
            return key.IsValid && retired.Contains(key);
        }

        /// <summary>
        /// The revision a command must expect to act on the resource now.
        /// A resource without a record reports the floor, which is zero
        /// until an idle record has had to be forgotten to make room.
        /// </summary>
        public ulong GetResourceRevision(HostCommandResourceKey key)
        {
            if (!key.IsValid || retired.Contains(key))
                return 0UL;
            return CurrentRevision(key);
        }

        /// <summary>
        /// Read one resource's hold. False when nobody holds it.
        /// </summary>
        public bool TryGetHold(
            HostCommandResourceKey key,
            out ulong actorSteamId,
            out ulong operationId,
            out bool indeterminate)
        {
            actorSteamId = 0UL;
            operationId = 0UL;
            indeterminate = false;
            if (!key.IsValid ||
                !records.TryGetValue(key, out ResourceRecord record) ||
                record.HoldOwnerSteamId == 0UL)
            {
                return false;
            }

            actorSteamId = record.HoldOwnerSteamId;
            operationId = record.HoldOperationId;
            indeterminate = record.Indeterminate;
            return true;
        }

        /// <summary>
        /// Whether the same intent can still succeed. Stale, lost and held
        /// mean the sender acted on an old view or someone else was first:
        /// it may refresh and submit again under a fresh operation ID. The
        /// waiting reasons clear by themselves. Everything else, including
        /// every value this table does not know, is final for that intent.
        /// </summary>
        public static bool IsRetryable(HostCommandRejection rejection)
        {
            switch (rejection)
            {
                case HostCommandRejection.CapacityExceeded:
                case HostCommandRejection.RateLimited:
                case HostCommandRejection.ArbiterBusy:
                case HostCommandRejection.ResourceHeld:
                case HostCommandRejection.LostArbitration:
                case HostCommandRejection.StaleResourceRevision:
                case HostCommandRejection.StaleCampaignRevision:
                case HostCommandRejection.StaleCharacterRevision:
                case HostCommandRejection.ParentUnavailable:
                case HostCommandRejection.AuthorityUnavailable:
                case HostCommandRejection.DuplicateInFlight:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The refusal a sender is told for each host-side reason. The wire
        /// set is closed and this slice may not extend it, so the reasons it
        /// cannot express are mapped by what the sender must do, never by
        /// resemblance. A head mismatch in either direction is the stale
        /// head refusal the dispatcher already sends. Every resource-level
        /// reason is sent as a trigger mismatch: the sender stops, because
        /// the frame names a resource state the authority no longer
        /// resolves, and a blind retry of the same frame could at best
        /// commit an intent the player has since abandoned. A reason that
        /// is a status and not a refusal, a reason that must not be
        /// answered at all, and any unknown value map to None, which no
        /// refusal frame can carry.
        /// </summary>
        public static HostCommandRefusal GetWireRefusal(
            HostCommandRejection rejection)
        {
            switch (rejection)
            {
                case HostCommandRejection.SessionEpochMismatch:
                    return HostCommandRefusal.EpochMismatch;
                case HostCommandRejection.CapacityExceeded:
                    return HostCommandRefusal.Capacity;
                case HostCommandRejection.RateLimited:
                    return HostCommandRefusal.RateLimited;
                case HostCommandRejection.ArbiterBusy:
                case HostCommandRejection.AuthorityUnavailable:
                    return HostCommandRefusal.AuthorityUnavailable;
                case HostCommandRejection.ResourceHeld:
                case HostCommandRejection.LostArbitration:
                case HostCommandRejection.ResourceRetired:
                case HostCommandRejection.ResourceIndeterminate:
                case HostCommandRejection.StaleResourceRevision:
                case HostCommandRejection.FutureResourceRevision:
                case HostCommandRejection.TriggerMismatch:
                    return HostCommandRefusal.TriggerMismatch;
                case HostCommandRejection.StaleCampaignRevision:
                case HostCommandRejection.FutureCampaignRevision:
                    return HostCommandRefusal.StaleCampaignRevision;
                case HostCommandRejection.StaleCharacterRevision:
                case HostCommandRejection.FutureCharacterRevision:
                    return HostCommandRefusal.StaleCharacterRevision;
                case HostCommandRejection.ParentUnavailable:
                    return HostCommandRefusal.ParentUnavailable;
                case HostCommandRejection.PayloadInvalid:
                    return HostCommandRefusal.PayloadInvalid;
                default:
                    return HostCommandRefusal.None;
            }
        }

        /// <summary>
        /// The answer for a command that was refused before it was queued.
        /// No heads are stated: nothing was read for it. False for a reason
        /// that must not be answered, in particular a frame that names a
        /// player other than its sender, where any reply would be an answer
        /// about someone else's operation.
        /// </summary>
        public static bool TryCreateRefusalResult(
            HostCommandRequest request,
            HostCommandRejection rejection,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (request == null)
            {
                failure = HostCommandCodecFailure.MissingRequest;
                return false;
            }

            return HostCommandResult.TryCreateRefusal(
                request.Metadata,
                GetWireRefusal(rejection),
                0UL,
                0UL,
                request.ComputePayloadFingerprint(),
                out result,
                out failure);
        }

        public static string GetDiagnosticCode(HostCommandRejection rejection)
        {
            switch (rejection)
            {
                case HostCommandRejection.None:
                    return "host_command_arbiter.none";
                case HostCommandRejection.InvalidRequest:
                    return "host_command_arbiter.invalid_request";
                case HostCommandRejection.ActorMismatch:
                    return "host_command_arbiter.actor_mismatch";
                case HostCommandRejection.SessionEpochMismatch:
                    return "host_command_arbiter.session_epoch_mismatch";
                case HostCommandRejection.CapacityExceeded:
                    return "host_command_arbiter.capacity_exceeded";
                case HostCommandRejection.RateLimited:
                    return "host_command_arbiter.rate_limited";
                case HostCommandRejection.ArbiterBusy:
                    return "host_command_arbiter.arbiter_busy";
                case HostCommandRejection.ResourceHeld:
                    return "host_command_arbiter.resource_held";
                case HostCommandRejection.LostArbitration:
                    return "host_command_arbiter.lost_arbitration";
                case HostCommandRejection.ResourceRetired:
                    return "host_command_arbiter.resource_retired";
                case HostCommandRejection.ResourceIndeterminate:
                    return "host_command_arbiter.resource_indeterminate";
                case HostCommandRejection.StaleResourceRevision:
                    return "host_command_arbiter.stale_resource_revision";
                case HostCommandRejection.FutureResourceRevision:
                    return "host_command_arbiter.future_resource_revision";
                case HostCommandRejection.StaleCampaignRevision:
                    return "host_command_arbiter.stale_campaign_revision";
                case HostCommandRejection.FutureCampaignRevision:
                    return "host_command_arbiter.future_campaign_revision";
                case HostCommandRejection.StaleCharacterRevision:
                    return "host_command_arbiter.stale_character_revision";
                case HostCommandRejection.FutureCharacterRevision:
                    return "host_command_arbiter.future_character_revision";
                case HostCommandRejection.TriggerMismatch:
                    return "host_command_arbiter.trigger_mismatch";
                case HostCommandRejection.ParentUnavailable:
                    return "host_command_arbiter.parent_unavailable";
                case HostCommandRejection.PayloadInvalid:
                    return "host_command_arbiter.payload_invalid";
                case HostCommandRejection.AuthorityUnavailable:
                    return "host_command_arbiter.authority_unavailable";
                case HostCommandRejection.DuplicateInFlight:
                    return "host_command_arbiter.duplicate_in_flight";
                case HostCommandRejection.DuplicateConflict:
                    return "host_command_arbiter.duplicate_conflict";
                case HostCommandRejection.DuplicateIndeterminate:
                    return "host_command_arbiter.duplicate_indeterminate";
                case HostCommandRejection.OutcomeUnknown:
                    return "host_command_arbiter.outcome_unknown";
                default:
                    return "host_command_arbiter.unknown";
            }
        }

        private HostCommandDecision Resolve(
            HostCommandTicket ticket,
            ulong groupStartRevision,
            Func<HostCommandTicket, ActorOperationContext,
                ActorOperationTerminalResult> execute)
        {
            var decision = new HostCommandDecision(ticket);
            var probe = new RoundProbe(this, ticket, groupStartRevision);
            bool begun = gate.TryBegin(
                ticket.Identity,
                ticket.Request.GetCanonicalPayload(),
                probe.Resolve,
                out ActorOperationGateDisposition disposition,
                out ActorOperationLease lease,
                out ActorOperationReceipt receipt,
                out ActorOperationGateFailure gateFailure,
                out ActorOperationFailure authorityFailure);
            decision.GateFailure = gateFailure;
            decision.AuthorityFailure = authorityFailure;

            if (begun &&
                disposition == ActorOperationGateDisposition.Replay &&
                receipt != null)
            {
                AnswerFromReceipt(decision, receipt, true);
                return decision;
            }
            if (begun &&
                disposition == ActorOperationGateDisposition.Execute &&
                lease != null)
            {
                Execute(decision, ticket, probe, lease, execute);
                return decision;
            }

            if (disposition == ActorOperationGateDisposition.Busy)
            {
                decision.Disposition = HostCommandDisposition.Busy;
                decision.Rejection = HostCommandRejection.DuplicateInFlight;
            }
            else if (disposition == ActorOperationGateDisposition.Conflict)
            {
                decision.Disposition = HostCommandDisposition.Conflict;
                decision.Rejection = HostCommandRejection.DuplicateConflict;
            }
            else if (gateFailure ==
                     ActorOperationGateFailure.ReceiptIndeterminate)
            {
                decision.Disposition = HostCommandDisposition.Indeterminate;
                decision.Rejection =
                    HostCommandRejection.DuplicateIndeterminate;
            }
            else
            {
                decision.Disposition = HostCommandDisposition.Refused;
                decision.Rejection = Classify(
                    ticket,
                    probe,
                    gateFailure,
                    authorityFailure);
            }

            StateHeads(
                decision,
                probe.Consulted
                    ? probe.Captured
                    : probe.Query(ticket.Identity));
            decision.Fault = probe.Fault;
            decision.ResourceRevision = GetResourceRevision(ticket.Key);
            return decision;
        }

        private void Execute(
            HostCommandDecision decision,
            HostCommandTicket ticket,
            RoundProbe probe,
            ActorOperationLease lease,
            Func<HostCommandTicket, ActorOperationContext,
                ActorOperationTerminalResult> execute)
        {
            ActorOperationReceipt receipt = null;
            bool completed = false;
            bool invoked = false;
            try
            {
                completed = lease.TryRun(
                    delegate(ActorOperationContext context)
                    {
                        invoked = true;
                        return execute(ticket, context);
                    },
                    out receipt,
                    out ActorOperationGateFailure runFailure);
                decision.GateFailure = runFailure;
            }
            catch (Exception fault)
            {
                // The gate has already recorded the operation as having an
                // unknown outcome; the exception is kept for the host's log.
                decision.Fault = fault;
                completed = false;
            }
            finally
            {
                // A reservation that ended without a receipt becomes a
                // tombstone here instead of answering every retry with Busy.
                lease.Dispose();
            }

            decision.HandlerInvoked = invoked;
            if (decision.Fault == null)
                decision.Fault = probe.Fault;

            if (completed && receipt != null)
            {
                if (receipt.State == ActorOperationReceiptState.Committed)
                    ApplyCommit(ticket);
                AnswerFromReceipt(decision, receipt, false);
                return;
            }

            // Once the command's own code was entered nobody knows what it
            // did to the resource, so the resource fails closed: it keeps a
            // hold nobody can use and its revision moves, which refuses
            // every command stamped against the state before. When nothing
            // ran, nothing changed and the resource stays as it was.
            if (invoked)
                MarkIndeterminate(ticket);
            decision.Disposition = HostCommandDisposition.Indeterminate;
            decision.Rejection = HostCommandRejection.OutcomeUnknown;
            StateHeads(decision, probe.Query(ticket.Identity));
            if (decision.Fault == null)
                decision.Fault = probe.Fault;
            decision.ResourceRevision = GetResourceRevision(ticket.Key);
        }

        private void AnswerFromReceipt(
            HostCommandDecision decision,
            ActorOperationReceipt receipt,
            bool replayed)
        {
            decision.Disposition =
                receipt.State == ActorOperationReceiptState.Committed
                    ? HostCommandDisposition.Committed
                    : HostCommandDisposition.Rejected;
            decision.Rejection = HostCommandRejection.None;
            decision.Replayed = replayed;
            decision.Receipt = receipt;
            decision.CampaignRevision = receipt.ResultingCampaignRevision;
            decision.CharacterRevision = receipt.ResultingCharacterRevision;
            decision.ResourceRevision =
                GetResourceRevision(decision.Ticket.Key);
        }

        private static void StateHeads(
            HostCommandDecision decision,
            ActorOperationAuthoritySnapshot snapshot)
        {
            // A snapshot exists only with both heads known, so an answer
            // states both or neither.
            decision.CampaignRevision =
                snapshot == null ? 0UL : snapshot.CurrentCampaignRevision;
            decision.CharacterRevision =
                snapshot == null ? 0UL : snapshot.CurrentCharacterRevision;
        }

        /// <summary>
        /// Name the one reason a new operation was turned away. The
        /// resource's verdict comes first because it is the arbiter's own
        /// and it made the gate decline. For a head mismatch the gate says
        /// which head; the direction is read from the snapshot the gate
        /// judged, because a sender that is behind must refresh while one
        /// that is ahead of the host is wrong in a way no refresh repairs.
        /// Anything unforeseen is the authority being unavailable, which
        /// asks for nothing but a later attempt.
        /// </summary>
        private static HostCommandRejection Classify(
            HostCommandTicket ticket,
            RoundProbe probe,
            ActorOperationGateFailure gateFailure,
            ActorOperationFailure authorityFailure)
        {
            if (probe.ResourceRejection != HostCommandRejection.None)
                return probe.ResourceRejection;

            ActorOperationMetadata metadata = ticket.Request.Metadata;
            ActorOperationAuthoritySnapshot judged = probe.Captured;
            switch (gateFailure)
            {
                case ActorOperationGateFailure.AuthorityRejected:
                    switch (authorityFailure)
                    {
                        case ActorOperationFailure.CampaignRevisionMismatch:
                            return judged != null &&
                                   metadata.ExpectedCampaignRevision >
                                   judged.CurrentCampaignRevision
                                ? HostCommandRejection.FutureCampaignRevision
                                : HostCommandRejection.StaleCampaignRevision;
                        case ActorOperationFailure.CharacterRevisionMismatch:
                            return judged != null &&
                                   metadata.ExpectedCharacterRevision >
                                   judged.CurrentCharacterRevision
                                ? HostCommandRejection.FutureCharacterRevision
                                : HostCommandRejection.StaleCharacterRevision;
                        case ActorOperationFailure.TriggerIdentityMismatch:
                            return HostCommandRejection.TriggerMismatch;
                        case ActorOperationFailure.ParentOperationMismatch:
                            return HostCommandRejection.ParentUnavailable;
                        case ActorOperationFailure.SessionEpochMismatch:
                            return HostCommandRejection.SessionEpochMismatch;
                        default:
                            return HostCommandRejection.AuthorityUnavailable;
                    }
                case ActorOperationGateFailure.ParentReceiptUnavailable:
                case ActorOperationGateFailure.ParentContextMismatch:
                    return HostCommandRejection.ParentUnavailable;
                case ActorOperationGateFailure.CapacityExceeded:
                case ActorOperationGateFailure.ActorCapacityExceeded:
                    return HostCommandRejection.CapacityExceeded;
                case ActorOperationGateFailure.MissingCanonicalPayload:
                case ActorOperationGateFailure.OversizedCanonicalPayload:
                    return HostCommandRejection.PayloadInvalid;
                default:
                    return HostCommandRejection.AuthorityUnavailable;
            }
        }

        /// <summary>
        /// The resource's verdict on one command that has no receipt yet.
        /// It reads state and changes none. The table bounds are judged
        /// here as well, before anything is reserved, so a command is never
        /// executed whose outcome the tables could not then record.
        /// </summary>
        private HostCommandRejection CheckResource(
            HostCommandTicket ticket,
            ulong groupStartRevision)
        {
            HostCommandResolution resolution = ticket.Resolution;
            HostCommandResourceKey key = resolution.Key;
            if (retired.Contains(key))
                return HostCommandRejection.ResourceRetired;

            bool known = records.TryGetValue(key, out ResourceRecord record);
            if (known && record.Indeterminate)
                return HostCommandRejection.ResourceIndeterminate;
            if (known &&
                record.HoldOwnerSteamId != 0UL &&
                record.HoldOwnerSteamId != ticket.ActorSteamId)
            {
                return record.HoldRound == round
                    ? HostCommandRejection.LostArbitration
                    : HostCommandRejection.ResourceHeld;
            }

            if (resolution.Mode == HostCommandResourceMode.OptimisticRevision)
            {
                ulong current = known ? record.Revision : evictedFloor;
                ulong expected = resolution.ExpectedResourceRevision;
                if (expected > current)
                    return HostCommandRejection.FutureResourceRevision;
                if (expected < current)
                {
                    // Lost means the sender was right when the round began
                    // and another contender of this round was ranked first.
                    return expected == groupStartRevision &&
                           current != groupStartRevision
                        ? HostCommandRejection.LostArbitration
                        : HostCommandRejection.StaleResourceRevision;
                }
            }

            if (!known &&
                records.Count >= maximumResources &&
                FindEvictable() == null)
            {
                return HostCommandRejection.CapacityExceeded;
            }
            if (resolution.RetireOnCommit && retired.Count >= maximumRetired)
                return HostCommandRejection.CapacityExceeded;
            return HostCommandRejection.None;
        }

        private void ApplyCommit(HostCommandTicket ticket)
        {
            HostCommandResolution resolution = ticket.Resolution;
            if (resolution.RetireOnCommit)
            {
                records.Remove(resolution.Key);
                retired.Add(resolution.Key);
                return;
            }

            ResourceRecord record = EnsureRecord(resolution.Key);
            record.Revision = ++revisionCounter;
            if (resolution.Mode != HostCommandResourceMode.ExclusiveHold)
                return;
            if (resolution.ReleaseHoldOnCommit)
            {
                ClearHold(record);
            }
            else if (record.HoldOwnerSteamId == 0UL)
            {
                // A commit by the current holder keeps the hold and the
                // token of the operation that acquired it.
                record.HoldOwnerSteamId = ticket.ActorSteamId;
                record.HoldOperationId = ticket.OperationId;
                record.HoldRound = round;
            }
        }

        private void MarkIndeterminate(HostCommandTicket ticket)
        {
            ResourceRecord record = EnsureRecord(ticket.Key);
            record.Revision = ++revisionCounter;
            record.Indeterminate = true;
            if (record.HoldOwnerSteamId == 0UL)
            {
                record.HoldOwnerSteamId = ticket.ActorSteamId;
                record.HoldOperationId = ticket.OperationId;
                record.HoldRound = round;
            }
        }

        private static void ClearHold(ResourceRecord record)
        {
            record.HoldOwnerSteamId = 0UL;
            record.HoldOperationId = 0UL;
            record.HoldRound = 0UL;
        }

        private ulong CurrentRevision(HostCommandResourceKey key)
        {
            return records.TryGetValue(key, out ResourceRecord record)
                ? record.Revision
                : evictedFloor;
        }

        private ResourceRecord EnsureRecord(HostCommandResourceKey key)
        {
            if (records.TryGetValue(key, out ResourceRecord record))
                return record;
            if (records.Count >= maximumResources)
                Evict();

            record = new ResourceRecord
            {
                Revision = evictedFloor,
                PinnedRound = round
            };
            records.Add(key, record);
            return record;
        }

        /// <summary>
        /// Make room by forgetting the idle record that changed longest ago.
        /// Forgetting must not let an old revision be accepted again, so the
        /// forgotten revision becomes the floor that every resource without
        /// a record reports. A sender still holding an older revision of any
        /// forgotten resource is then stale, and a new commit always takes a
        /// revision above the floor. A record that is held, of unknown
        /// state, or contended in the current round is never forgotten.
        /// </summary>
        private void Evict()
        {
            ResourceRecord victim = FindEvictable();
            if (victim == null)
            {
                // CheckResource refuses a command before it runs when no
                // record can be made for it, and nothing may change the
                // table between that check and this call.
                throw new InvalidOperationException(
                    "The host command resource table has no evictable record.");
            }

            HostCommandResourceKey victimKey =
                default(HostCommandResourceKey);
            foreach (KeyValuePair<HostCommandResourceKey, ResourceRecord> pair
                     in records)
            {
                if (object.ReferenceEquals(pair.Value, victim))
                {
                    victimKey = pair.Key;
                    break;
                }
            }
            if (victim.Revision > evictedFloor)
                evictedFloor = victim.Revision;
            records.Remove(victimKey);
        }

        private ResourceRecord FindEvictable()
        {
            // Revisions are unique, so the lowest one names the same record
            // whatever order the table enumerates in.
            ResourceRecord victim = null;
            foreach (KeyValuePair<HostCommandResourceKey, ResourceRecord> pair
                     in records)
            {
                ResourceRecord candidate = pair.Value;
                if (candidate.HoldOwnerSteamId != 0UL ||
                    candidate.Indeterminate ||
                    candidate.PinnedRound == round)
                {
                    continue;
                }
                if (victim == null || candidate.Revision < victim.Revision)
                    victim = candidate;
            }
            return victim;
        }

        private void ClearState()
        {
            pending.Clear();
            records.Clear();
            retired.Clear();
            evictedFloor = 0UL;
        }

        /// <summary>
        /// The authority reader the gate calls for one ticket. The first
        /// call is the admission of a new operation: the resource is judged
        /// there, and a refusal is delivered by declining to state an
        /// authority, which the gate treats as a refusal that reserves
        /// nothing. Later calls are the gate re-reading the heads before
        /// execution and before it records the result; the resource was
        /// already granted to this ticket, so they only pass the heads
        /// through. Host code that throws is an authority that cannot
        /// answer, and the exception is kept instead of unwinding through
        /// the gate.
        /// </summary>
        private sealed class RoundProbe
        {
            private readonly HostCommandArbiter arbiter;
            private readonly HostCommandTicket ticket;
            private readonly ulong groupStartRevision;

            public RoundProbe(
                HostCommandArbiter arbiter,
                HostCommandTicket ticket,
                ulong groupStartRevision)
            {
                this.arbiter = arbiter;
                this.ticket = ticket;
                this.groupStartRevision = groupStartRevision;
            }

            public bool Consulted { get; private set; }
            public HostCommandRejection ResourceRejection { get; private set; }
            public ActorOperationAuthoritySnapshot Captured { get; private set; }
            public Exception Fault { get; private set; }

            public ActorOperationAuthoritySnapshot Resolve(
                ActorOperationIdentityContext identity)
            {
                if (!Consulted)
                {
                    Consulted = true;
                    ResourceRejection = arbiter.CheckResource(
                        ticket,
                        groupStartRevision);
                    Captured = Query(identity);
                    return ResourceRejection == HostCommandRejection.None
                        ? Captured
                        : null;
                }

                return ResourceRejection == HostCommandRejection.None
                    ? Query(identity)
                    : null;
            }

            public ActorOperationAuthoritySnapshot Query(
                ActorOperationIdentityContext identity)
            {
                try
                {
                    return ticket.Resolution.ResolveAuthority(identity);
                }
                catch (Exception fault)
                {
                    if (Fault == null)
                        Fault = fault;
                    return null;
                }
            }
        }
    }
}
