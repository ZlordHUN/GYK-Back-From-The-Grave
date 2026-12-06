using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    // Observe the original native operation, not a fresh ID/session selected
    // after collider, membership and grid callbacks have already run. These
    // void prefixes never skip native execution; exceptions propagate normally.
    [HarmonyPatch]
    internal static class LocalWorldZoneOperationPatches
    {
        [HarmonyPatch(typeof(WorldZone), nameof(WorldZone.EnableWorldZone))]
        [HarmonyPrefix]
        internal static void Enable_Prefix(WorldZone __instance, out ZoneNavSync.LocalWorldZoneOperation __state) =>
            __state = ZoneNavSync.CaptureLocalWorldZoneOperation(__instance, true);

        [HarmonyPatch(typeof(WorldZone), nameof(WorldZone.EnableWorldZone))]
        [HarmonyPostfix]
        internal static void Enable_Postfix(ZoneNavSync.LocalWorldZoneOperation __state, bool __runOriginal) =>
            ZoneNavSync.CompleteLocalWorldZoneOperation(__state, __runOriginal);

        [HarmonyPatch(typeof(WorldZone), nameof(WorldZone.DisableWorldZone))]
        [HarmonyPrefix]
        internal static void Disable_Prefix(WorldZone __instance, out ZoneNavSync.LocalWorldZoneOperation __state) =>
            __state = ZoneNavSync.CaptureLocalWorldZoneOperation(__instance, false);

        [HarmonyPatch(typeof(WorldZone), nameof(WorldZone.DisableWorldZone))]
        [HarmonyPostfix]
        internal static void Disable_Postfix(ZoneNavSync.LocalWorldZoneOperation __state, bool __runOriginal) =>
            ZoneNavSync.CompleteLocalWorldZoneOperation(__state, __runOriginal);
    }
}
