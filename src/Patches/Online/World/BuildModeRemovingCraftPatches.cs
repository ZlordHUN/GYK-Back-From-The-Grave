using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Decisions 107 and 109: a member's dismantling work on a shared timed removal is sent to the host as a delta and the
    /// native removal progress is skipped on that copy, so a member never completes or refunds the removal locally. The host
    /// and personal objects keep the native progress.
    /// </summary>
    [HarmonyPatch]
    public static class BuildModeRemovingCraftPatches
    {
        [HarmonyPatch(typeof(BuildModeLogics), nameof(BuildModeLogics.ProcessRemovingCraft))]
        [HarmonyPrefix]
        public static bool ProcessRemovingCraft_Prefix(WorldGameObject wgo, float delta_time)
        {
            try
            {
                return SpawnSync.MayRunNativeRemovingCraft(wgo, delta_time);
            }
            catch (Exception ex)
            {
                // Fail closed: the removal progress is not run on this copy, so nothing is refunded or destroyed here.
                CoopMod.Logger.LogError("[SpawnSync] Removal work decision failed; the work was not run: " + ex.Message);
                return false;
            }
        }
    }
}
