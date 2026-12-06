using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for tavern.settlement:v1 (notes FG). A settlement takes the target's lease for the
    /// authenticated actor, runs the campaign part once on the host's copy and answers with the amount granted. A
    /// resend is answered from the settlement record. A close gives the lease back. A request that fails the
    /// actor, session, head or holder checks gets no answer; a refused one gets a deterministic refusal and
    /// changes nothing.
    /// </summary>
    internal sealed class TavernSettlementCommandHandler : IHostCommandHandler
    {
        private readonly Func<TavernSettlementBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly VendorTradeHolderResolver resolveHolder;
        private readonly Func<float> clockSeconds;
        private readonly Func<ITavernSettlementEffects> currentEffects;

        public TavernSettlementCommandHandler(
            Func<TavernSettlementBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            VendorTradeHolderResolver resolveHolder,
            Func<float> clockSeconds,
            Func<ITavernSettlementEffects> currentEffects)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.resolveHolder = resolveHolder ?? throw new ArgumentNullException(nameof(resolveHolder));
            this.clockSeconds = clockSeconds ?? throw new ArgumentNullException(nameof(clockSeconds));
            this.currentEffects = currentEffects ?? throw new ArgumentNullException(nameof(currentEffects));
        }

        public string HandlerToken => TavernSettlementWire.Token;

        public int MaximumPayloadBytes => TavernSettlementWire.PayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return TavernSettlementWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !TavernSettlementWire.TryDecodePayload(canonicalPayload, out byte kind, out long target,
                    out uint revision, out string eventId, out ulong nonce))
            {
                return null;
            }

            // Fail closed: the actor must be admitted in this epoch, hold heads, and present the revisions the ledger holds.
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

            TavernSettlementBook book = currentBook();
            if (book == null || !resolveHolder(context.AuthenticatedActorSteamId, out WorkstationHolder holder) ||
                holder.ActorSteamId != context.AuthenticatedActorSteamId)
            {
                return null;
            }

            float now = clockSeconds();
            ulong epoch = context.SessionEpoch;
            switch (kind)
            {
                case TavernSettlementWire.RenewKind:
                    if (book.Renew(epoch, target, holder, revision, now) == WorkstationLeaseOutcome.Renewed)
                        return Commit(context, TavernSettlementWire.GrantedCode, revision, 0f);
                    break;
                case TavernSettlementWire.CloseKind:
                    if (book.Close(epoch, target, holder, revision, now) == WorkstationLeaseOutcome.Released)
                        return Commit(context, TavernSettlementWire.ReleasedCode, revision, 0f);
                    break;
                default:
                    if (TavernSettlementAuthority.TrySettle(book, currentEffects(), epoch, holder, kind, target,
                            eventId, nonce, now, out uint granted, out TavernSettlementReceipt receipt,
                            requireEventReportWitness: kind == TavernSettlementWire.EventReportKind))
                    {
                        return Commit(context, TavernSettlementWire.GrantedCode, granted, receipt.Amount);
                    }

                    break;
            }

            return Refuse(context);
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context, byte code, uint revision, float amount)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                TavernSettlementWire.EncodeAnswer(code, revision, amount),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                TavernSettlementWire.EncodeAnswer(TavernSettlementWire.RefusedCode, 0U, 0f),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
