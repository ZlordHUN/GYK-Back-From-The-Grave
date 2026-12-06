using System.Reflection;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(GJTimer), nameof(GJTimer.AddTimer),
        new[] { typeof(float), typeof(GJTimer.VoidDelegate) })]
    internal static class NativeStartupTimerCallbackPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod, float __0,
            ref GJTimer.VoidDelegate __1) => true;
    }
}
