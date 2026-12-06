using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The shared native stock-move boundary. Online host mutations must arrive through a one-use permit issued at their
    /// exact callsite while the surrounding native body or host command owns the session worker lease. Raw recursive calls
    /// from native callbacks therefore cannot start a second worker mutation or escape checkpoint exclusion.
    /// </summary>
    [HarmonyPatch(typeof(WorldMap), "RemoveZombieWorkerToStock", new[] { typeof(WorldGameObject), typeof(string) })]
    internal static class ZombieWorkerNativeStockPatches
    {
        private const string HeldResult = "worker removal is held by the session authority";

        [HarmonyPrefix]
        internal static bool Prefix(WorldGameObject __0, string __1, ref string __result,
            out ZombieWorkerRemovalHold.NativeStockPatchCall __state)
        {
            __state = null;
            try
            {
                if (ZombieWorkerRemovalHold.TryConsumeNativeStockPermit(__0, __1, out __state))
                    return true;
            }
            catch (Exception)
            {
                __state?.Complete(ZombieWorkerRemovalOutcome.Interrupted);
                __state = null;
            }

            __result = HeldResult;
            return false;
        }

        [HarmonyPostfix]
        internal static void Postfix(string __result, ZombieWorkerRemovalHold.NativeStockPatchCall __state)
        {
            __state?.Complete(string.IsNullOrEmpty(__result)
                ? ZombieWorkerRemovalOutcome.Removed
                : ZombieWorkerRemovalOutcome.Refused);
        }

        [HarmonyFinalizer]
        internal static Exception Finalizer(Exception __exception,
            ZombieWorkerRemovalHold.NativeStockPatchCall __state)
        {
            if (__exception != null)
                __state?.Complete(ZombieWorkerRemovalOutcome.Interrupted);
            return __exception;
        }
    }
}
