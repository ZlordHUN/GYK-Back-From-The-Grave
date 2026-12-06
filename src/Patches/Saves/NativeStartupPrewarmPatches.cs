using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Binds the native PreWarm queue to the exact typed startup which built
    /// it. GameAwakenerEngine.Update runs on later frames after timer scopes
    /// have ended, so its owner is carried in Harmony state and a private
    /// queue-generation receipt.
    /// </summary>
    [HarmonyPatch(typeof(GameAwakenerEngine), "ScanMap")]
    internal static class NativeStartupScanMapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(out object __state) =>
            NativeStartupPrewarmOwnership.BeforeScanMap(out __state);

        [HarmonyPostfix]
        private static void Postfix(object __state) =>
            NativeStartupPrewarmOwnership.AfterScanMap(__state);

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            object __state)
        {
            if (__exception != null)
                NativeStartupPrewarmOwnership.NativeScanFailed(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameAwakenerEngine), "PreWarm")]
    internal static class NativeStartupPreWarmPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(out object __state) =>
            NativeStartupPrewarmOwnership.BeforePreWarm(out __state);

        [HarmonyPostfix]
        private static void Postfix(object __state) =>
            NativeStartupPrewarmOwnership.AfterPreWarm(__state);

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            object __state)
        {
            if (__exception != null)
                NativeStartupPrewarmOwnership.NativePreWarmFailed(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameAwakenerEngine), "Update")]
    internal static class NativeStartupPrewarmUpdatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GameAwakenerEngine __instance,
            out object __state) =>
            NativeStartupPrewarmOwnership.BeginUpdate(__instance, out __state);

        [HarmonyPostfix]
        private static void Postfix(GameAwakenerEngine __instance,
            object __state) =>
            NativeStartupPrewarmOwnership.EndUpdate(__instance, __state);

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            GameAwakenerEngine __instance, object __state)
        {
            if (__exception != null)
                NativeStartupPrewarmOwnership.NativeUpdateFailed(
                    __instance, __state);
            return __exception;
        }
    }
}
