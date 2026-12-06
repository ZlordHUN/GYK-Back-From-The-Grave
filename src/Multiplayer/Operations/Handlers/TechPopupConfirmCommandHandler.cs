using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's view of its open shared popups. The live seam reads the
    /// host's technology presentation state; the tests supply a fake.
    /// </summary>
    internal interface ITechPopupConfirmHost
    {
        /// <summary>
        /// True when the popup of this kind and ID is open on the host, its gate
        /// holds (lifecycle, world and save), and no confirmation has advanced it.
        /// </summary>
        bool IsConfirmable(string presentationKind, string popupId);
    }

    /// <summary>
    /// The native side of a committed confirmation on the host. It is called
    /// once for each commit the route reports, never for a refusal or a replay.
    /// It must not throw.
    /// </summary>
    internal interface ITechPopupConfirmEffects
    {
        void ApplyConfirmed(string presentationKind, string popupId);
    }

    /// <summary>What the composition needs to decide a confirmation. <see cref="Unavailable"/> refuses every one.</summary>
    internal sealed class TechPopupConfirmRouteSources
    {
        public static readonly TechPopupConfirmRouteSources Unavailable =
            new TechPopupConfirmRouteSources(new NoPopups(), new NoEffects());

        public TechPopupConfirmRouteSources(ITechPopupConfirmHost host, ITechPopupConfirmEffects effects)
        {
            Host = host ?? throw new ArgumentNullException(nameof(host));
            Effects = effects ?? throw new ArgumentNullException(nameof(effects));
        }

        public ITechPopupConfirmHost Host { get; }
        public ITechPopupConfirmEffects Effects { get; }

        private sealed class NoPopups : ITechPopupConfirmHost
        {
            public bool IsConfirmable(string presentationKind, string popupId) { return false; }
        }

        private sealed class NoEffects : ITechPopupConfirmEffects
        {
            public void ApplyConfirmed(string presentationKind, string popupId)
            {
            }
        }
    }

    /// <summary>
    /// The host command handler <c>technology.popup:confirm:v1</c>. A member
    /// that closes a shared popup asks the host to confirm it. The host decides
    /// against the authenticated actor and session, the actor's heads, and the
    /// popup it has open. Nothing is applied for an actor that is not admitted,
    /// and nothing is applied for a refused popup.
    /// </summary>
    internal sealed class TechPopupConfirmCommandHandler : IHostCommandHandler
    {
        private readonly Func<ITechPopupConfirmHost> currentHost;
        private readonly Func<ActorOperationHeadLedger> currentHeads;

        public TechPopupConfirmCommandHandler(
            Func<ITechPopupConfirmHost> currentHost,
            Func<ActorOperationHeadLedger> currentHeads)
        {
            this.currentHost = currentHost ?? throw new ArgumentNullException(nameof(currentHost));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
        }

        public string HandlerToken => TechPopupConfirmCodec.ConfirmToken;

        public int MaximumPayloadBytes => TechPopupConfirmCodec.PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return TechPopupConfirmCodec.TryDeriveTrigger(canonicalPayload, out expected);
        }

        /// <summary>
        /// Decide one confirmation for the authenticated actor. A request that
        /// fails the actor, session or payload checks gets no answer. A request
        /// for a popup the host does not hold open, or one that does not match,
        /// is refused with a deterministic answer and changes nothing.
        /// </summary>
        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !TechPopupConfirmCodec.TryDecodePayload(canonicalPayload, out string kind, out string popupId))
                return null;

            // Fail closed: the actor must be admitted in this epoch, hold heads
            // and present the revisions the ledger holds.
            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.IsAdmittedActor(context.AuthenticatedActorSteamId) ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
                return null;

            ITechPopupConfirmHost host = currentHost();
            if (host == null || !host.IsConfirmable(kind, popupId))
                return Reject(context);

            if (!ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                    context.ExpectedCampaignRevision,
                    context.ExpectedCharacterRevision,
                    new[] { TechPopupConfirmCodec.AcceptedCode },
                    out ActorOperationTerminalResult committed))
                return null;

            return committed;
        }

        private static ActorOperationTerminalResult Reject(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                new[] { TechPopupConfirmCodec.RefusedCode },
                out ActorOperationTerminalResult terminal)
                ? terminal
                : null;
        }
    }

    /// <summary>
    /// The registered form of the confirmation route. After a commit it applies
    /// the confirmation on the host once. A refusal or a replay never reaches
    /// the effects.
    /// </summary>
    internal sealed class TechPopupConfirmHostRoute : IHostCommandHandler
    {
        private readonly TechPopupConfirmCommandHandler handler;
        private readonly ITechPopupConfirmEffects effects;

        public TechPopupConfirmHostRoute(TechPopupConfirmCommandHandler handler, ITechPopupConfirmEffects effects)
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
                TechPopupConfirmCodec.TryDecodePayload(canonicalPayload, out string kind, out string popupId))
            {
                ApplyCommittedConfirmation(kind, popupId);
            }

            return result;
        }

        // The one place a committed confirmation reaches the host's presentation state.
        private void ApplyCommittedConfirmation(string presentationKind, string popupId)
        {
            effects.ApplyConfirmed(presentationKind, popupId);
        }
    }
}
