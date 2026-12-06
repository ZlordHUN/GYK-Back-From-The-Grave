using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// A save cut owns the live world's pause until it exits. InGameMenuGUI.Hide reaches this native
    /// method to unpause; capture that intent and keep the held world stopped until release.
    /// </summary>
    [HarmonyPatch(typeof(MainGame), "SetPausedMode")]
    internal static class HostCheckpointPausePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(bool __0)
            => HostWorldPauseFreezeController.ShouldRunPauseChange(__0);
    }
}
