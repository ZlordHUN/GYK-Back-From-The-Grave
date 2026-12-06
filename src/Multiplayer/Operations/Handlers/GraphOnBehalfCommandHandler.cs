using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for graph.onbehalf:v1 (note GB). A member's start of a reviewed object graph asks the host to run
    /// that graph once on its own copy. The host checks that the sender is an admitted actor of this epoch with current heads,
    /// then decides with <see cref="GraphOnBehalfAuthority"/>. A granted run is committed; a refusal gets a deterministic
    /// rejection and changes nothing.
    /// </summary>
    internal sealed class GraphOnBehalfCommandHandler : IHostCommandHandler
    {
        private readonly Func<GraphOnBehalfBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<IGraphOnBehalfHostStations> currentStations;

        public GraphOnBehalfCommandHandler(
            Func<GraphOnBehalfBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<IGraphOnBehalfHostStations> currentStations)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentStations = currentStations ?? throw new ArgumentNullException(nameof(currentStations));
        }

        public string HandlerToken => GraphOnBehalfWire.Token;

        public int MaximumPayloadBytes => GraphOnBehalfWire.PayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return GraphOnBehalfWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !GraphOnBehalfWire.TryDecodeRequest(canonicalPayload, out byte kind, out long unique,
                    out string objectId, out string scriptName, out ulong nonce))
            {
                return null;
            }

            GraphOnBehalfBook book = Admit(context);
            if (book == null)
                return null;

            bool granted = GraphOnBehalfAuthority.TryDecide(book, currentStations(), context.AuthenticatedActorSteamId,
                kind, unique, objectId, scriptName, nonce);
            return granted ? Commit(context) : Refuse(context);
        }

        /// <summary>
        /// Fail closed: the actor must be admitted in this epoch, hold heads, present the revisions the ledger holds, and the
        /// book must belong to this epoch. Returns the book, or null.
        /// </summary>
        private GraphOnBehalfBook Admit(ActorOperationContext context)
        {
            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.IsAdmittedActor(context.AuthenticatedActorSteamId) ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
            {
                return null;
            }

            GraphOnBehalfBook book = currentBook();
            return book != null && book.SessionEpoch == context.SessionEpoch ? book : null;
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                GraphOnBehalfWire.EncodeAnswer(GraphOnBehalfWire.GrantedCode),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                GraphOnBehalfWire.EncodeAnswer(GraphOnBehalfWire.RefusedCode),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
