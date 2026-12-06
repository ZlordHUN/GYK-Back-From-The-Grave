using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(CraftComponent), "End")]
    internal static class CraftEndPatch
    {
        static void Prefix(CraftComponent __instance, out CraftSync.LocalCraftEnd __state)
        {
            __state = CraftSync.Instance?.CaptureLocalCraftEnd(__instance);
        }

        static void Postfix(CraftComponent __instance, CraftSync.LocalCraftEnd __state)
        {
            __state?.Receiver?.NotifyLocalCraftEnd(__instance, __state);
        }

        static Exception Finalizer(Exception __exception, CraftSync.LocalCraftEnd __state)
        {
            // Harmony runs finalizers on success too. A consumed postfix token is
            // inert; native exceptions retain their original propagation.
            if (__exception != null) __state?.Receiver?.AbortLocalCraftEnd(__state);
            return __exception;
        }
    }
}
