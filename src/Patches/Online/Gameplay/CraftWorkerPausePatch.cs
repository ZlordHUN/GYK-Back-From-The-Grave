using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(CraftComponent), "SetWorkerPausedMode")]
    internal static class CraftWorkerPausePatch
    {
        private static void Prefix(CraftComponent __instance, bool paused,
            out CraftSync.LocalWorkerPauseTransition __state)
        {
            __state = CraftSync.Instance?.CaptureLocalWorkerPauseTransition(__instance, paused);
        }

        private static void Postfix(CraftComponent __instance, CraftSync.LocalWorkerPauseTransition __state)
        {
            CraftSync.Instance?.NotifyLocalWorkerPauseTransition(__instance, __state);
        }
    }
}
