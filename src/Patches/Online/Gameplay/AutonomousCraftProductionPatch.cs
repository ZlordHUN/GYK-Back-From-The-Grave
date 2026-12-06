using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(CraftComponent), "ReallyUpdateComponent")]
    internal static class AutonomousCraftProductionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CraftComponent __instance) =>
            CraftSync.MayRunAutonomousCraft(__instance);
    }

    [HarmonyPatch(typeof(CraftComponent), "DoAction")]
    internal static class AutomaticCraftActionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CraftComponent __instance, ref bool __result)
        {
            if (CraftSync.MayCompleteNativeCraft(__instance)) return true;
            __result = false;
            return false;
        }
    }
}
