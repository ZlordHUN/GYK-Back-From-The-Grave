using HarmonyLib;
using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Custodies only the audited first map timer emitted synchronously by the
    /// received-load completion callback. Other native and ordinary timers are
    /// passed through unchanged.
    /// </summary>
    [HarmonyPatch(typeof(GJTimer), "AddTimer")]
    public static class ReceivedSaveNativeMapTimerPatches
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        public static void AddTimer_Prefix(float seconds,
            ref GJTimer.VoidDelegate dlgt, out object __state)
        {
            __state = ReceivedSaveNativeReadCoordinator.TryCaptureNativeMapTimer(
                seconds, ref dlgt);
            if (__state == null)
                __state = ReceivedSaveNativeReadCoordinator.TryCaptureNativeStartupTimer(
                    seconds, ref dlgt);
            if (__state == null)
                __state = LocalHostNativeReadCoordinator.TryCaptureNativeMapTimer(
                    seconds, ref dlgt);
        }

        [HarmonyPostfix]
        public static void AddTimer_Postfix(GJTimer __result, object __state)
        {
            ReceivedSaveNativeReadCoordinator.NativeMapTimerScheduled(__result, __state);
            LocalHostNativeReadCoordinator.NativeMapTimerScheduled(__result, __state);
        }

        [HarmonyFinalizer]
        public static Exception AddTimer_Finalizer(Exception __exception, object __state)
        {
            if (__exception != null)
                ReceivedSaveNativeReadCoordinator.NativeMapTimerSchedulingFailed(
                    __exception, __state);
            if (__exception != null)
                LocalHostNativeReadCoordinator.NativeMapTimerSchedulingFailed(
                    __exception, __state);
            return __exception;
        }
    }
}
