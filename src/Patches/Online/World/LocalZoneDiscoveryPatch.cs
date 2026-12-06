using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(GameSave), nameof(GameSave.OnEnteredWorldZone))]
    internal static class LocalZoneDiscoveryPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(GameSave __instance, WorldZone z, out ZoneNavSync.LocalDiscoveryObservation __state)
        {
            __state = ZoneNavSync.CaptureLocalZoneDiscovery(__instance, z);
        }

        [HarmonyPostfix]
        internal static void Postfix(GameSave __instance, WorldZone z, ZoneNavSync.LocalDiscoveryObservation __state)
        {
            ZoneNavSync.CompleteLocalZoneDiscovery(__state, __instance, z);
        }
    }
}
