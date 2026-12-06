using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of vendor.trade:lease:v1 (decision 77). It asks the host
    /// to open, renew or close one NPC vendor's trade window, to decide or cancel
    /// one exact sale under that lease, and reports the answer. Nothing is applied
    /// here: the window opens only on a grant, and a sale's native commit only on
    /// the host's decision for that sale.
    /// </summary>
    internal static class VendorTradeLeaseSend
    {
        /// <summary>No answer came back (the request failed or the host did not answer).</summary>
        public const byte NoAnswerCode = 0;

        /// <summary>
        /// The live host inputs of the vendor trade route: the registry's holder and the host clock.
        /// It also names where the host's nested-chest custody finds the session's sale book.
        /// </summary>
        internal static VendorTradeHostSeams LiveHostSeams()
        {
            VendorSaleCreditSource.Install(() => HostCommandComposition.Current?.VendorLeases?.Sales,
                () => SteamP2PManager.HostCommandNowTicks() / 10000000f);
            return new VendorTradeHostSeams(
                SteamIdCharacterResolver.TryResolveWorkstationHolder,
                () => SteamP2PManager.HostCommandNowTicks() / 10000000f);
        }

        /// <summary>
        /// Sends one open, renew or close with a fresh intent. The callback runs once with the
        /// answer code and the lease revision. False, with the reason, when nothing was sent.
        /// </summary>
        internal static bool TrySend(
            byte kind,
            long vendorUniqueId,
            uint revision,
            Action<byte, uint> onAnswer,
            out string reason)
        {
            if (!VendorTradeLeaseWire.TryEncodePayload(kind, vendorUniqueId, revision, out byte[] payload))
            {
                reason = "the vendor is not a trade lease target";
                return false;
            }
            return TrySendPayload(payload, onAnswer, out reason);
        }

        /// <summary>
        /// Asks the host to decide one exact sale under the lease the member holds. Each press
        /// is one sale with its own serial; a repeat of the frame is answered from the record.
        /// </summary>
        internal static bool TrySendSale(
            long vendorUniqueId,
            uint revision,
            uint serial,
            VendorSaleOffer sale,
            Action<byte, uint> onAnswer,
            out string reason)
        {
            if (sale == null || !sale.IsValid ||
                !VendorTradeLeaseWire.TryEncodeSalePayload(vendorUniqueId, revision, serial, sale.Digest, sale.Total,
                    sale.CreditsBag ? sale.PurchasedItemId : string.Empty, out byte[] payload))
            {
                reason = "the sale is not a vendor sale the host can decide";
                return false;
            }
            return TrySendPayload(payload, onAnswer, out reason);
        }

        /// <summary>Reports that the member will not run the native commit of a granted sale.</summary>
        internal static bool TrySendSaleCancel(
            long vendorUniqueId,
            uint revision,
            uint serial,
            Action<byte, uint> onAnswer,
            out string reason)
        {
            if (!VendorTradeLeaseWire.TryEncodeSaleCancelPayload(vendorUniqueId, revision, serial, out byte[] payload))
            {
                reason = "the sale is not a vendor sale the host can refund";
                return false;
            }
            return TrySendPayload(payload, onAnswer, out reason);
        }

        private static bool TrySendPayload(byte[] payload, Action<byte, uint> onAnswer, out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!VendorTradeLeaseWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the vendor is not a trade lease target";
                return false;
            }

            var pending = new Pending(onAnswer);
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    pending.HandleLeaseAnswer,
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>One request's answer receiver. It reports the host's answer once.</summary>
        private sealed class Pending
        {
            private readonly Action<byte, uint> onAnswer;

            public Pending(Action<byte, uint> onAnswer)
            {
                this.onAnswer = onAnswer;
            }

            internal void HandleLeaseAnswer(HostCommandOutcome answer)
            {
                if (onAnswer == null)
                    return;
                if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                    (answer.Result.Disposition != HostCommandDisposition.Committed &&
                     answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                    !VendorTradeLeaseWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code, out uint revision))
                {
                    onAnswer(NoAnswerCode, 0U);
                    return;
                }

                onAnswer(code, revision);
            }
        }
    }
}
