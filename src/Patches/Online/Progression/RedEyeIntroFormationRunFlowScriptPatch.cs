using System;
using FlowCanvas;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Captures the already-admitted actor and world before GS creates a
    /// catalogued Red Eye script, then starts presentation only for the exact
    /// CustomFlowScript returned by the native call.
    /// </summary>
    [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript))]
    internal static class RedEyeIntroFormationRunFlowScriptPatch
    {
        private sealed class CapturedStart
        {
            internal OnlineCoopManager Manager;
            internal object Attempt;
            internal string ScriptName;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void RunFlowScript_Prefix(
            string uscript_name,
            out object __state)
        {
            __state = null;
            if (!StoryCatalogRuntime.UsesFormationPolicy(
                    uscript_name,
                    "intro_red_eye_party"))
                return;

            OnlineCoopManager manager = OnlineCoopManager.Instance;
            if (manager == null)
                return;

            manager.TryEnterLoadedWorldRedEyeIntro(uscript_name);
            object attempt =
                manager.TryCaptureRedEyeIntroFormationStart(uscript_name);
            if (attempt == null)
                return;

            __state = new CapturedStart
            {
                Manager = manager,
                Attempt = attempt,
                ScriptName = uscript_name
            };
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        internal static void RunFlowScript_Postfix(
            string uscript_name,
            CustomFlowScript __result,
            object __state)
        {
            if (!(__state is CapturedStart captured))
                return;

            try
            {
                if (__result != null &&
                    string.Equals(uscript_name, captured.ScriptName,
                        StringComparison.Ordinal))
                {
                    captured.Manager.BeginRedEyeIntroFormation(
                        captured.ScriptName,
                        __result,
                        captured.Attempt);
                }
            }
            finally
            {
                captured.Manager.CancelRedEyeIntroFormationStart(
                    captured.Attempt);
            }
        }

        [HarmonyFinalizer]
        [HarmonyPriority(Priority.Last)]
        internal static Exception RunFlowScript_Finalizer(
            object __state,
            Exception __exception)
        {
            if (__state is CapturedStart captured)
                captured.Manager.CancelRedEyeIntroFormationStart(
                    captured.Attempt);
            return __exception;
        }
    }
}
