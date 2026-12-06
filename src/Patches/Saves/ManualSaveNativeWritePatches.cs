using System;
using HarmonyLib;
using GraveyardKeeperCoop.Features;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Guards only the exact reserved slot objects created by the manual-save
    /// coordinator. Every untracked native save keeps the original game path.
    /// </summary>
    [HarmonyPatch]
    internal static class ManualSaveNativeWritePatches
    {
        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool SaveSlotInfoAndData_Prefix(
            object[] __args,
            out ManualSaveNativeWriteCoordinator.EntryScope __state)
        {
            return ManualSaveNativeWriteCoordinator.SaveSlotInfoAndDataPrefix(
                __args, out __state);
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyFinalizer]
        internal static Exception SaveSlotInfoAndData_Finalizer(
            Exception __exception,
            object[] __args,
            ManualSaveNativeWriteCoordinator.EntryScope __state)
        {
            return ManualSaveNativeWriteCoordinator.SaveSlotInfoAndDataFinalizer(
                __exception, __args, __state);
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool SaveGameDataToSlot_Prefix(
            object[] __args,
            out ManualSaveNativeWriteCoordinator.EntryScope __state)
        {
            return ManualSaveNativeWriteCoordinator.SaveGameDataToSlotPrefix(
                __args, out __state);
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyFinalizer]
        internal static Exception SaveGameDataToSlot_Finalizer(
            Exception __exception,
            ManualSaveNativeWriteCoordinator.EntryScope __state)
        {
            return ManualSaveNativeWriteCoordinator.SaveGameDataToSlotFinalizer(
                __exception, __state);
        }

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void GameSavePrepareForSave_Prefix(GameSave __instance)
        {
            ManualSaveNativeWriteCoordinator.GameSavePrepareForSavePrefix(__instance);
        }

        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void GameSaveToBinary_Prefix(GameSave __instance)
        {
            ManualSaveNativeWriteCoordinator.GameSaveToBinaryPrefix(__instance);
        }

        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPostfix]
        internal static void GameSaveToBinary_Postfix(GameSave __instance, byte[] __result)
        {
            ManualSaveNativeWriteCoordinator.GameSaveToBinaryPostfix(
                __instance, __result);
        }
    }
}
