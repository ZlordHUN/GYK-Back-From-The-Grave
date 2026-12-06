using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The "Save as new campaign" entry of the in-game save menu, in the menu's own style: one more
    /// row cloned from the game's own slot row (the same prefab the "New Save" row is made from),
    /// right under "New Save", with no new art. Only the host of a running campaign sees it, and
    /// it is disabled (greyed, with a chat line when it is used) while another player is admitted.
    /// What it does is in <see cref="CampaignSaveManifestPatches.StartSaveAsNewCampaign"/>.
    /// </summary>
    public partial class SaveSlotsMenuPatches
    {
        internal const string SaveAsNewCampaignLabel = "Save as new campaign";

        private static readonly Color UnavailableLabelColor = new Color(0.55f, 0.55f, 0.55f, 1f);

        private sealed class SaveAsNewCampaignEntry
        {
            internal SaveSlotsMenuGUI Menu;
        }

        // Keyed by the row, so a destroyed row's entry goes with it.
        private static readonly ConditionalWeakTable<SaveSlotGUI, SaveAsNewCampaignEntry>
            saveAsNewCampaignEntries = new ConditionalWeakTable<SaveSlotGUI, SaveAsNewCampaignEntry>();

        private static readonly BindingFlags PrivateInstance =
            BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>Adds the entry under "New Save" when the in-game Save Game menu is drawn.</summary>
        [HarmonyPatch("RedrawSlots")]
        [HarmonyPostfix]
        public static void RedrawSlots_SaveAsNewCampaign(SaveSlotsMenuGUI __instance)
        {
            try
            {
                if (!MainMenuPatches.IsSaveGameMode || !MainMenuPatches.WasInGame ||
                    MainMenuPatches.IsLoadGameMode || MainMenuPatches.IsModsMode)
                    return;
                ManualSaveSlotsGUI manualMenu = ManualSaveSlotsGUI.Instance;
                if (manualMenu != null && manualMenu.IsInCustomMode()) return;

                NewCampaignForkMenuState state = CampaignSaveManifestPatches.GetNewCampaignForkMenuState();
                if (state == NewCampaignForkMenuState.Hidden) return;

                var slots = typeof(SaveSlotsMenuGUI).GetField("_slots", PrivateInstance)
                    ?.GetValue(__instance) as List<SaveSlotGUI>;
                var prefab = typeof(SaveSlotsMenuGUI).GetField("_save_slot_prefab", PrivateInstance)
                    ?.GetValue(__instance) as SaveSlotGUI;
                var table = typeof(SaveSlotsMenuGUI).GetField("_slots_table", PrivateInstance)
                    ?.GetValue(__instance) as SimpleUITable;
                var scrollView = typeof(SaveSlotsMenuGUI).GetField("_scroll_view", PrivateInstance)
                    ?.GetValue(__instance) as UIScrollView;
                if (slots == null || slots.Count == 0 || prefab == null || !(bool)prefab ||
                    table == null)
                    return;

                // RedrawSlots clears and rebuilds the rows each time, so there is no earlier entry.
                SaveSlotGUI newSave = slots[0];
                SaveSlotGUI entry = prefab.Copy(null, true, "");
                if (entry == null || !(bool)entry) return;
                // Named like every other row (the game's own clone name): the table lays rows out
                // in hierarchy order, and a name of its own could change that if it sorts them.
                entry.Show(null);
                entry.slot_name.text = SaveAsNewCampaignLabel;
                if (state == NewCampaignForkMenuState.Unavailable)
                    entry.slot_name.color = UnavailableLabelColor;
                saveAsNewCampaignEntries.Add(entry, new SaveAsNewCampaignEntry { Menu = __instance });

                // The row list owns the rows (the menu destroys them on its next Clear), and the
                // table lays children out in hierarchy order.
                slots.Insert(1, entry);
                if (newSave != null && (bool)newSave)
                    entry.transform.SetSiblingIndex(newSave.transform.GetSiblingIndex() + 1);

                table.Reposition();
                if (scrollView != null)
                {
                    scrollView.ResetPosition();
                    scrollView.UpdateScrollbars(true);
                }
                if (BaseGUI.for_gamepad && __instance.gamepad_controller != null)
                    __instance.gamepad_controller.ReinitItems(false);
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[CampaignFork] The save menu entry could not be added: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        /// <summary>True when the row is the "Save as new campaign" entry.</summary>
        internal static bool IsSaveAsNewCampaignEntry(SaveSlotGUI row) =>
            row != null && saveAsNewCampaignEntries.TryGetValue(row, out _);

        /// <summary>
        /// The entry was chosen (mouse or gamepad). On success the menu closes back to the pause
        /// menu, as a save over an existing slot does; on any other end it stays open, as a failed
        /// manual save does, and the chat line says what happened.
        /// </summary>
        internal static void SelectSaveAsNewCampaign(SaveSlotGUI row)
        {
            if (row == null || !saveAsNewCampaignEntries.TryGetValue(row, out SaveAsNewCampaignEntry entry))
                return;
            SaveSlotsMenuGUI menu = entry.Menu;
            if (!ManualSaveNewSaveFlow.TryCaptureMenuGeneration(menu, out object generation))
                return;

            CampaignSaveManifestPatches.StartSaveAsNewCampaign(answer =>
            {
                if (answer == null || answer.Kind != NewCampaignForkKind.Created) return;
                if (!ManualSaveNewSaveFlow.IsCurrentMenuGeneration(menu, generation)) return;
                ResetSaveLoadModeAfterSave();
                menu.Hide(true);
                GUIElements.me?.ingame_menu?.Open();
            });
        }
    }

    /// <summary>
    /// Routes a choice of the "Save as new campaign" row to the fork instead of the slot it would
    /// otherwise select. Every other row is untouched.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotGUI), "OnSlotSelect")]
    public static class SaveSlotGuiSaveAsNewCampaignPatches
    {
        [HarmonyPrefix]
        public static bool OnSlotSelect_Prefix(SaveSlotGUI __instance)
        {
            if (!SaveSlotsMenuPatches.IsSaveAsNewCampaignEntry(__instance)) return true;
            SaveSlotsMenuPatches.SelectSaveAsNewCampaign(__instance);
            return false;
        }
    }
}
