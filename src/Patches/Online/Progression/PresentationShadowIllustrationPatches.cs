using System;
using System.Reflection;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for the illustration slot and its panel. The game's
    /// <c>Open</c> and <c>Hide</c> run only when the caller saw the opposite
    /// state (the vendor and subtitle nodes check first), and both clear the
    /// label and the illustration; the hooks report the panel's state only on
    /// that transition, and for an open, whose label clear no <c>SetText</c>
    /// hook sees, the glue sends the label's hide first. <c>ShowIllustration</c>
    /// reports the illustration the game just showed, including the empty name
    /// the panel's own open and close pass. Nothing is applied, and the patches
    /// are installed only when the exact methods and the public <c>is_open</c>
    /// field exist.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowIllustrationPatches
    {
        private const BindingFlags InstanceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.DeclaredOnly;

        internal static bool ShouldPatch(Type illustrationsType)
        {
            if (illustrationsType == null)
                return false;

            MethodInfo open = illustrationsType.GetMethod(
                "Open", InstanceFlags, null, new[] { typeof(bool) }, null);
            MethodInfo hide = illustrationsType.GetMethod(
                "Hide", InstanceFlags, null, Type.EmptyTypes, null);
            MethodInfo show = illustrationsType.GetMethod(
                "ShowIllustration", InstanceFlags, null, new[] { typeof(string) }, null);
            FieldInfo isOpen = illustrationsType.GetField("is_open", InstanceFlags);
            bool shaped = open != null && open.ReturnType == typeof(void) &&
                          hide != null && hide.ReturnType == typeof(void) &&
                          show != null && show.ReturnType == typeof(void) &&
                          isOpen != null && isOpen.FieldType == typeof(bool);
            if (!shaped)
                return false;

            // Harmony binds the parameter names used below, so a renamed
            // native parameter must leave this patch pass alone.
            ParameterInfo[] openParameters = open.GetParameters();
            ParameterInfo[] showParameters = show.GetParameters();
            return openParameters.Length == 1 &&
                   openParameters[0].Name == "with_dark_back" &&
                   hide.GetParameters().Length == 0 &&
                   showParameters.Length == 1 &&
                   showParameters[0].Name == "illustration_name";
        }

        private static bool Prepare() => ShouldPatch(typeof(IllustrationsGUI));

        [HarmonyPatch(typeof(IllustrationsGUI), "Open", new[] { typeof(bool) })]
        [HarmonyPrefix]
        private static void OpenPrefix(IllustrationsGUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                __state = __instance != null && __instance.is_open;
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("panel", ex);
            }
        }

        [HarmonyPatch(typeof(IllustrationsGUI), "Open", new[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void OpenPostfix(
            IllustrationsGUI __instance, bool with_dark_back, bool __state)
        {
            try
            {
                if (__state || __instance == null || !__instance.is_open ||
                    !CutsceneSyncPatches.HasOpenPresentationShadow)
                    return;

                CutsceneSyncPatches.EmitPresentationShadowIllustrationPanel(
                    true, with_dark_back);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("panel", ex);
            }
        }

        [HarmonyPatch(typeof(IllustrationsGUI), "Hide", new Type[0])]
        [HarmonyPrefix]
        private static void HidePrefix(IllustrationsGUI __instance, out bool __state)
        {
            __state = false;
            try
            {
                __state = __instance != null && __instance.is_open;
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("panel", ex);
            }
        }

        [HarmonyPatch(typeof(IllustrationsGUI), "Hide", new Type[0])]
        [HarmonyPostfix]
        private static void HidePostfix(IllustrationsGUI __instance, bool __state)
        {
            try
            {
                if (!__state || __instance == null || __instance.is_open ||
                    !CutsceneSyncPatches.HasOpenPresentationShadow)
                    return;

                CutsceneSyncPatches.EmitPresentationShadowIllustrationPanel(
                    false, false);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("panel", ex);
            }
        }

        [HarmonyPatch(typeof(IllustrationsGUI), "ShowIllustration", new[] { typeof(string) })]
        [HarmonyPostfix]
        private static void ShowIllustrationPostfix(string illustration_name)
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowIllustration(
                        illustration_name);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault(
                    "illustration", ex);
            }
        }
    }
}
