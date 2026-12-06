using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The guest's current-node context for scene.write:v1 (decision CS, note CS). Every FlowInput is built by
    /// FlowNode.AddFlowInput with its handler (FlowNode.cs:256-266), so the prefix wraps each handler once, when the port is
    /// registered. The wrapper pushes the node's graph, ID and kind while the handler runs and pops them after it returns.
    /// It changes no handler's arguments and no result, and it does nothing on the host's own game.
    /// </summary>
    [HarmonyPatch(typeof(FlowNode))]
    internal static class SceneWriteContextPatches
    {
        [HarmonyPatch(typeof(FlowNode), nameof(FlowNode.AddFlowInput), new[] { typeof(string), typeof(FlowHandler), typeof(string) })]
        [HarmonyPrefix]
        internal static void AddFlowInput_Prefix(FlowNode __instance, ref FlowHandler pointer)
        {
            pointer = SceneWriteGuestLive.WrapFlowInput(__instance, pointer);
        }
    }
}
