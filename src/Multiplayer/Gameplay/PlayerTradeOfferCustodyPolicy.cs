using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-side admission for the final offers of one trade, checked before
    /// the host freezes a commit. It is a refusal of the one custody form the
    /// trade receiver cannot verify today: a worker-bound item.
    /// <para>
    /// The host cannot prove that a remote offer is really in the sender's
    /// inventory (that needs a wire escrow claim), and it has no worker custody
    /// evidence for the offer's items. A worker-bearing item would therefore be
    /// transferred without the worker ever being resolved against the campaign
    /// registry. Refusing the trade here is safe: it happens before any escrow
    /// is consumed or any delivery is frozen, so both participants keep their
    /// items and the host's cancellation settles the trade.
    /// </para>
    /// <para>
    /// The check is a bounded claim walk over the exact offer documents. It
    /// reads no native Item, evaluates no expression and is not custody proof;
    /// worker-free offers keep the existing path unchanged. A malformed offer
    /// document is refused rather than admitted.
    /// </para>
    /// </summary>
    internal static class PlayerTradeOfferCustodyPolicy
    {
        internal const string WorkerBoundRefusal =
            "a trade offer contains worker-bound items that cannot be verified until worker custody exists";
        internal const string InvalidOfferRefusal =
            "a trade offer document could not be validated for worker custody";

        internal static bool TryAdmitOffers(
            IList<string> inviterOffer,
            IList<string> inviteeOffer,
            out string refusal)
        {
            refusal = WorkerBoundRefusal;
            if (!IsWorkerFree(inviterOffer, out refusal) ||
                !IsWorkerFree(inviteeOffer, out refusal))
                return false;
            refusal = string.Empty;
            return true;
        }

        private static bool IsWorkerFree(IList<string> offer, out string refusal)
        {
            refusal = WorkerBoundRefusal;
            if (offer == null) return true;
            for (int i = 0; i < offer.Count; i++)
            {
                string json = offer[i];
                if (string.IsNullOrEmpty(json)) continue;
                if (!BoundedItemJson.TryValidate(
                        json,
                        ItemOwnershipContext.SteamIdCharacterState,
                        out ItemProducerClaim claim,
                        out string _))
                {
                    // Fail closed. The manager already shape-validated the
                    // offer before Ready, so this is a defensive boundary.
                    refusal = InvalidOfferRefusal;
                    return false;
                }
                if (claim.ClaimsWorkerCustody || claim.WorkerCount > 0)
                    return false;
            }
            return true;
        }
    }
}
