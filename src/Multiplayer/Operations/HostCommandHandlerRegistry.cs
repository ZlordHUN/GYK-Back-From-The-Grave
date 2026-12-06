using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Whether a route's request frames carry a semantic intent ID. The ID is
    /// one player action's durable idempotency key, the intent half of the
    /// Phase A operation key, which the host builds from its own campaign and
    /// the authenticated actor. A route declares it Required or Forbidden, and
    /// the dispatcher refuses a frame whose flag disagrees, before anything is
    /// reserved. The ID's value is read in one place only, the intent ledger,
    /// which within a session epoch answers a repeated intent with its
    /// original outcome (decision D3, step 2); the durable index is a later
    /// step. Every catalog route declares Forbidden today, and a product route
    /// becomes Required only together with a sender that draws one intent ID
    /// per player action and keeps it across retries; the registry accepts
    /// Required for the later routes, and so that the ledger and the refusal
    /// of a missing ID can be tested. Zero is not a policy.
    /// </summary>
    public enum HostCommandIntentPolicy : byte
    {
        None = 0,
        Required = 1,
        Forbidden = 2
    }

    /// <summary>
    /// How a route's commands survive the host process. SessionOnly keeps the
    /// receipt in memory for the session epoch, and the next save's capture of
    /// the whole state persists the effect. Durable journals the intent on
    /// disk before the effect. Nothing journals yet: the registry records the
    /// class and the dispatcher acts on neither value. Every catalog route
    /// declares SessionOnly today; the registry accepts Durable for the later
    /// routes that will journal. Zero is not a class.
    /// </summary>
    public enum HostCommandCustodyClass : byte
    {
        None = 0,
        SessionOnly = 1,
        Durable = 2
    }

    /// <summary>
    /// One typed, host-side route for a universal host command. The handler is
    /// the only code that understands its payload, so it is also the only code
    /// that can say which producer the payload really names: the dispatcher
    /// never trusts the digest a peer sent, it compares it with the one the
    /// handler derives here.
    ///
    /// Execute runs synchronously inside the receipt gate's execution scope
    /// for an operation the gate has just authorized. It must build its result
    /// from the context's expected heads through the terminal-result
    /// factories; the gate refuses a result whose heads do not fit, and the
    /// operation then ends with an unknown outcome instead of a commit.
    /// </summary>
    public interface IHostCommandHandler
    {
        /// <summary>The canonical, versioned route this handler owns.</summary>
        string HandlerToken { get; }

        /// <summary>
        /// Largest canonical payload this route accepts. It is read once at
        /// registration, so a handler cannot widen its own bound later.
        /// </summary>
        int MaximumPayloadBytes { get; }

        /// <summary>
        /// Whether this route's frames must carry a semantic intent ID or
        /// must not. Read once at registration, like the token and the bound;
        /// a route has no default.
        /// </summary>
        HostCommandIntentPolicy IntentPolicy { get; }

        /// <summary>
        /// How this route's commands survive the host process. Read once at
        /// registration; a route has no default.
        /// </summary>
        HostCommandCustodyClass CustodyClass { get; }

        /// <summary>
        /// Re-derive the trigger identity from the typed payload. Returning
        /// false means the payload is not a well-formed command for this
        /// route. The array is a private copy; the method must not keep it.
        /// </summary>
        bool TryDeriveTriggerIdentity(
            byte[] canonicalPayload,
            out ActorOperationTriggerIdentity expected);

        /// <summary>
        /// Apply the command for the authorized actor and report the terminal
        /// result. The acting player is the context's authenticated actor and
        /// nothing else; a handler must never fall back to the host's own
        /// character.
        /// </summary>
        ActorOperationTerminalResult Execute(
            ActorOperationContext context,
            byte[] canonicalPayload);
    }

    /// <summary>
    /// Stable, bounded reasons a handler could not be registered. None of them
    /// repeats the offered token, which is code-owned but still not worth
    /// echoing into a diagnostic that must stay fixed-size.
    /// </summary>
    public enum HostCommandRegistryFailure : byte
    {
        None = 0,
        MissingHandler,
        NonCanonicalToken,
        InvalidPayloadBound,
        DuplicateToken,
        RegistryFrozen,
        CapacityExceeded,
        InvalidIntentPolicy,
        InvalidCustodyClass
    }

    /// <summary>
    /// The closed table of host command routes. It is filled once while the
    /// mod starts and then frozen: a command can only reach code that was
    /// registered before any peer could send one, so nothing a peer sends, and
    /// nothing that happens mid-session, can add a route or replace one. An
    /// unfrozen registry resolves nothing, which keeps a half-built table from
    /// being dispatched against.
    ///
    /// Not synchronized: registration happens on the thread that builds it,
    /// and a frozen registry is read-only.
    /// </summary>
    public sealed class HostCommandHandlerRegistry
    {
        /// <summary>
        /// Upper bound on routes. Routes are code-owned, so the bound is not a
        /// defence against peers; it keeps a registration loop that went wrong
        /// from growing the table without limit.
        /// </summary>
        public const int MaximumHandlers = 256;

        private sealed class Registration
        {
            public IHostCommandHandler Handler;
            public int MaximumPayloadBytes;
            public HostCommandIntentPolicy IntentPolicy;
            public HostCommandCustodyClass CustodyClass;
        }

        private readonly Dictionary<string, Registration> registrations =
            new Dictionary<string, Registration>(StringComparer.Ordinal);
        private bool frozen;

        public int Count => registrations.Count;
        public bool IsFrozen => frozen;

        /// <summary>
        /// Add one route. The token, the payload bound, the intent policy and
        /// the custody class are read here and never again, so what the
        /// dispatcher enforces is what was reviewed at registration and not
        /// whatever the handler reports later. A policy or class that is not
        /// one of the defined values is refused, so no route is registered
        /// without declaring both.
        /// </summary>
        public bool TryRegister(
            IHostCommandHandler handler,
            out HostCommandRegistryFailure failure)
        {
            if (frozen)
            {
                failure = HostCommandRegistryFailure.RegistryFrozen;
                return false;
            }
            if (handler == null)
            {
                failure = HostCommandRegistryFailure.MissingHandler;
                return false;
            }

            string token = handler.HandlerToken;
            if (!ActorOperationContract.IsCanonicalHandlerToken(token))
            {
                failure = HostCommandRegistryFailure.NonCanonicalToken;
                return false;
            }

            int maximumPayloadBytes = handler.MaximumPayloadBytes;
            if (maximumPayloadBytes < 0 ||
                maximumPayloadBytes > HostCommandContract.MaximumPayloadBytes)
            {
                failure = HostCommandRegistryFailure.InvalidPayloadBound;
                return false;
            }

            HostCommandIntentPolicy intentPolicy = handler.IntentPolicy;
            if (intentPolicy != HostCommandIntentPolicy.Required &&
                intentPolicy != HostCommandIntentPolicy.Forbidden)
            {
                failure = HostCommandRegistryFailure.InvalidIntentPolicy;
                return false;
            }

            HostCommandCustodyClass custodyClass = handler.CustodyClass;
            if (custodyClass != HostCommandCustodyClass.SessionOnly &&
                custodyClass != HostCommandCustodyClass.Durable)
            {
                failure = HostCommandRegistryFailure.InvalidCustodyClass;
                return false;
            }
            if (registrations.ContainsKey(token))
            {
                failure = HostCommandRegistryFailure.DuplicateToken;
                return false;
            }
            if (registrations.Count >= MaximumHandlers)
            {
                failure = HostCommandRegistryFailure.CapacityExceeded;
                return false;
            }

            registrations.Add(
                token,
                new Registration
                {
                    Handler = handler,
                    MaximumPayloadBytes = maximumPayloadBytes,
                    IntentPolicy = intentPolicy,
                    CustodyClass = custodyClass
                });
            failure = HostCommandRegistryFailure.None;
            return true;
        }

        /// <summary>
        /// Close the table. Freezing is one-way and idempotent: there is no
        /// way to reopen a registry, only to build a new one.
        /// </summary>
        public void Freeze()
        {
            frozen = true;
        }

        /// <summary>
        /// Find the route for a token. The lookup is an exact ordinal match on
        /// a frozen table; an unknown token, a null token and an unfrozen
        /// registry are all the same answer.
        /// </summary>
        public bool TryResolve(
            string handlerToken,
            out IHostCommandHandler handler,
            out int maximumPayloadBytes)
        {
            return TryResolve(
                handlerToken,
                out handler,
                out maximumPayloadBytes,
                out HostCommandIntentPolicy _,
                out HostCommandCustodyClass _);
        }

        /// <summary>
        /// The same lookup, with the route's intent policy and custody class
        /// as they were read at registration. Every output is zero when the
        /// route does not resolve.
        /// </summary>
        public bool TryResolve(
            string handlerToken,
            out IHostCommandHandler handler,
            out int maximumPayloadBytes,
            out HostCommandIntentPolicy intentPolicy,
            out HostCommandCustodyClass custodyClass)
        {
            handler = null;
            maximumPayloadBytes = 0;
            intentPolicy = HostCommandIntentPolicy.None;
            custodyClass = HostCommandCustodyClass.None;
            if (!frozen || handlerToken == null ||
                !registrations.TryGetValue(
                    handlerToken,
                    out Registration registration))
            {
                return false;
            }

            handler = registration.Handler;
            maximumPayloadBytes = registration.MaximumPayloadBytes;
            intentPolicy = registration.IntentPolicy;
            custodyClass = registration.CustodyClass;
            return true;
        }

        public static string GetDiagnosticCode(
            HostCommandRegistryFailure failure)
        {
            switch (failure)
            {
                case HostCommandRegistryFailure.None:
                    return "host_command_registry.ok";
                case HostCommandRegistryFailure.MissingHandler:
                    return "host_command_registry.missing_handler";
                case HostCommandRegistryFailure.NonCanonicalToken:
                    return "host_command_registry.non_canonical_token";
                case HostCommandRegistryFailure.InvalidPayloadBound:
                    return "host_command_registry.invalid_payload_bound";
                case HostCommandRegistryFailure.DuplicateToken:
                    return "host_command_registry.duplicate_token";
                case HostCommandRegistryFailure.RegistryFrozen:
                    return "host_command_registry.frozen";
                case HostCommandRegistryFailure.CapacityExceeded:
                    return "host_command_registry.capacity_exceeded";
                case HostCommandRegistryFailure.InvalidIntentPolicy:
                    return "host_command_registry.invalid_intent_policy";
                case HostCommandRegistryFailure.InvalidCustodyClass:
                    return "host_command_registry.invalid_custody_class";
                default:
                    return "host_command_registry.unknown";
            }
        }
    }
}
