using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(FishingGUI), "UpdateTakingOut")]
    internal static class FishingRecipeUnlockPatches
    {
        [HarmonyPrefix]
        internal static void Prefix(FishingGUI __instance, bool ___is_success_fishing, Item ____fish,
            int ____throwing_distance_int, out FishingRecipeUnlockSync.CatchScope __state) =>
            FishingRecipeUnlockSync.Begin(__instance, ___is_success_fishing, ____fish,
                ____throwing_distance_int, out __state);

        [HarmonyPostfix]
        internal static void Postfix(FishingGUI __instance, bool ___is_success_fishing, Item ____fish,
            int ____throwing_distance_int, FishingRecipeUnlockSync.CatchScope __state, bool __runOriginal) =>
            FishingRecipeUnlockSync.Complete(__state, __instance, ___is_success_fishing, ____fish,
                ____throwing_distance_int, __runOriginal);

        [HarmonyFinalizer]
        internal static Exception Finalizer(FishingRecipeUnlockSync.CatchScope __state, Exception __exception)
        {
            FishingRecipeUnlockSync.End(__state);
            return __exception;
        }
    }
}
