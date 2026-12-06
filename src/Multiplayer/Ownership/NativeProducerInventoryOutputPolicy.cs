using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The pure product-side capture of one inventory item tree, used both for
    /// the Item argument handed to AddItem and for a concrete stored stack read
    /// back after a copy/split/merge. The content digest and worker claim come
    /// from the supplied Item through <see cref="ItemContentDigest"/> and
    /// <see cref="NativeItemStateBoundary"/>; the caller supplies the basis and
    /// prior count. This stays separate from live session/Steam state so portable
    /// suites can link it against Item doubles. It never evaluates an expression,
    /// refuses or mutates an insertion.
    /// </summary>
    internal static class NativeProducerInventoryOutputPolicy
    {
        /// <summary>
        /// Classifies the supplied outer inventory owner. Only the exact local
        /// player is <see cref="NativeProducerDestinationKind.Character"/>;
        /// another player's world object is RemoteCharacter, never the local
        /// character and never a plain world object.
        /// </summary>
        internal static NativeProducerDestination DescribeWorldObject(
            bool isPlayer, bool isLocalPlayer, string objectId, long uniqueId)
        {
            NativeProducerDestinationKind kind = !isPlayer
                ? NativeProducerDestinationKind.WorldObject
                : isLocalPlayer
                    ? NativeProducerDestinationKind.Character
                    : NativeProducerDestinationKind.RemoteCharacter;
            return new NativeProducerDestination(kind, objectId, uniqueId);
        }

        internal static NativeProducerDestination DescribeItemInventory(string itemId)
            => new NativeProducerDestination(
                NativeProducerDestinationKind.ItemInventory, itemId, 0L);

        /// <summary>
        /// Captures the supplied Item tree (an input argument or a stored read-back
        /// result). A null/empty item, an unreadable digest or a failed claim costs
        /// only the corresponding field; the bounded observation still records the
        /// item's id/value and claim status. Never throws.
        /// </summary>
        internal static bool TryCreate(
            Item item, in NativeProducerDestination destination,
            out NativeProducerOutput output)
        {
            output = default(NativeProducerOutput);
            if (item == null || string.IsNullOrEmpty(item.id)) return false;
            try
            {
                byte[] digest = null;
                try
                {
                    if (!ItemContentDigest.TryCompute(item, out digest, out _))
                        digest = null;
                }
                catch (Exception)
                {
                    digest = null;
                }

                long[] workerIds = null;
                NativeProducerClaimReadStatus claimStatus =
                    NativeProducerClaimReadStatus.Refused;
                try
                {
                    if (NativeItemStateBoundary.TryClaim(
                            item, out ItemProducerClaim claim, out _))
                    {
                        workerIds = claim.WorkerIds;
                        claimStatus = claim.HasClaim
                            ? NativeProducerClaimReadStatus.Claimed
                            : NativeProducerClaimReadStatus.None;
                    }
                    else
                    {
                        claimStatus = NativeProducerClaimReadStatus.Refused;
                    }
                }
                catch (Exception)
                {
                    workerIds = null;
                    claimStatus = NativeProducerClaimReadStatus.Unreadable;
                }

                output = new NativeProducerOutput(item.id, item.value, digest,
                    workerIds, claimStatus, destination);
                return true;
            }
            catch (Exception)
            {
                output = default(NativeProducerOutput);
                return false;
            }
        }
    }
}
