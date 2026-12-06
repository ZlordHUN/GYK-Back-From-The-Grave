using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum DropPlacementOutcome : byte
    {
        Unclear = 0,
        NotPlaced = 1,
        Placed = 2
    }

    /// <summary>Judges whether the native pickup actually placed its own item.</summary>
    internal static class DropPlacementPolicy
    {
        internal static bool IsNativeBagShell(Item item, Func<bool> isCurrent = null)
        {
            bool Current()
            {
                try { return isCurrent == null || isCurrent(); }
                catch (Exception) { return false; }
            }

            if (item == null || !Current()) return false;
            try
            {
                bool isBag = item.is_bag;
                if (!Current() || !isBag)
                    return false;
                string itemId = item.id;
                int value = item.value;
                int size = item.inventory_size;
                List<Item> primary = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                int primaryCount = primary?.Count ?? 0;
                int secondaryCount = secondary?.Count ?? 0;
                return Current() && !string.IsNullOrEmpty(itemId) && value == 1 &&
                    size >= 0 && primary != null && primaryCount >= 0 &&
                    secondaryCount >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsEmptyNativeBag(Item item, Func<bool> isCurrent = null)
        {
            bool Current()
            {
                try { return isCurrent == null || isCurrent(); }
                catch (Exception) { return false; }
            }

            if (item == null || !Current()) return false;
            try
            {
                bool isBag = item.is_bag;
                if (!Current() || !isBag)
                    return false;
                string itemId = item.id;
                int value = item.value;
                int size = item.inventory_size;
                List<Item> primary = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                int primaryCount = primary?.Count ?? 0;
                int secondaryCount = secondary?.Count ?? 0;
                return Current() && !string.IsNullOrEmpty(itemId) && value == 1 &&
                    size >= 0 && primary != null && primaryCount == 0 &&
                    secondaryCount == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryCreateNativeBagShellCopy(
            Item item, Func<bool> isCurrent, out Item shellCopy)
        {
            shellCopy = null;
            bool Current()
            {
                try { return isCurrent == null || isCurrent(); }
                catch (Exception) { return false; }
            }
            if (!IsNativeBagShell(item, isCurrent) || !Current()) return false;
            try
            {
                var copy = new Item(item);
                if (copy == null || !Current()) return false;
                copy.inventory = new List<Item>();
                copy.secondary_inventory = new List<Item>();
                if (!IsEmptyNativeBag(copy, isCurrent) || !Current()) return false;
                shellCopy = copy;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static DropPlacementOutcome Decide(bool entered, bool nativeResult, bool threw,
            int countBefore, int countAfter, int value, bool personal, bool mayHaveSideEffects = false)
        {
            // A successful AddToInventory result is decisive even when auto-use immediately consumes the item.
            if (entered && nativeResult && !threw) return DropPlacementOutcome.Placed;
            // Custom insertions can add replacement outputs before returning false, and autouse can consume the original
            // item before throwing. A shared camp write has no personal counter at all. These paths need quarantine when
            // the native result is inconclusive; treating an unchanged collector count as proof of no effect would replay it.
            if (!personal || mayHaveSideEffects) return DropPlacementOutcome.Unclear;
            if (countAfter == countBefore) return DropPlacementOutcome.NotPlaced;
            if (value > 0 && (long)countAfter == (long)countBefore + value)
                return DropPlacementOutcome.Placed;
            return DropPlacementOutcome.Unclear;
        }
    }
}
