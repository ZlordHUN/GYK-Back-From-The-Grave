using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only attribution of a direct Item.UseItem call that is not already
    /// inside an explicitly attributed use or another producer operation. The
    /// native auto-use path calls Item.UseItem directly, so this patch gives that
    /// real use its own operation and lets the drop seam bind its outputs. The
    /// explicit WorldGameObject.UseItemFromInventory path opens its scope first,
    /// so this patch is inert there. It never refuses or changes a use.
    /// </summary>
    [HarmonyPatch(typeof(Item), "UseItem", new Type[]
    {
        typeof(WorldGameObject),
        typeof(Nullable<Vector3>)
    })]
    internal static class NativeProducerAutoUsePatch
    {
        [HarmonyPrefix]
        private static void Prefix(Item __instance, WorldGameObject wgo,
            bool __runOriginal, out NativeProducerUseAttribution __state)
        {
            __state = __runOriginal && NativeProducerAttribution.Innermost() == null
                ? NativeProducerUseSeam.Begin(wgo ?? MainGame.me?.player, __instance)
                : null;
        }

        [HarmonyPostfix]
        private static void Postfix(NativeProducerUseAttribution __state, bool __runOriginal)
        {
            NativeProducerUseSeam.Finish(__state, __runOriginal);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            NativeProducerUseAttribution __state)
        {
            NativeProducerUseSeam.Abort(__state);
            return __exception;
        }
    }
}
