using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Owns the return-value decision made before native CollectDrop. Keeping
    /// this narrow policy separate lets boundary tests execute the exact
    /// production admission path without recreating the Harmony patch.
    /// </summary>
    internal static class DropCollectionPrefixPolicy
    {
        /// <summary>
        /// The count the game's collector may take from a drop once online sync has its say (the postfix of
        /// <c>WorldGameObject.CanCollectDrop</c>). A native count of zero stays zero. Probing the native room for the
        /// partial-pickup intercept reads the native count as it is. A drop the host's own claim book reserves to another
        /// member is not collectable by the host's collector at all: the game targets a drop whenever this is above zero,
        /// the targeted drop then flies after its collector and stays targeted after the claim is refused, and the
        /// host's copy of the drop is the one the reach check and the save read. Zero lets the game release the target
        /// (<c>DropCollectorComponent.CheckDrop</c> calls <c>UnsuccessfullPickup</c>) and the copy never moves. Otherwise
        /// only a whole stack is collectable.
        /// </summary>
        internal static int CollectableCount(
            int nativeCount,
            DropResGameObject drop,
            bool probingNativeRoom,
            bool syncEnabled,
            bool acceptedLocalCollector,
            Func<DropResGameObject, bool> reservedToAnotherMember)
        {
            if (probingNativeRoom) return nativeCount;
            if (!syncEnabled || !acceptedLocalCollector || drop?.res == null || drop.res.is_tech_point)
                return nativeCount;
            if (nativeCount > 0 && reservedToAnotherMember != null && reservedToAnotherMember(drop))
                return 0;
            return DropClaimPolicy.WholeStackCollectableCount(nativeCount, drop.res.value);
        }

        internal static bool CanRunVanilla(
            DropResGameObject drop,
            WorldGameObject player,
            Func<bool> syncEnabled,
            Func<bool> applyingRemoteState,
            Func<bool> consumeAcceptedAwardPermit,
            Func<bool> isAcceptedLocalCollector,
            Func<bool> isOnlineCoopEnabled,
            Func<bool> tryClaim)
        {
            if (drop == null || drop.res == null)
                return true;
            if (syncEnabled == null || !syncEnabled() ||
                applyingRemoteState != null && applyingRemoteState())
                return true;
            if (consumeAcceptedAwardPermit != null && consumeAcceptedAwardPermit())
                return true;
            if (drop.is_collected)
                return false;
            if (drop.res.is_tech_point)
                return true;
            if (isAcceptedLocalCollector == null || !isAcceptedLocalCollector())
                return true;
            if (tryClaim == null)
                return isOnlineCoopEnabled == null || !isOnlineCoopEnabled();
            return tryClaim();
        }
    }
}
