using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Notes FI, FL, FM and the correction (decision 111): a crafted zombie is created once, by the host. Three native sites
    /// are touched, and each is active only in its own case.
    /// <list type="bullet">
    /// <item>A member's craft completion starts its end script with WorldGameObject.AttachFlowScript (a plain name) or with
    /// GS.RunFlowScript (a "g:" name). Inside that completion, on a member's game, a creation graph is held: the member
    /// applies its personal part and sends worker.zombie:v1 Create. Every other start runs natively.</item>
    /// <item>GS.SetPlayerEnable is the native player-enable write. On the host it is skipped only inside a marked on-behalf run
    /// (the host's copy of a member's creation). The node's flow continues.</item>
    /// </list>
    /// </summary>
    [HarmonyPatch(typeof(WorldGameObject))]
    internal static class ZombieWorkerCreatePatches
    {
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.AttachFlowScript))]
        [HarmonyPrefix]
        internal static bool AttachFlowScript_Prefix(WorldGameObject __instance, string flowscript_name,
            WorldGameObject interractor, ref CustomFlowScript __result)
        {
            if (ZombieWorkerCreateHold.TryHold(__instance, flowscript_name, flowscript_name) ||
                GraphOnBehalfPatches.TryHoldZeroHp(__instance, flowscript_name, interractor))
            {
                __result = null;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript))]
        [HarmonyPrefix]
        internal static bool RunFlowScript_Prefix(string uscript_name, ref CustomFlowScript __result)
        {
            if (string.IsNullOrEmpty(uscript_name) || !ZombieWorkerCreateHold.TryHold(null, "g:" + uscript_name, uscript_name))
                return true;
            __result = null;
            return false;
        }

        // The native player-enable write. It is skipped only when a marked on-behalf instance causes it; no node class is named.
        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyPrefix]
        internal static bool SetPlayerEnable_Prefix()
        {
            return !ZombieWorkerOnBehalfPolicy.SkipsPersonalNode(ObserverReplayMarks.OnBehalfCausedNow());
        }
    }
}
