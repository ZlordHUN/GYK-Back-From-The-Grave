using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's game facts a logic request is decided against: whether the
    /// host's timer table holds a logic with the identifier. The live seam
    /// reads the host's save; the tests supply a fake.
    /// </summary>
    internal interface IGameLogicsRequestFacts
    {
        bool HasLogic(string logicId);
    }

    /// <summary>
    /// The native side of an applied request on the host. It is called once
    /// for each apply the handler reports, never for a refusal or a replay.
    /// It must not throw.
    /// </summary>
    internal interface IGameLogicsRequestEffects
    {
        void Apply(GameLogicsRequestKind kind, string logicId);
    }

    /// <summary>
    /// What the composition needs to decide a request: the host's facts and
    /// the native side of an apply. <see cref="Unavailable"/> refuses every
    /// request, because it knows no logic.
    /// </summary>
    internal sealed class GameLogicsRequestRouteSources
    {
        public static readonly GameLogicsRequestRouteSources Unavailable =
            new GameLogicsRequestRouteSources(new NoFacts(), new NoEffects());

        public GameLogicsRequestRouteSources(IGameLogicsRequestFacts facts, IGameLogicsRequestEffects effects,
            Action<string> log = null)
        {
            Facts = facts ?? throw new ArgumentNullException(nameof(facts));
            Effects = effects ?? throw new ArgumentNullException(nameof(effects));
            Log = log ?? (_ => { });
        }

        public IGameLogicsRequestFacts Facts { get; }
        public IGameLogicsRequestEffects Effects { get; }

        /// <summary>Receives the one-line refusal per peer and session.</summary>
        public Action<string> Log { get; }

        private sealed class NoFacts : IGameLogicsRequestFacts
        {
            public bool HasLogic(string logicId) => false;
        }

        private sealed class NoEffects : IGameLogicsRequestEffects
        {
            public void Apply(GameLogicsRequestKind kind, string logicId)
            {
            }
        }
    }

    /// <summary>
    /// The host command handler <c>gamelogics.request:v1</c>. A member asks the
    /// host to run one of the three timer-table calls. The host checks the
    /// authenticated actor, the session epoch, the actor's heads and the
    /// identifier, and commits the request once. A malformed payload and an
    /// actor without heads in this epoch get no answer. A logic the host does
    /// not hold gets the unknown-logic answer.
    /// </summary>
    internal sealed class GameLogicsRequestCommandHandler : IHostCommandHandler
    {
        private readonly Func<IGameLogicsRequestFacts> currentFacts;
        private readonly Func<ActorOperationHeadLedger> currentHeads;

        public GameLogicsRequestCommandHandler(
            Func<IGameLogicsRequestFacts> currentFacts,
            Func<ActorOperationHeadLedger> currentHeads)
        {
            this.currentFacts = currentFacts ?? throw new ArgumentNullException(nameof(currentFacts));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
        }

        public string HandlerToken => GameLogicsRequestCodec.RequestToken;

        public int MaximumPayloadBytes => GameLogicsRequestCodec.PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return GameLogicsRequestCodec.TryDeriveTrigger(canonicalPayload, out expected);
        }

        /// <summary>
        /// Decide one request for the authenticated actor. Nothing changes
        /// unless the actor holds heads in this epoch, the gate's expected
        /// revisions are the ones the ledger holds, and the host holds the
        /// logic.
        /// </summary>
        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !GameLogicsRequestCodec.TryDecodePayload(canonicalPayload, out GameLogicsRequestKind _, out string logicId))
                return null;

            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
                return null;

            IGameLogicsRequestFacts facts = currentFacts();
            if (facts == null)
                return null;

            if (!facts.HasLogic(logicId))
                return Reject(context, GameLogicsRequestCodec.UnknownLogicCode);

            if (!heads.TryAdvance(context, ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision, out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
                return null;

            if (!ActorOperationTerminalResult.TryCreateCommittedCampaignOnly(
                    advancedCampaignRevision,
                    unchangedCharacterRevision,
                    new[] { GameLogicsRequestCodec.AppliedCode },
                    out ActorOperationTerminalResult committed))
                return null;

            return committed;
        }

        private static ActorOperationTerminalResult Reject(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                new[] { code },
                out ActorOperationTerminalResult terminal)
                ? terminal
                : null;
        }
    }

    /// <summary>
    /// The registered form of the request route. It delegates every registry
    /// and dispatcher question to the handler. After a commit it applies the
    /// call to the host's game once, and it logs one line for each peer whose
    /// request is refused, once per session epoch. A refusal or a replay never
    /// reaches the effects.
    /// </summary>
    internal sealed class GameLogicsRequestHostRoute : IHostCommandHandler
    {
        private readonly GameLogicsRequestCommandHandler handler;
        private readonly IGameLogicsRequestEffects effects;
        private readonly Action<string> log;
        private readonly HashSet<ulong> refusedPeers = new HashSet<ulong>();
        private ulong refusedEpoch;

        public GameLogicsRequestHostRoute(
            GameLogicsRequestCommandHandler handler,
            IGameLogicsRequestEffects effects,
            Action<string> log)
        {
            this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
            this.effects = effects ?? throw new ArgumentNullException(nameof(effects));
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public string HandlerToken => handler.HandlerToken;

        public int MaximumPayloadBytes => handler.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => handler.IntentPolicy;

        public HostCommandCustodyClass CustodyClass => handler.CustodyClass;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return handler.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            ActorOperationTerminalResult result = handler.Execute(context, canonicalPayload);
            if (result != null && result.State == ActorOperationReceiptState.Committed &&
                GameLogicsRequestCodec.TryDecodePayload(canonicalPayload, out GameLogicsRequestKind kind, out string logicId))
            {
                effects.Apply(kind, logicId);
                return result;
            }

            LogRefusalOnce(context);
            return result;
        }

        private void LogRefusalOnce(ActorOperationContext context)
        {
            if (context == null)
                return;

            if (refusedEpoch != context.SessionEpoch)
            {
                refusedPeers.Clear();
                refusedEpoch = context.SessionEpoch;
            }

            if (refusedPeers.Add(context.AuthenticatedActorSteamId))
                log("[GameLogics] Request refused for peer " + context.AuthenticatedActorSteamId +
                    " in this session; the host applied nothing.");
        }
    }
}
