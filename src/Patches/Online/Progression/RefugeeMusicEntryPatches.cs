using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(PlayerComponent), "UpdateZone")]
    internal static class RefugeeMusicTransitionPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(PlayerComponent __instance, out DLCSync.RefugeeMusicEntry __state)
        {
            __state = null;
            try { __state = DLCSync.Instance?.BeginRefugeeMusicEntry(__instance); }
            catch (Exception) { }
        }

        [HarmonyFinalizer]
        internal static Exception Finalizer(Exception __exception, DLCSync.RefugeeMusicEntry __state)
        {
            __state?.Owner.EndRefugeeMusicEntry(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(WorldZone), "OnPlayerEnter")]
    internal static class RefugeeMusicEntryPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(WorldZone __instance)
        {
            try { DLCSync.Instance?.PrepareRefugeeMusicForEntry(__instance); }
            catch (Exception) { }
        }
    }
}
