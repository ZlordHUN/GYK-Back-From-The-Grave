using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's game facts a technology purchase is decided against: the
    /// definition of a technology by its identifier, and the campaign's
    /// technology lists. The live seam reads the native balance data and the
    /// host's save; the tests supply a fake.
    /// </summary>
    internal interface ITechPurchaseHostFacts
    {
        /// <summary>The host's definition of a technology, or false when the game holds no such one.</summary>
        bool TryReadDefinition(string technologyId, out TechnologyDefinitionView definition);

        /// <summary>The host's campaign lists, or null when no campaign is loaded.</summary>
        ITechnologyCampaignView Campaign { get; }
    }

    /// <summary>
    /// The native side of a committed purchase on the host. It is called once
    /// for each commit the handler reports, never for a refusal or a replay.
    /// It must not throw.
    /// </summary>
    internal interface ITechPurchaseEffects
    {
        void ApplyCommitted(string technologyId);
    }

    /// <summary>
    /// What the composition needs to decide a purchase: the host's facts and
    /// the native side of a commit. <see cref="Unavailable"/> refuses every
    /// purchase, because it knows no technology.
    /// </summary>
    internal sealed class TechPurchaseRouteSources
    {
        public static readonly TechPurchaseRouteSources Unavailable =
            new TechPurchaseRouteSources(new NoFacts(), new NoEffects());

        public TechPurchaseRouteSources(ITechPurchaseHostFacts facts, ITechPurchaseEffects effects)
        {
            Facts = facts ?? throw new ArgumentNullException(nameof(facts));
            Effects = effects ?? throw new ArgumentNullException(nameof(effects));
        }

        public ITechPurchaseHostFacts Facts { get; }
        public ITechPurchaseEffects Effects { get; }

        private sealed class NoFacts : ITechPurchaseHostFacts
        {
            public bool TryReadDefinition(string technologyId, out TechnologyDefinitionView definition)
            {
                definition = null;
                return false;
            }

            public ITechnologyCampaignView Campaign => null;
        }

        private sealed class NoEffects : ITechPurchaseEffects
        {
            public void ApplyCommitted(string technologyId)
            {
            }
        }
    }

    /// <summary>
    /// The host command route <c>technology.purchase:v1</c>. A member asks to
    /// buy one technology at a price it read from its own balance data; the
    /// host checks the technology, its parents and the price, and commits the
    /// unlock. The buyer's points are not part of this command: the buyer
    /// debits them after the accepting answer, from its own character.
    ///
    /// The host does not check the buyer's points balance. The buyer's game
    /// checks it with the native <c>CanBuyTech</c> before it sends, as it did
    /// before this route existed (owner decision 64).
    /// </summary>
    internal sealed class TechPurchaseCommandHandler : IHostCommandHandler
    {
        private readonly Func<ITechPurchaseHostFacts> currentFacts;
        private readonly Func<ActorOperationHeadLedger> currentHeads;

        public TechPurchaseCommandHandler(
            Func<ITechPurchaseHostFacts> currentFacts,
            Func<ActorOperationHeadLedger> currentHeads)
        {
            this.currentFacts = currentFacts ?? throw new ArgumentNullException(nameof(currentFacts));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
        }

        public string HandlerToken => TechPurchaseCodec.PurchaseToken;

        public int MaximumPayloadBytes => TechPurchaseCodec.PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return TechPurchaseCodec.TryDeriveTrigger(canonicalPayload, out expected);
        }

        /// <summary>
        /// Decide one purchase for the authenticated actor. Nothing changes
        /// unless the actor is an admitted head holder of this epoch and the
        /// planner accepts the technology, its parents and the price. The
        /// balance is not read here: the planner is given a balance that is
        /// finite and larger than any price, so its balance check always
        /// passes, and the buyer checks its own points before it sends.
        /// </summary>
        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !TechPurchaseCodec.TryDecodePayload(canonicalPayload, out string technologyId, out TechnologyPrice price))
                return null;

            // Fail closed: the actor must hold heads in this epoch and the
            // gate's expected revisions must be the ones the ledger holds.
            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
                return null;

            ITechPurchaseHostFacts facts = currentFacts();
            ITechnologyCampaignView campaign = facts?.Campaign;
            if (campaign == null)
                return null;

            TechnologyDefinitionView definition;
            if (!FindDefinition(facts, technologyId, out definition))
                definition = null;

            TechnologyUnlockRefusal refusal;
            TechnologyUnlockPlan plan;
            if (!TechnologyUnlockPlan.TryPlanPurchase(
                    definition,
                    campaign,
                    id => FindDefinition(facts, id, out TechnologyDefinitionView parent) ? parent : null,
                    BalanceNotChecked,
                    price,
                    out plan,
                    out refusal))
            {
                return Reject(context, (byte)(TechPurchaseCodec.RefusalCodeBase + (byte)refusal));
            }

            if (plan == null || plan.Kind != TechnologyPlanKind.Purchase)
                return null;

            if (!heads.TryAdvance(context, ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision, out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
                return null;

            if (!ActorOperationTerminalResult.TryCreateCommittedCampaignOnly(
                    advancedCampaignRevision,
                    unchangedCharacterRevision,
                    new[] { TechPurchaseCodec.AcceptedCode },
                    out ActorOperationTerminalResult committed))
                return null;

            return committed;
        }

        /// <summary>
        /// The balance the planner is given. Finite and above every price, so
        /// the planner's own balance check passes. The host never reads a
        /// member's points here; the buyer checks them natively before it sends.
        /// </summary>
        private static float BalanceNotChecked(string key)
        {
            return float.MaxValue;
        }

        private static bool FindDefinition(ITechPurchaseHostFacts facts, string technologyId,
            out TechnologyDefinitionView definition)
        {
            definition = null;
            return facts != null && facts.TryReadDefinition(technologyId, out definition);
        }

        private ActorOperationTerminalResult Reject(ActorOperationContext context, byte code)
        {
            if (code == 0 || !TryCreateRejection(context, code, out ActorOperationTerminalResult terminal))
                return null;
            return terminal;
        }

        private static bool TryCreateRejection(ActorOperationContext context, byte code,
            out ActorOperationTerminalResult terminal)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                new[] { code },
                out terminal);
        }

    }

    /// <summary>
    /// The registered form of the purchase route. It delegates every registry
    /// and dispatcher question to the handler, and after a commit it applies
    /// the unlock to the host's game once. A refusal or a replay never reaches
    /// the effects.
    /// </summary>
    internal sealed class TechPurchaseHostRoute : IHostCommandHandler
    {
        private readonly TechPurchaseCommandHandler handler;
        private readonly ITechPurchaseEffects effects;

        public TechPurchaseHostRoute(TechPurchaseCommandHandler handler, ITechPurchaseEffects effects)
        {
            this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
            this.effects = effects ?? throw new ArgumentNullException(nameof(effects));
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
                TechPurchaseCodec.TryDecodePayload(canonicalPayload, out string technologyId, out TechnologyPrice _))
            {
                effects.ApplyCommitted(technologyId);
            }

            return result;
        }
    }

}
