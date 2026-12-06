using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>Captures the native AddToInventory result for the active granted CollectDrop call.</summary>
    [HarmonyPatch]
    internal static class DropPlacementHarmonyPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyPrefix]
        internal static void WorldGameObject_AddToInventory_Prefix(
            WorldGameObject __instance, Item item, out DropPlacementFrame.Insertion __state)
        {
            __state = DropPlacementFrame.BeginInsertion(__instance, item);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyPostfix]
        internal static void WorldGameObject_AddToInventory_Postfix(
            bool __result, DropPlacementFrame.Insertion __state)
        {
            DropPlacementFrame.CompleteInsertion(__state, __result, null);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyFinalizer]
        internal static Exception WorldGameObject_AddToInventory_Finalizer(
            Exception __exception, DropPlacementFrame.Insertion __state)
        {
            DropPlacementFrame.CompleteInsertion(__state, false, __exception);
            return __exception;
        }
    }
}
