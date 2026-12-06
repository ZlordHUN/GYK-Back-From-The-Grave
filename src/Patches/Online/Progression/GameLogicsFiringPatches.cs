using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Holds the native timer table back on a member of a synchronized online
    /// session. The host's rows reach members through the technology snapshot.
    /// </summary>
    [HarmonyPatch]
    internal static class GameLogicsFiringPatches
    {
        [HarmonyPatch(typeof(GameLogics), "Update")]
        [HarmonyPrefix]
        internal static bool GameLogics_Update_Prefix()
        {
            var sync = TechSync.Instance;
            return sync == null || sync.ShouldRunGameLogicsTimers();
        }
    }
}
