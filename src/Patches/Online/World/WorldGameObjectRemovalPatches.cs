using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Decision 95 (K-Q2): the immediate removal of a shared building is decided on the host. A member's call is handed
    /// to the host as a removal request and the native branch is skipped; the host's call goes through the same checks.
    /// A timed removal craft is not touched.
    /// </summary>
    [HarmonyPatch]
    public static class WorldGameObjectRemovalPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.MarkForRemoval))]
        [HarmonyPrefix]
        public static bool MarkForRemoval_Prefix(WorldGameObject __instance)
        {
            try
            {
                return SpawnSync.MayRunNativeMarkForRemoval(__instance);
            }
            catch (Exception ex)
            {
                // Fail closed: a removal that cannot be decided is not run, so nothing is refunded or destroyed.
                CoopMod.Logger.LogError("[SpawnSync] Removal decision failed; the removal was not run: " + ex.Message);
                return false;
            }
        }
    }
}
