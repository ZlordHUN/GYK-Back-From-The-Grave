using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Notes FU (decision 111): a worker taken out of a porter station is decided by the host. The member's
    /// PorterStationGUI.TakeWorker is held whole; the host runs the shared removal once (worker.zombie:v1 PorterTake).
    /// </summary>
    [HarmonyPatch(typeof(PorterStationGUI), nameof(PorterStationGUI.TakeWorker))]
    internal static class ZombieWorkerPorterTakePatches
    {
        private static readonly MethodInfo NativeRemove = AccessTools.Method(typeof(WorldMap), "RemoveZombieWorkerToStock",
            new[] { typeof(WorldGameObject), typeof(string) });
        private static readonly MethodInfo ShimRemove = AccessTools.Method(typeof(ZombieWorkerRemovalShims),
            nameof(ZombieWorkerRemovalShims.RemoveWorkerToStock));

        /// <summary>Guest requests are held; the host holds a complete native take lease around stock and overhead writes.</summary>
        [HarmonyPrefix]
        private static bool TakeWorker_Prefix(PorterStationGUI __instance,
            out ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            __state = null;
            if (ZombieWorkerPorterTakeHold.TryHold(__instance))
                return false;
            if (ZombieWorkerPorterTakeHold.TryBeginNativeTake(__instance, out __state))
                return true;
            return false;
        }

        [HarmonyPostfix]
        private static void TakeWorker_Postfix(ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            __state?.CompleteFromNativeEntry(false);
        }

        [HarmonyFinalizer]
        private static Exception TakeWorker_Finalizer(Exception __exception,
            ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            if (__exception != null)
                __state?.CompleteFromNativeEntry(true);
            return __exception;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> TakeWorker_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (NativeRemove == null || ShimRemove == null)
                throw new InvalidOperationException("[ZombieWorker] The porter take stock-call targets did not resolve.");
            var body = new List<CodeInstruction>(instructions);
            int replaced = 0;
            foreach (CodeInstruction instruction in body)
            {
                if (!instruction.Calls(NativeRemove)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = ShimRemove;
                replaced++;
            }
            if (replaced != 1)
                throw new InvalidOperationException("[ZombieWorker] PorterStationGUI.TakeWorker has " + replaced +
                    " native stock calls; expected exactly one.");
            return body;
        }
    }
}
