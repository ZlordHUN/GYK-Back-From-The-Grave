using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The Item.AddItem producer patch. The prefix captures a bounded before
    /// snapshot and, outside an existing WGO/Item frame, opens the direct owner
    /// frame. The postfix reads back the actual stored stacks and falls back to
    /// the input argument only when the snapshot/read-back is unavailable. The
    /// finalizer owns a partial native exception without duplicating the
    /// postfix's stored result. Observe-only.
    /// </summary>
    [HarmonyPatch(typeof(Item), "AddItem", new Type[]
    {
        typeof(Item),
        typeof(bool)
    })]
    internal static class ItemAddItemProducerPatch
    {
        private sealed class ItemInsertionObservation
        {
            internal NativeProducerAttribution.NativeProducerInventoryInsertion Frame;
            internal NativeProducerInventoryReadBackAttempt ReadBack;
        }

        static void Prefix(Item __instance, out ItemInsertionObservation __state)
        {
            var observation = new ItemInsertionObservation
            {
                Frame = NativeProducerAttribution.BeginDirectInventoryInsertion(__instance)
            };
            if (NativeProducerAttribution.Innermost() != null &&
                NativeProducerInventoryReadBack.TrySnapshot(__instance,
                    out NativeProducerInventorySnapshot before))
                observation.ReadBack = new NativeProducerInventoryReadBackAttempt(before);
            __state = observation;
        }

        static void Postfix(Item __instance, Item item, bool __result,
            ItemInsertionObservation __state)
        {
            bool readBack = TryRecordReadBack(__state, __instance);
            if (__result && !readBack)
                NativeProducerAttribution.RecordInventoryOutput(item, __instance);
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state?.Frame, __instance, __instance);
            if (!__result) return;
            if (InventorySync.IsSuppressingMutationCapture)
                return;

            StoryItemObservation.Added(__instance, item);
            InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
            if (JoinerProfileManager.IsOwnedByLocalPlayer(__instance))
            {
                JoinerProfileManager.NotifyPersonalInventoryChanged(
                    $"added {item?.id ?? "item"}");
            }
        }

        static Exception Finalizer(Item __instance, Exception __exception,
            ItemInsertionObservation __state)
        {
            TryRecordReadBack(__state, __instance);
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state?.Frame, __instance, __instance);
            return __exception;
        }

        private static bool TryRecordReadBack(
            ItemInsertionObservation observation, Item owner)
        {
            if (observation?.ReadBack == null ||
                !observation.ReadBack.TryCollect(
                    owner, out NativeProducerStoredOutput[] results))
                return false;
            for (int i = 0; i < results.Length; i++)
            {
                NativeProducerAttribution.RecordStoredInventoryOutput(
                    results[i].Item, results[i].DestinationOwner,
                    results[i].PriorCount);
            }
            return true;
        }
    }
}
