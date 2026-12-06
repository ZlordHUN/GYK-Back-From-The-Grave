using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(Flow_IsDungeonLvlCompleted), "IsDungeonLvlCompleted", new[] { typeof(Flow) })]
    internal static class DungeonCompletionQueryPatches
    {
        [HarmonyPrefix]
        internal static bool Prefix(Flow_IsDungeonLvlCompleted __instance, Flow flow) =>
            DungeonCompletionQuery.Run(__instance, flow);
    }
}
