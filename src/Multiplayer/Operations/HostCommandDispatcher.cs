using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What the dispatcher needs to know about the live session, and nothing
    /// more. Every answer is host-owned: the epoch, the roster and the heads
    /// are read here and never taken from the frame being judged. The members
    /// are read-only queries; an implementation must not begin, complete or
    /// abandon an operation from inside them, because the receipt gate calls
    /// the heads query while it is deciding whether to admit one.
    /// </summary>
    public interface IHostCommandAuthority
    {
        /// <summary>Whether the player is a current member of this session.</summary>
        bool IsAdmittedActor(ulong steamId);

        /// <summary>
        /// The host's application-session epoch, or zero while there is no
        /// session to accept commands in.
        /// </summary>
        ulong CurrentSessionEpoch { get; }

        /// <summary>
        /// The current campaign head and the head of that actor's own
        /// character. False, or a zero head, means the host cannot state them
        /// right now; no command is admitted against an unknown head.
        /// </summary>
        bool TryGetHeads(
            ulong actorSteamId,
            out ulong campaignRevision,
            out ulong characterRevision);
    }

    /// <summary>
    /// What became of one frame. The values that start with Dropped produced
    /// no answer at all; every other value produced exactly one result frame.
    /// The set is closed and carries nothing a peer wrote, so it is safe to
    /// count and to log.
    /// </summary>
    public enum HostCommandDispatchOutcome : byte
    {
        None = 0,
        DroppedUnauthenticatedSender,
        DroppedUndecodableFrame,
        DroppedActorMismatch,
        DroppedInvalidIdentity,
        DroppedHostFault,
        DroppedUnencodableResult,
        Refused,
        Busy,
        Conflict,
        Indeterminate,
        Replayed,
        Executed
    }

    /// <summary>
    /// Host-side account of one dispatch, for the caller that owns logging.
    /// The dispatcher itself has no logger and must not echo peer bytes, so
    /// it reports only closed enums, the result it built, and any exception
    /// host code threw. The wire answer deliberately says less than this:
    /// a sender learns the refusal, not which internal check produced it.
    /// </summary>
    public sealed class HostCommandDispatchReport
    {
        internal HostCommandDispatchReport()
        {
        }

        public HostCommandDispatchOutcome Outcome { get; internal set; }

        /// <summary>The answer that was encoded, or null when the frame was dropped.</summary>
        public HostCommandResult Result { get; internal set; }

        public HostCommandCodecFailure CodecFailure { get; internal set; }

        /// <summary>Why the frame's metadata or its claimed identity was not accepted.</summary>
        public ActorOperationFailure IdentityFailure { get; internal set; }

        public ActorOperationGateFailure GateFailure { get; internal set; }

        /// <summary>Which authority rule turned a new operation away, when one did.</summary>
        public ActorOperationFailure AuthorityFailure { get; internal set; }

        /// <summary>
        /// What the intent ledger said about the frame. None unless the frame
        /// reached a route that requires an intent ID and passed the command
        /// budget; it separates an answer the ledger gave from one the gate
        /// gave, which the wire answer does not.
        /// </summary>
        public HostCommandIntentVerdict IntentVerdict { get; internal set; }

        /// <summary>
        /// True once the handler's Execute was entered. It separates an
        /// unknown outcome in which host state may have changed from one in
        /// which the handler never ran.
        /// </summary>
        public bool HandlerInvoked { get; internal set; }

        /// <summary>
        /// An exception thrown by the authority or the handler. Its message
        /// is host code's own and may quote payload values, so a caller
        /// should log its type and a bounded summary, not relay it to peers.
        /// </summary>
        public Exception Fault { get; internal set; }
    }

    /// <summary>
    /// The one host-side entry point for a universal host command: an
    /// authenticated request frame goes in, and at most one result frame
    /// comes out. It owns no rule of its own. Identity is bound by the Phase A
    /// identity context, replay and admission by the Phase A receipt gate, and
    /// the meaning of a payload by the registered handler, and the memory of
    /// which player actions were already applied by the intent ledger; this
    /// class only fixes the order in which they are consulted and turns each
    /// outcome into a typed answer.
    ///
    /// The order is the contract. Nothing is answered before the frame decodes
    /// and its claimed actor equals the transport sender, so garbage and
    /// spoofed frames cost a decode and get silence. Nothing is reserved in
    /// the gate before the sender is an admitted member, the route exists,
    /// the payload fits the route, the frame carries a semantic intent ID
    /// exactly when the route requires one, and the sender is within its
    /// budget, so none of those refusals can consume a receipt slot. A route
    /// that requires an intent ID then asks the intent ledger, still before
    /// the gate: an intent this actor already applied under this epoch is
    /// answered with its original outcome, whatever the operation ID, and
    /// never reaches the gate or the handler again. The gate then looks up
    /// the receipt before any head is compared, which is what lets an exact
    /// retry replay its stored result after the heads have moved. An intent
    /// is remembered only after the gate has authorized its first attempt,
    /// so the actor, the epoch, the route and the heads were judged first,
    /// and a refused attempt leaves nothing behind.
    ///
    /// A refusal leaves no receipt. In particular a stale expected head is a
    /// typed refusal that carries the host's current heads: the sender gives
    /// up that operation ID and submits the command again under a fresh ID
    /// with fresh expected heads. The revision rule itself is the gate's
    /// exact equality and is not relaxed here.
    ///
    /// The host's own mutations take the same path, with the host's Steam ID
    /// as the authenticated sender; there is no privileged shortcut.
    ///
    /// Not synchronized, and handlers are synchronous: call it from the one
    /// thread that applies host commands. A handler may dispatch a child
    /// command for the same actor from inside Execute, which the gate admits
    /// against the active parent scope.
    /// </summary>
    public sealed class HostCommandDispatcher
    {
        private readonly ActorOperationReceiptGate gate;
        private readonly HostCommandHandlerRegistry registry;
        private readonly IHostCommandAuthority authority;
        private readonly HostCommandRateLimiter limiter;
        private readonly HostCommandIntentLedger intents;
        private readonly Func<string, bool> hasRouteRow;
        private ulong knownSessionEpoch;

        /// <summary>
        /// The registry must already be frozen, so the set of reachable
        /// routes cannot change under a running dispatcher. The gate must not
        /// store results larger than a result frame can carry: otherwise a
        /// handler could commit an operation whose receipt can never be
        /// returned or replayed to the player who asked for it. The intent
        /// ledger is as large as the gate's receipt table, per actor and for
        /// the session, so it cannot run out before the gate does.
        /// </summary>
        public HostCommandDispatcher(
            ActorOperationReceiptGate gate,
            HostCommandHandlerRegistry registry,
            IHostCommandAuthority authority,
            HostCommandRateLimiter limiter)
            : this(gate, registry, authority, limiter, DefaultLedger(gate))
        {
        }

        /// <summary>
        /// The same dispatcher over an intent ledger the caller sized. The
        /// ledger belongs to this dispatcher alone: it is cleared whenever the
        /// dispatcher sees a new session epoch, and nothing else may write it.
        /// </summary>
        public HostCommandDispatcher(
            ActorOperationReceiptGate gate,
            HostCommandHandlerRegistry registry,
            IHostCommandAuthority authority,
            HostCommandRateLimiter limiter,
            HostCommandIntentLedger intents)
            : this(gate, registry, authority, limiter, intents, CatalogHasRouteRow)
        {
        }

        /// <summary>
        /// The dispatcher over the shipped route catalog's rows. A token with no
        /// row is refused as an unknown handler, even when a registry holds a
        /// handler under it: the catalog is the closed list of lanes a command
        /// may name, and the registry only adds the code for one of them.
        /// </summary>
        private static bool CatalogHasRouteRow(string handlerToken)
        {
            return HostCommandRouteCatalog.Find(handlerToken) != null;
        }

        /// <summary>
        /// The one place the dispatcher's checks are read. The public
        /// constructors pass the shipped catalog; a caller that dispatches over
        /// fixture routes passes the rows it means to accept.
        /// </summary>
        internal HostCommandDispatcher(
            ActorOperationReceiptGate gate,
            HostCommandHandlerRegistry registry,
            IHostCommandAuthority authority,
            HostCommandRateLimiter limiter,
            HostCommandIntentLedger intents,
            Func<string, bool> hasRouteRow)
        {
            if (gate == null)
                throw new ArgumentNullException(nameof(gate));
            if (registry == null)
                throw new ArgumentNullException(nameof(registry));
            if (authority == null)
                throw new ArgumentNullException(nameof(authority));
            if (limiter == null)
                throw new ArgumentNullException(nameof(limiter));
            if (intents == null)
                throw new ArgumentNullException(nameof(intents));
            if (hasRouteRow == null)
                throw new ArgumentNullException(nameof(hasRouteRow));
            if (!registry.IsFrozen)
            {
                throw new ArgumentException(
                    "The host command registry must be frozen before dispatch.",
                    nameof(registry));
            }
            if (gate.MaximumAcceptedResultBytes >
                HostCommandContract.MaximumResultBytes)
            {
                throw new ArgumentException(
                    "The receipt gate stores results a result frame cannot carry.",
                    nameof(gate));
            }

            this.gate = gate;
            this.registry = registry;
            this.authority = authority;
            this.limiter = limiter;
            this.intents = intents;
            this.hasRouteRow = hasRouteRow;
        }

        /// <summary>
        /// The ledger of the shorter constructor. A null gate is left for the
        /// longer constructor to refuse by name.
        /// </summary>
        private static HostCommandIntentLedger DefaultLedger(
            ActorOperationReceiptGate gate)
        {
            return gate == null
                ? null
                : new HostCommandIntentLedger(gate.Capacity, gate.PerActorCapacity);
        }

        /// <summary>
        /// Handle one frame from an authenticated transport sender and return
        /// the result frame to send back to that sender, or null when nothing
        /// may be sent. Use the reporting overload wherever a dropped frame
        /// or a host fault should be logged.
        /// </summary>
        public byte[] TryHandle(
            ulong authenticatedSenderSteamId,
            byte[] requestFrame,
            long nowTicks)
        {
            return TryHandle(
                authenticatedSenderSteamId,
                requestFrame,
                nowTicks,
                out HostCommandDispatchReport _);
        }

        /// <summary>
        /// The same dispatch, with a host-side account of what happened.
        /// nowTicks is the caller's monotonic time in 100-nanosecond ticks
        /// and is used only for the per-actor command budget.
        /// </summary>
        public byte[] TryHandle(
            ulong authenticatedSenderSteamId,
            byte[] requestFrame,
            long nowTicks,
            out HostCommandDispatchReport report)
        {
            report = new HostCommandDispatchReport();
            if (authenticatedSenderSteamId == 0UL)
            {
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnauthenticatedSender);
            }

            if (!HostCommandEnvelopeCodec.TryDecodeRequest(
                    requestFrame,
                    out HostCommandRequest request,
                    out HostCommandCodecFailure codecFailure,
                    out ActorOperationFailure metadataFailure))
            {
                report.CodecFailure = codecFailure;
                report.IdentityFailure = metadataFailure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUndecodableFrame);
            }

            try
            {
                return Dispatch(
                    authenticatedSenderSteamId,
                    request,
                    nowTicks,
                    report);
            }
            catch (Exception fault)
            {
                // Only the authority can throw here; a handler's own failure
                // is turned into an answer where it happens. Nothing useful
                // can be said to the sender about a host fault, and a retry
                // meets whatever the gate recorded.
                if (report.Fault == null)
                    report.Fault = fault;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedHostFault);
            }
        }

        public static string GetDiagnosticCode(
            HostCommandDispatchOutcome outcome)
        {
            switch (outcome)
            {
                case HostCommandDispatchOutcome.None:
                    return "host_command_dispatch.none";
                case HostCommandDispatchOutcome.DroppedUnauthenticatedSender:
                    return "host_command_dispatch.dropped_unauthenticated_sender";
                case HostCommandDispatchOutcome.DroppedUndecodableFrame:
                    return "host_command_dispatch.dropped_undecodable_frame";
                case HostCommandDispatchOutcome.DroppedActorMismatch:
                    return "host_command_dispatch.dropped_actor_mismatch";
                case HostCommandDispatchOutcome.DroppedInvalidIdentity:
                    return "host_command_dispatch.dropped_invalid_identity";
                case HostCommandDispatchOutcome.DroppedHostFault:
                    return "host_command_dispatch.dropped_host_fault";
                case HostCommandDispatchOutcome.DroppedUnencodableResult:
                    return "host_command_dispatch.dropped_unencodable_result";
                case HostCommandDispatchOutcome.Refused:
                    return "host_command_dispatch.refused";
                case HostCommandDispatchOutcome.Busy:
                    return "host_command_dispatch.busy";
                case HostCommandDispatchOutcome.Conflict:
                    return "host_command_dispatch.conflict";
                case HostCommandDispatchOutcome.Indeterminate:
                    return "host_command_dispatch.indeterminate";
                case HostCommandDispatchOutcome.Replayed:
                    return "host_command_dispatch.replayed";
                case HostCommandDispatchOutcome.Executed:
                    return "host_command_dispatch.executed";
                default:
                    return "host_command_dispatch.unknown";
            }
        }

        private byte[] Dispatch(
            ulong authenticatedSenderSteamId,
            HostCommandRequest request,
            long nowTicks,
            HostCommandDispatchReport report)
        {
            ulong currentSessionEpoch = authority.CurrentSessionEpoch;
            if (currentSessionEpoch != knownSessionEpoch)
            {
                // A new application session has a new roster; a budget spent
                // in the previous one must not follow anyone into it, and an
                // intent applied in the previous one is not this session's:
                // a new epoch starts with an empty ledger and its full room.
                limiter.Clear();
                intents.Clear();
                knownSessionEpoch = currentSessionEpoch;
            }

            if (!ActorOperationIdentityContext.TryAuthenticate(
                    request.Metadata,
                    authenticatedSenderSteamId,
                    currentSessionEpoch,
                    out ActorOperationIdentityContext identity,
                    out ActorOperationFailure identityFailure))
            {
                report.IdentityFailure = identityFailure;
                if (identityFailure ==
                    ActorOperationFailure.SessionEpochMismatch)
                {
                    // The actor check precedes the epoch check, so this
                    // sender really is the actor it names and may be told
                    // that its session is not the current one.
                    return Refuse(
                        report,
                        request,
                        HostCommandRefusal.EpochMismatch,
                        stateHeads: false);
                }

                // A frame that names another player is never answered: any
                // reply would be an answer about someone else's operation.
                return Drop(
                    report,
                    identityFailure == ActorOperationFailure.ActorMismatch
                        ? HostCommandDispatchOutcome.DroppedActorMismatch
                        : HostCommandDispatchOutcome.DroppedInvalidIdentity);
            }

            if (!authority.IsAdmittedActor(authenticatedSenderSteamId))
            {
                return Refuse(
                    report,
                    request,
                    HostCommandRefusal.NotAdmitted,
                    stateHeads: false);
            }

            // A token without a catalog row is refused before the registry is
            // asked, so a handler registered under an undeclared lane never runs.
            if (!hasRouteRow(request.HandlerToken) ||
                !registry.TryResolve(
                    request.HandlerToken,
                    out IHostCommandHandler handler,
                    out int maximumPayloadBytes,
                    out HostCommandIntentPolicy intentPolicy,
                    out HostCommandCustodyClass _))
            {
                return Refuse(
                    report,
                    request,
                    HostCommandRefusal.UnknownHandler,
                    stateHeads: false);
            }
            if (request.CanonicalPayloadLength > maximumPayloadBytes)
            {
                return Refuse(
                    report,
                    request,
                    HostCommandRefusal.PayloadInvalid,
                    stateHeads: false);
            }

            // The route declares whether its frames carry a semantic intent
            // ID. A frame that disagrees is not a command of this route, so
            // it is refused like a payload the route cannot accept, before
            // the budget and the gate: nothing is reserved or charged, and
            // the ID's value is not read.
            bool requiresIntent =
                intentPolicy == HostCommandIntentPolicy.Required;
            if (request.HasSemanticIntentId != requiresIntent)
            {
                return Refuse(
                    report,
                    request,
                    HostCommandRefusal.PayloadInvalid,
                    stateHeads: false);
            }

            if (!limiter.TryAdmit(authenticatedSenderSteamId, nowTicks))
            {
                return Refuse(
                    report,
                    request,
                    HostCommandRefusal.RateLimited,
                    stateHeads: false);
            }

            if (requiresIntent)
            {
                // The one place that reads the ID's value is the ledger. It
                // is asked after the budget has counted this frame, so a
                // replay costs a command like any other retry, and before the
                // gate, so an intent that was applied under another operation
                // ID is answered without a receipt lookup, a trigger
                // derivation or a handler.
                HostCommandIntentVerdict verdict = intents.Check(
                    request,
                    out ActorOperationReceipt remembered);
                report.IntentVerdict = verdict;
                switch (verdict)
                {
                    case HostCommandIntentVerdict.New:
                        break;
                    case HostCommandIntentVerdict.Replay:
                        return AnswerFromIntent(report, request, remembered);
                    case HostCommandIntentVerdict.Running:
                        return AnswerStatus(
                            report,
                            request,
                            HostCommandDisposition.Busy,
                            HostCommandDispatchOutcome.Busy);
                    case HostCommandIntentVerdict.Conflict:
                        return AnswerStatus(
                            report,
                            request,
                            HostCommandDisposition.Conflict,
                            HostCommandDispatchOutcome.Conflict);
                    case HostCommandIntentVerdict.Indeterminate:
                        return AnswerStatus(
                            report,
                            request,
                            HostCommandDisposition.Indeterminate,
                            HostCommandDispatchOutcome.Indeterminate);
                    case HostCommandIntentVerdict.Full:
                        return Refuse(
                            report,
                            request,
                            HostCommandRefusal.Capacity,
                            stateHeads: true);
                    default:
                        // The frame carries no intent the ledger can key. The
                        // flag check above makes this unreachable, and a
                        // frame that disagrees with its route is a payload
                        // the route cannot accept.
                        return Refuse(
                            report,
                            request,
                            HostCommandRefusal.PayloadInvalid,
                            stateHeads: false);
                }
            }

            var probe = new AuthorityProbe(authority, handler, request);
            bool begun = gate.TryBegin(
                identity,
                request.GetCanonicalPayload(),
                probe.Resolve,
                out ActorOperationGateDisposition disposition,
                out ActorOperationLease lease,
                out ActorOperationReceipt receipt,
                out ActorOperationGateFailure gateFailure,
                out ActorOperationFailure authorityFailure);
            report.GateFailure = gateFailure;
            report.AuthorityFailure = authorityFailure;
            report.Fault = probe.Fault;

            if (begun &&
                disposition == ActorOperationGateDisposition.Replay)
            {
                return AnswerFromReceipt(
                    report,
                    receipt,
                    true,
                    HostCommandDispatchOutcome.Replayed);
            }
            if (begun &&
                disposition == ActorOperationGateDisposition.Execute &&
                lease != null)
            {
                // The gate has judged the actor, the epoch, the route, the
                // heads and the trigger, so only now is the intent
                // remembered, as running. The check above has just said the
                // ledger has room and no other attempt, and nothing ran in
                // between. If it still refuses, the handler must not run:
                // the lease ends as a tombstone and the sender is told the
                // outcome is unknown.
                HostCommandIntentTicket ticket = null;
                if (requiresIntent)
                {
                    HostCommandIntentVerdict began =
                        intents.Begin(request, out ticket);
                    if (began != HostCommandIntentVerdict.New)
                    {
                        report.IntentVerdict = began;
                        lease.Dispose();
                        return AnswerStatus(
                            report,
                            request,
                            HostCommandDisposition.Indeterminate,
                            HostCommandDispatchOutcome.Indeterminate);
                    }
                }

                return Execute(report, request, handler, probe, lease, ticket);
            }

            if (disposition == ActorOperationGateDisposition.Busy)
            {
                return AnswerStatus(
                    report,
                    request,
                    HostCommandDisposition.Busy,
                    HostCommandDispatchOutcome.Busy);
            }
            if (disposition == ActorOperationGateDisposition.Conflict)
            {
                return AnswerStatus(
                    report,
                    request,
                    HostCommandDisposition.Conflict,
                    HostCommandDispatchOutcome.Conflict);
            }
            if (gateFailure == ActorOperationGateFailure.ReceiptIndeterminate)
            {
                return AnswerStatus(
                    report,
                    request,
                    HostCommandDisposition.Indeterminate,
                    HostCommandDispatchOutcome.Indeterminate);
            }

            return Refuse(
                report,
                request,
                MapRefusal(gateFailure, authorityFailure, probe.PayloadRejected),
                stateHeads: true);
        }

        private byte[] Execute(
            HostCommandDispatchReport report,
            HostCommandRequest request,
            IHostCommandHandler handler,
            AuthorityProbe probe,
            ActorOperationLease lease,
            HostCommandIntentTicket ticket)
        {
            ActorOperationReceipt receipt = null;
            bool completed = false;
            try
            {
                // The handler gets its own copy: the bytes the gate
                // fingerprinted must not be something a handler can edit.
                byte[] handlerPayload = request.GetCanonicalPayload();
                completed = lease.TryRun(
                    delegate(ActorOperationContext context)
                    {
                        report.HandlerInvoked = true;
                        return handler.Execute(context, handlerPayload);
                    },
                    out receipt,
                    out ActorOperationGateFailure runFailure);
                report.GateFailure = runFailure;
            }
            catch (Exception fault)
            {
                // The gate has already recorded the operation as having an
                // unknown outcome; the exception is kept for the host's log
                // and never reaches the sender.
                report.Fault = fault;
                completed = false;
            }
            finally
            {
                // The attempt's intent ends with it, with its receipt or
                // without one, so it never stays running. Settling cannot
                // throw, and it comes first so that nothing below can leave
                // the intent running.
                intents.Settle(ticket, completed ? receipt : null);

                // A lease that ended without a receipt becomes a tombstone
                // here instead of staying reserved, which would answer every
                // retry with Busy for the rest of the session.
                lease.Dispose();
            }

            if (report.Fault == null)
                report.Fault = probe.Fault;
            if (completed && receipt != null)
            {
                return AnswerFromReceipt(
                    report,
                    receipt,
                    false,
                    HostCommandDispatchOutcome.Executed);
            }

            return AnswerStatus(
                report,
                request,
                HostCommandDisposition.Indeterminate,
                HostCommandDispatchOutcome.Indeterminate);
        }

        /// <summary>
        /// Every gate refusal a new operation can meet, as the one reason the
        /// sender is told. Anything not listed is answered as the authority
        /// being unavailable, the refusal that asks for nothing but a later
        /// attempt, so an unforeseen gate value can never be mistaken for a
        /// stale head and make a sender discard good state.
        /// </summary>
        private static HostCommandRefusal MapRefusal(
            ActorOperationGateFailure gateFailure,
            ActorOperationFailure authorityFailure,
            bool payloadRejected)
        {
            switch (gateFailure)
            {
                case ActorOperationGateFailure.AuthorityRejected:
                    switch (authorityFailure)
                    {
                        case ActorOperationFailure.CampaignRevisionMismatch:
                            return HostCommandRefusal.StaleCampaignRevision;
                        case ActorOperationFailure.CharacterRevisionMismatch:
                            return HostCommandRefusal.StaleCharacterRevision;
                        case ActorOperationFailure.TriggerIdentityMismatch:
                            return HostCommandRefusal.TriggerMismatch;
                        case ActorOperationFailure.ParentOperationMismatch:
                            return HostCommandRefusal.ParentUnavailable;
                        case ActorOperationFailure.SessionEpochMismatch:
                            return HostCommandRefusal.EpochMismatch;
                        default:
                            return HostCommandRefusal.AuthorityUnavailable;
                    }
                case ActorOperationGateFailure.AuthorityUnavailable:
                    return payloadRejected
                        ? HostCommandRefusal.PayloadInvalid
                        : HostCommandRefusal.AuthorityUnavailable;
                case ActorOperationGateFailure.ParentReceiptUnavailable:
                case ActorOperationGateFailure.ParentContextMismatch:
                    return HostCommandRefusal.ParentUnavailable;
                case ActorOperationGateFailure.CapacityExceeded:
                case ActorOperationGateFailure.ActorCapacityExceeded:
                    return HostCommandRefusal.Capacity;
                case ActorOperationGateFailure.MissingCanonicalPayload:
                case ActorOperationGateFailure.OversizedCanonicalPayload:
                    return HostCommandRefusal.PayloadInvalid;
                default:
                    return HostCommandRefusal.AuthorityUnavailable;
            }
        }

        private byte[] Refuse(
            HostCommandDispatchReport report,
            HostCommandRequest request,
            HostCommandRefusal refusal,
            bool stateHeads)
        {
            ulong campaignRevision = 0UL;
            ulong characterRevision = 0UL;
            if (stateHeads)
            {
                ReadHeads(
                    request.ActorSteamId,
                    out campaignRevision,
                    out characterRevision);
            }

            if (!HostCommandResult.TryCreateRefusal(
                    request.Metadata,
                    refusal,
                    campaignRevision,
                    characterRevision,
                    request.ComputePayloadFingerprint(),
                    out HostCommandResult result,
                    out HostCommandCodecFailure failure))
            {
                report.CodecFailure = failure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnencodableResult);
            }

            return Encode(report, result, HostCommandDispatchOutcome.Refused);
        }

        private byte[] AnswerStatus(
            HostCommandDispatchReport report,
            HostCommandRequest request,
            HostCommandDisposition disposition,
            HostCommandDispatchOutcome outcome)
        {
            ReadHeads(
                request.ActorSteamId,
                out ulong campaignRevision,
                out ulong characterRevision);
            if (!HostCommandResult.TryCreateStatus(
                    request.Metadata,
                    disposition,
                    campaignRevision,
                    characterRevision,
                    request.ComputePayloadFingerprint(),
                    out HostCommandResult result,
                    out HostCommandCodecFailure failure))
            {
                report.CodecFailure = failure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnencodableResult);
            }

            return Encode(report, result, outcome);
        }

        /// <summary>
        /// The answer to a request whose intent was applied once before: that
        /// attempt's receipt, under this request's operation ID.
        /// </summary>
        private static byte[] AnswerFromIntent(
            HostCommandDispatchReport report,
            HostCommandRequest request,
            ActorOperationReceipt receipt)
        {
            if (!HostCommandResult.TryReplayReceiptFor(
                    receipt,
                    request,
                    out HostCommandResult result,
                    out HostCommandCodecFailure failure))
            {
                report.CodecFailure = failure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnencodableResult);
            }

            return Encode(report, result, HostCommandDispatchOutcome.Replayed);
        }

        private static byte[] AnswerFromReceipt(
            HostCommandDispatchReport report,
            ActorOperationReceipt receipt,
            bool replayed,
            HostCommandDispatchOutcome outcome)
        {
            if (!HostCommandResult.TryFromReceipt(
                    receipt,
                    replayed,
                    out HostCommandResult result,
                    out HostCommandCodecFailure failure))
            {
                report.CodecFailure = failure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnencodableResult);
            }

            return Encode(report, result, outcome);
        }

        private static byte[] Encode(
            HostCommandDispatchReport report,
            HostCommandResult result,
            HostCommandDispatchOutcome outcome)
        {
            if (!HostCommandEnvelopeCodec.TryEncodeResult(
                    result,
                    out byte[] frame,
                    out HostCommandCodecFailure failure))
            {
                report.CodecFailure = failure;
                return Drop(
                    report,
                    HostCommandDispatchOutcome.DroppedUnencodableResult);
            }

            report.Result = result;
            report.Outcome = outcome;
            return frame;
        }

        private static byte[] Drop(
            HostCommandDispatchReport report,
            HostCommandDispatchOutcome outcome)
        {
            report.Result = null;
            report.Outcome = outcome;
            return null;
        }

        /// <summary>
        /// The heads an answer states are both known or both zero. One real
        /// head beside a zero would read as half a position, and a sender
        /// that stamped it would be refused again for the missing half.
        /// </summary>
        private void ReadHeads(
            ulong actorSteamId,
            out ulong campaignRevision,
            out ulong characterRevision)
        {
            if (!authority.TryGetHeads(
                    actorSteamId,
                    out campaignRevision,
                    out characterRevision) ||
                campaignRevision == 0UL ||
                characterRevision == 0UL)
            {
                campaignRevision = 0UL;
                characterRevision = 0UL;
            }
        }

        /// <summary>
        /// The authority resolver the gate calls for one dispatch. It rechecks
        /// actor admission and reads the epoch and heads on every call, because
        /// the gate compares them before execution and before recording the
        /// result. The trigger is derived once: a command that is allowed to
        /// consume its own producer must not fail its terminal check because
        /// that producer is gone by then. Admission remains independent of the
        /// heads and is checked again after callback-capable derivation. Host
        /// code that throws is treated as an authority that cannot answer, and
        /// the exception is kept for the report instead of unwinding through
        /// the gate.
        /// </summary>
        private sealed class AuthorityProbe
        {
            private readonly IHostCommandAuthority authority;
            private readonly IHostCommandHandler handler;
            private readonly HostCommandRequest request;
            private ActorOperationTriggerIdentity trigger;

            public AuthorityProbe(
                IHostCommandAuthority authority,
                IHostCommandHandler handler,
                HostCommandRequest request)
            {
                this.authority = authority;
                this.handler = handler;
                this.request = request;
            }

            public bool PayloadRejected { get; private set; }
            public Exception Fault { get; private set; }

            public ActorOperationAuthoritySnapshot Resolve(
                ActorOperationIdentityContext identity)
            {
                try
                {
                    ulong actor = identity.AuthenticatedActorSteamId;
                    if (!authority.IsAdmittedActor(actor)) return null;

                    if (object.ReferenceEquals(trigger, null))
                    {
                        if (!handler.TryDeriveTriggerIdentity(
                                request.GetCanonicalPayload(),
                                out ActorOperationTriggerIdentity derived) ||
                            object.ReferenceEquals(derived, null))
                        {
                            PayloadRejected = true;
                            return null;
                        }

                        // Trigger derivation is handler code and can reenter
                        // session admission. Do not carry the dispatch-time
                        // admission check across that callback.
                        if (!authority.IsAdmittedActor(actor)) return null;
                        trigger = derived;
                    }

                    ulong sessionEpoch = authority.CurrentSessionEpoch;
                    if (!authority.IsAdmittedActor(actor)) return null;
                    if (!authority.TryGetHeads(
                            actor,
                            out ulong campaignRevision,
                            out ulong characterRevision))
                    {
                        return null;
                    }
                    if (!authority.IsAdmittedActor(actor)) return null;

                    if (!ActorOperationAuthoritySnapshot.TryCreate(
                        sessionEpoch,
                        campaignRevision,
                        characterRevision,
                        trigger,
                        out ActorOperationAuthoritySnapshot snapshot) ||
                        !authority.IsAdmittedActor(actor))
                        return null;
                    return snapshot;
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
