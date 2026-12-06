using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>Resolves a remote actor's current holder incarnation from the character registry.</summary>
    internal delegate bool VendorTradeHolderResolver(ulong actorSteamId, out WorkstationHolder holder);

    /// <summary>
    /// The host's decision for vendor.trade:lease:v1 (decision 77). It opens,
    /// renews or closes one vendor's trade window in the host's book, for the
    /// authenticated actor only. It also decides the sale itself (Phase A,
    /// nested inventory item 6): a member's native commit of a purchase runs
    /// only after the host granted that exact sale for that payer under the
    /// payer's own live lease. A request that fails the actor, session,
    /// head or holder checks gets no answer; a refused one gets a
    /// deterministic refusal and changes nothing.
    /// </summary>
    internal sealed class VendorTradeLeaseCommandHandler : IHostCommandHandler
    {
        private readonly Func<VendorTradeLeaseBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly VendorTradeHolderResolver resolveHolder;
        private readonly Func<float> clockSeconds;

        public VendorTradeLeaseCommandHandler(
            Func<VendorTradeLeaseBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            VendorTradeHolderResolver resolveHolder,
            Func<float> clockSeconds)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.resolveHolder = resolveHolder ?? throw new ArgumentNullException(nameof(resolveHolder));
            this.clockSeconds = clockSeconds ?? throw new ArgumentNullException(nameof(clockSeconds));
        }

        public string HandlerToken => VendorTradeLeaseWire.Token;

        public int MaximumPayloadBytes => VendorTradeLeaseWire.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return VendorTradeLeaseWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !VendorTradeLeaseWire.TryDecodePayload(canonicalPayload, out byte kind, out long vendorUniqueId,
                    out uint revision))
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

            VendorTradeLeaseBook book = currentBook();
            if (book == null || !resolveHolder(context.AuthenticatedActorSteamId, out WorkstationHolder holder) ||
                holder.ActorSteamId != context.AuthenticatedActorSteamId)
            {
                return null;
            }

            float now = clockSeconds();
            ulong epoch = context.SessionEpoch;
            switch (kind)
            {
                case VendorTradeLeaseWire.OpenKind:
                    WorkstationLeaseOutcome opened = book.Open(epoch, vendorUniqueId, holder, now, out uint openedRevision);
                    if (opened == WorkstationLeaseOutcome.Granted || opened == WorkstationLeaseOutcome.Renewed)
                        return Commit(context, VendorTradeLeaseWire.HeldCode, openedRevision);
                    break;
                case VendorTradeLeaseWire.RenewKind:
                    if (book.Renew(epoch, vendorUniqueId, holder, revision, now) == WorkstationLeaseOutcome.Renewed)
                        return Commit(context, VendorTradeLeaseWire.HeldCode, revision);
                    break;
                case VendorTradeLeaseWire.CloseKind:
                    if (book.Close(epoch, vendorUniqueId, holder, revision, now) == WorkstationLeaseOutcome.Released)
                        return Commit(context, VendorTradeLeaseWire.ReleasedCode, revision);
                    break;
                case VendorTradeLeaseWire.SaleKind:
                    // The sale is decided only under the payer's own live lease on this vendor at this revision:
                    // the same exclusive lease the window holds, renewed here so it cannot lapse in between.
                    if (VendorTradeLeaseWire.TryDecodeSalePayload(canonicalPayload, out long saleVendor, out uint saleRevision,
                            out uint saleSerial, out string digest, out float total, out string purchasedItemId) &&
                        book.Renew(epoch, saleVendor, holder, saleRevision, now) == WorkstationLeaseOutcome.Renewed)
                    {
                        VendorSaleDecision decided = book.Sales.Decide(epoch, context.AuthenticatedActorSteamId,
                            saleVendor, saleRevision,
                            new VendorSaleOffer { Digest = digest, Total = total, PurchasedItemId = purchasedItemId },
                            saleSerial, now, out VendorSaleRecord _);
                        if (decided == VendorSaleDecision.Granted || decided == VendorSaleDecision.Replayed)
                            return Commit(context, VendorTradeLeaseWire.SaleGrantedCode, saleRevision);
                    }
                    break;
                case VendorTradeLeaseWire.SaleCancelKind:
                    // The payer reports it will not run the native commit of its grant. Only its own
                    // reservation ends; a delivered sale keeps its outcome.
                    if (VendorTradeLeaseWire.TryDecodeSaleCancelPayload(canonicalPayload, out _, out uint cancelRevision,
                            out uint cancelSerial))
                    {
                        VendorSaleRefundOutcome refunded = book.Sales.Refund(context.AuthenticatedActorSteamId,
                            cancelSerial, VendorSaleRefundReason.Cancelled, now);
                        // A repeated cancel of a refunded sale is answered the same way; a delivered sale is not refunded.
                        if (refunded == VendorSaleRefundOutcome.Refunded || refunded == VendorSaleRefundOutcome.AlreadyRefunded)
                            return Commit(context, VendorTradeLeaseWire.ReleasedCode, cancelRevision);
                    }
                    break;
            }

            return Refuse(context);
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context, byte code, uint revision)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                VendorTradeLeaseWire.EncodeAnswer(code, revision),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                VendorTradeLeaseWire.EncodeAnswer(VendorTradeLeaseWire.RefusedCode, 0U),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
