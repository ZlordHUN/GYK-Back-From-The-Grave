using System;
using System.Collections.Generic;
using System.Reflection;
using DLCRefugees;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Tent construction has its own native GDPoint helper, separate from Flow.
    // Observe its resolved SetActive arguments; never repeat its tag lookup,
    // activate the pair ourselves, or replay any construction/sorting effects.
    [HarmonyPatch]
    internal static class RefugeeGDPointStatePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo target = FindTarget(typeof(RefugeesCampEngine));
            if (target != null) yield return target;
        }

        internal static MethodInfo FindTarget(Type engineType)
        {
            try
            {
                MethodInfo method = engineType?.GetMethod("EnableGDPoint",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, new[] { typeof(string) }, null);
                if (method != null && method.IsPrivate && method.ReturnType == typeof(void) &&
                    !method.ContainsGenericParameters) return method;
            }
            catch (Exception) { }
            try
            {
                CoopMod.Logger.LogWarning("[ZoneNavSync] Native refugee EnableGDPoint(string) shape is missing or ambiguous; camp point observation is disabled.");
            }
            catch (Exception) { }
            return null;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            GDPointStateFlowPatch.TranspileSetActive(instructions, "refugee camp EnableGDPoint", nameof(GDPointStateFlowPatch.ObserveRefugeeSetActive));
    }
}
