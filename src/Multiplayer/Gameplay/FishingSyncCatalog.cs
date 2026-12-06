namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The fish the running game defines, read from its balance data: the
    /// reservoirs (<c>ReservoirsDefinition</c>, with the distances each offers)
    /// and the fish definitions, named by their item id without the quality
    /// suffix, which is what <c>FishingGUI.UpdateTakingOut</c> writes into
    /// <c>known_fishes_clear</c> and into the third part of a
    /// <c>known_fishes</c> entry.
    /// </summary>
    internal sealed class BalanceFishCatalog : IFishCatalog
    {
        private readonly GameBalance balance;

        internal BalanceFishCatalog(GameBalance balance)
        {
            this.balance = balance;
        }

        public bool IsReady =>
            balance != null && balance.fishes_data != null && balance.reservoirs_data != null;

        public bool IsReservoir(string reservoirId) => Find(reservoirId) != null;

        public bool OffersDistance(string reservoirId, int distance)
        {
            ReservoirsDefinition reservoir = Find(reservoirId);
            return reservoir != null && reservoir.dist_avaliables != null &&
                distance >= 1 && distance <= reservoir.dist_avaliables.Length &&
                reservoir.dist_avaliables[distance - 1];
        }

        public bool IsFish(string nameWithoutQualitySuffix)
        {
            if (!IsReady || string.IsNullOrEmpty(nameWithoutQualitySuffix)) return false;
            foreach (FishDefinition fish in balance.fishes_data)
            {
                if (fish != null && !string.IsNullOrEmpty(fish.item_id) &&
                    ItemDefinition.StaticGetNameWithoutQualitySuffix(fish.item_id) == nameWithoutQualitySuffix)
                    return true;
            }
            return false;
        }

        private ReservoirsDefinition Find(string reservoirId)
        {
            if (!IsReady || string.IsNullOrEmpty(reservoirId)) return null;
            foreach (ReservoirsDefinition reservoir in balance.reservoirs_data)
            {
                if (reservoir != null && reservoir.id == reservoirId) return reservoir;
            }
            return null;
        }
    }

    /// <summary>The catalogue FishingSync judges fish ids by.</summary>
    internal static class FishCatalogs
    {
        /// <summary>A reader over the balance data loaded now; not ready while none is.</summary>
        internal static IFishCatalog Current() => new BalanceFishCatalog(GameBalance.me);
    }
}
