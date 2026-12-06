using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        /// <summary>
        /// Records the bag a host-decided vendor sale inserted into the local keeper's
        /// inventory (Phase A, nested inventory item 6). It is the witness a collected
        /// drop leaves, named by the sale instead of the drop, and it travels and is
        /// acknowledged with the same personal checkpoint. The recorder itself checks the
        /// session, the actor and the exact root reference before anything is kept.
        /// </summary>
        internal static bool TryRecordLocalVendorSaleBag(
            ActorOperationSessionBinding session,
            string saleWitnessId,
            WorldGameObject player,
            Item playerData,
            Item insertedBag,
            bool rootSecondary,
            ushort rootIndex)
        {
            InventorySync sync = Instance;
            return sync != null && VendorSaleRules.TryParseWitnessId(saleWitnessId, out ulong _, out uint _) &&
                sync.TryRecordLocalBagAcquisition(session, saleWitnessId, player, playerData, insertedBag,
                    rootSecondary, rootIndex);
        }
    }
}
