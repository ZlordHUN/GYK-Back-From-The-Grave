using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Releases the clock hold of Flow_WaitDay when its time-lapse finishes (slice d-cov5j, note EM). The node's Finished output
    /// runs from the timer that ends the lapse, not from the node's own handler, so the output's call is the one place to see it.
    /// The postfix does nothing unless the clock hold is open and the output is the Finished output of a Flow_WaitDay node.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneWriteClockHoldPatch
    {
        private const string WaitDayNodeName = "Flow_WaitDay";
        private const string FinishedOutputName = "Finished";

        [HarmonyPatch(typeof(FlowOutput), nameof(FlowOutput.Call))]
        [HarmonyPostfix]
        internal static void Call_Postfix(FlowOutput __instance)
        {
            try
            {
                if (__instance == null || !EnvironmentHold.IsHeldFor(EnvironmentHold.ClockKind)) return;
                if (__instance.name != FinishedOutputName || __instance.parent == null ||
                    __instance.parent.GetType().Name != WaitDayNodeName) return;
                EnvironmentHold.Restore(EnvironmentHold.ClockKind);
            }
            catch (System.Exception)
            {
            }
        }
    }
}
