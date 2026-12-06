using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The received-profile item lane admits a document and a decoded native
    /// tree. This compares the worker identities the budgeted document decode
    /// already reported with the exact native tree before the prepared
    /// candidate set is published, so a callback cannot substitute a different
    /// producer/worker claim behind the profile JSON. It is a
    /// document-versus-tree refusal only: custody and campaign head remain
    /// owned by the live install lanes.
    /// </summary>
    internal static class ProfileItemClaimPolicy
    {
        internal static bool TryMatch(
            ItemProducerClaim decoded,
            Item item,
            out string error)
        {
            error = string.Empty;
            if (item == null)
            {
                error = "profile item claim is present in the document but absent from the tree";
                return false;
            }

            try
            {
                if (!NativeItemStateBoundary.TryClaim(
                        item,
                        out ItemProducerClaim native,
                        out string _))
                {
                    error = "profile item producer claim could not be read";
                    return false;
                }

                long[] decodedIds = decoded.WorkerIds ?? Array.Empty<long>();
                long[] nativeIds = native.WorkerIds ?? Array.Empty<long>();
                if (decodedIds.Length != nativeIds.Length)
                {
                    error = "profile item worker claim differs from its document";
                    return false;
                }
                for (int i = 0; i < decodedIds.Length; i++)
                {
                    if (decodedIds[i] != nativeIds[i])
                    {
                        error = "profile item worker claim differs from its document";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception)
            {
                error = "profile item producer claim could not be read safely";
                return false;
            }
        }

        /// <summary>
        /// Standalone document-versus-tree form for callers that have not
        /// already performed a budgeted decode. The received-profile install
        /// lane uses the claim overload above with its existing shared budget.
        /// </summary>
        internal static bool TryMatch(
            string json,
            Item item,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json))
                return true;
            try
            {
                if (!BoundedItemJson.TryValidate(
                        json,
                        ItemOwnershipContext.SteamIdCharacterState,
                        out ItemProducerClaim decoded,
                        out string _))
                {
                    error = "profile item producer claim could not be read";
                    return false;
                }
                return TryMatch(decoded, item, out error);
            }
            catch (Exception)
            {
                error = "profile item producer claim could not be read safely";
                return false;
            }
        }
    }
}
