using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Observe-only producer attribution of an item use. It is a separate patch from
    // the personal-use deferral so that gate is untouched: this one runs last, opens
    // an attribution only for an invocation whose native use will run, and its
    // finalizer closes whatever is still open. It never changes the use.
    [HarmonyPatch(
        typeof(WorldGameObject),
        nameof(WorldGameObject.UseItemFromInventory),
        new Type[]
        {
            typeof(Item),
            typeof(Nullable<Vector3>),
            typeof(Item)
        })]
    internal static class NativeProducerUsePatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        private static void Prefix(
            WorldGameObject __instance,
            Item item,
            bool __runOriginal,
            out NativeProducerUseAttribution __state)
        {
            __state = __runOriginal ? NativeProducerUseSeam.Begin(__instance, item) : null;
        }

        [HarmonyPostfix]
        private static void Postfix(NativeProducerUseAttribution __state, bool __runOriginal)
        {
            NativeProducerUseSeam.Finish(__state, __runOriginal);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(
            Exception __exception,
            NativeProducerUseAttribution __state)
        {
            // Harmony runs finalizers on success too; a closed attribution is inert.
            NativeProducerUseSeam.Abort(__state);
            return __exception;
        }
    }
}
