using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Notes FU (decision 111): a workbench's worker removal from CraftComponent.StartRemovalCraft is decided by the host. The
    /// method drops the worker's ground item and removes the worker to stock inside one body. The StartRemoval prefix now
    /// commits that worker transaction before native recipe mutation, while this transpiler defers the worker drop as a
    /// fallback and gates the recipe-needs drop when an exact station receipt owns the refund. It replaces exactly three
    /// calls with <see cref="ZombieWorkerRemovalShims"/>. Any count change fails the patch rather than leave a native call
    /// behind or suppress an unrelated drop.
    /// </summary>
    [HarmonyPatch(typeof(CraftComponent), nameof(CraftComponent.StartRemovalCraft))]
    internal static class ZombieWorkerRemovalPatches
    {
        private static readonly MethodInfo NativeDrop = AccessTools.Method(typeof(WorldGameObject), "DropItem",
            new[] { typeof(Item), typeof(Direction), typeof(Vector3), typeof(float), typeof(bool) });

        private static readonly MethodInfo NativeDropItems = AccessTools.Method(typeof(WorldGameObject), "DropItems",
            new[] { typeof(List<Item>), typeof(Direction) });

        private static readonly MethodInfo NativeRemove = AccessTools.Method(typeof(WorldMap), "RemoveZombieWorkerToStock",
            new[] { typeof(WorldGameObject), typeof(string) });

        private static readonly MethodInfo ShimDrop = AccessTools.Method(typeof(ZombieWorkerRemovalShims), nameof(ZombieWorkerRemovalShims.DropWorkerGroundItem));

        private static readonly MethodInfo ShimRecipeDrop = AccessTools.Method(typeof(ZombieWorkerRemovalShims), nameof(ZombieWorkerRemovalShims.DropRemovalRecipeMaterials));

        private static readonly MethodInfo ShimRemove = AccessTools.Method(typeof(ZombieWorkerRemovalShims), nameof(ZombieWorkerRemovalShims.RemoveWorkerToStock));

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> StartRemovalCraft_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (NativeDrop == null || NativeDropItems == null || NativeRemove == null || ShimDrop == null ||
                ShimRecipeDrop == null || ShimRemove == null)
                throw new InvalidOperationException("[ZombieWorker] The removal call targets did not resolve.");

            var list = new List<CodeInstruction>(instructions);
            int drops = 0;
            int recipeDrops = 0;
            int removes = 0;
            foreach (CodeInstruction instruction in list)
            {
                if (instruction.Calls(NativeDrop))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = ShimDrop;
                    drops++;
                }
                else if (instruction.Calls(NativeDropItems))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = ShimRecipeDrop;
                    recipeDrops++;
                }
                else if (instruction.Calls(NativeRemove))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = ShimRemove;
                    removes++;
                }
            }

            if (drops != 1 || recipeDrops != 1 || removes != 1)
                throw new InvalidOperationException("[ZombieWorker] StartRemovalCraft has " + drops + " worker ground drops, " +
                    recipeDrops + " recipe material drops, and " + removes + " removals; expected one of each.");
            return list;
        }
    }
}
