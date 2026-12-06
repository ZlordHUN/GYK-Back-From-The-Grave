using System;
using HarmonyLib;
using GraveyardKeeperCoop.Features;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Keeps native manual-save labels scoped to their exact reserved slot.
    /// Untracked vanilla saves retain the existing " - Manual" behavior.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotData))]
    public static partial class SaveSlotDataPatches
    {
        // Implemented in SaveSlotDataPatches.CoopSaveName.cs, which the
        // source-linked harnesses do not compile; there the call compiles away.
        static partial void TakeCoopCampaignSaveName(SaveSlotData slot, ref string name);

        [HarmonyPatch("PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void PrepareForSave_Prefix(SaveSlotData __instance)
        {
            if (GraveyardKeeperCoop.Multiplayer.LocalHostNativeReadCoordinator
                    .IsConversionOnlyOriginalSaveWriteTarget(__instance))
                throw new InvalidOperationException(
                    "The selected original save is protected during typed conversion.");

            if (!ManualSaveNativeWriteCoordinator.BeforeSlotPrepare(
                    __instance, out string error))
                throw new InvalidOperationException(
                    "The reserved manual save was refused before slot preparation: " + error);
        }

        [HarmonyPatch("PrepareForSave")]
        [HarmonyPostfix]
        public static void PrepareForSave_Postfix(SaveSlotData __instance)
        {
            if (ManualSaveNativeWriteCoordinator.TryGetTicket(__instance, out _))
            {
                ManualSaveNativeWriteCoordinator.AfterSlotPrepare(__instance);
                return;
            }

            // A co-op campaign save's own label (a named save, or the Auto Save of a sleep, which
            // is not made from the save menu) replaces the native date label.
            string coopName = null;
            TakeCoopCampaignSaveName(__instance, ref coopName);
            if (!string.IsNullOrEmpty(coopName))
            {
                __instance.real_time = coopName;
                CoopMod.Logger.LogInfo(
                    $"[SaveSlotDataPatch] Named the co-op campaign save: {__instance.real_time}");
                return;
            }

            if (MainMenuPatches.IsSaveGameMode)
            {
                __instance.real_time += " - Manual";
                CoopMod.Logger.LogInfo(
                    $"[SaveSlotDataPatch] Marked save as manual: {__instance.real_time}");
            }
        }
    }
}
