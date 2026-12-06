using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(AutopsyGUI), "OnBodyItemPress")]
    internal static class AutopsyExtractionPressPatch
    {
        private static bool Prefix(AutopsyGUI __instance, BaseItemCellGUI item_gui) =>
            !(CraftSync.Instance?.TryHandleAutopsyPress(__instance, item_gui) ?? false);
    }

    [HarmonyPatch(typeof(AutopsyGUI), "Open")]
    internal static class AutopsyExtractionOpenPatch
    {
        private static void Prefix(AutopsyGUI __instance) => CraftSync.Instance?.CancelAutopsyForGui(__instance);
    }

    [HarmonyPatch(typeof(AutopsyGUI), "Hide")]
    internal static class AutopsyExtractionHidePatch
    {
        private static void Prefix(AutopsyGUI __instance) => CraftSync.Instance?.CancelAutopsyForGui(__instance);
    }

    [HarmonyPatch(typeof(WorldGameObject), "RestoreSavedInventory")]
    internal static class AutopsyInventoryRefreshPatch
    {
        private static void Prefix(WorldGameObject __instance, Item inventory, out CraftSync.AutopsyInventoryRefresh __state) =>
            __state = CraftSync.Instance?.PrepareAutopsyInventoryRefresh(__instance, inventory);

        // A finalizer runs after both a successful restore and one that threw
        // midway. Completion is the same in both cases: a restore that never
        // adopted the replacement leaves the pending/active autopsy record
        // stale, so Complete either edges the intent forward or cancels it.
        private static Exception Finalizer(
            CraftSync.AutopsyInventoryRefresh __state,
            Exception __exception)
        {
            CraftSync.Instance?.CompleteAutopsyInventoryRefresh(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(WorldGameObject), "GiveItemToPlayersHands")]
    internal static class AutopsyBodyPickupPatch
    {
        private static void Prefix(WorldGameObject __instance) => CraftSync.Instance?.CancelAutopsyForStation(__instance);
    }
}
