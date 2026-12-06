using System;
using System.Collections.Generic;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The starter trunk holds a full set for every player, and each player
    /// takes their own (user decision 12-06). The trunk's contents never
    /// change, so the items this player has already taken all of are shown
    /// grayed in their own trunk window. Display only: what can be taken is
    /// decided by <c>QuestSideEffectSync.TryClaimPersonalRewardSource</c>.
    /// </summary>
    [HarmonyPatch]
    internal static class StarterTrunkViewPatch
    {
        private static readonly AccessTools.FieldRef<ChestGUI, WorldGameObject> ChestObjectField =
            CreateChestObjectField();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ChestGUI), "Open", new Type[] { typeof(WorldGameObject) })]
        private static void OpenPostfix(ChestGUI __instance) => GrayTakenStarterItems(__instance);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ChestGUI), "FullRedrawPanels")]
        private static void FullRedrawPanelsPostfix(ChestGUI __instance) =>
            GrayTakenStarterItems(__instance);

        private static void GrayTakenStarterItems(ChestGUI gui)
        {
            try
            {
                if (gui == null || gui.chest_panel == null || ChestObjectField == null)
                    return;
                HashSet<string> taken =
                    QuestSideEffectSync.GetStarterItemsTakenHere(ChestObjectField(gui));
                if (taken == null)
                    return;
                gui.chest_panel.FilterItems((item, widget) =>
                    item != null && !item.IsEmpty() && taken.Contains(item.id)
                        ? InventoryWidget.ItemFilterResult.Inactive
                        : InventoryWidget.ItemFilterResult.Active);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[StarterTrunkView] Could not gray the taken starter items: " +
                    ex.Message);
            }
        }

        private static AccessTools.FieldRef<ChestGUI, WorldGameObject> CreateChestObjectField()
        {
            try
            {
                return AccessTools.FieldRefAccess<ChestGUI, WorldGameObject>("_chest_obj");
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
