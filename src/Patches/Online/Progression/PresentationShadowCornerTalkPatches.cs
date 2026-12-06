using System;
using System.Reflection;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for a corner line: the text key, the speaker sprite
    /// and the native voice are sent before <c>CornerTalkGUI.Say</c> shows the
    /// line, and the hide is sent after the game starts sliding the speaker
    /// out, only while a corner line is shown: the game's hide runs whatever
    /// the corner shows. Nothing is applied, and the patches are installed only
    /// when the exact methods and parameter names exist.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowCornerTalkPatches
    {
        private const BindingFlags InstanceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.DeclaredOnly;

        internal static bool ShouldPatch(Type cornerTalkType)
        {
            if (cornerTalkType == null)
                return false;

            MethodInfo say = cornerTalkType.GetMethod(
                "Say", InstanceFlags, null,
                new[]
                {
                    typeof(string), typeof(GJCommons.VoidDelegate), typeof(string),
                    typeof(SmartSpeechEngine.VoiceID)
                }, null);
            MethodInfo hide = cornerTalkType.GetMethod(
                "Hide", InstanceFlags, null, new[] { typeof(bool) }, null);
            bool shaped = say != null && say.ReturnType == typeof(void) &&
                          hide != null && hide.ReturnType == typeof(void);
            if (!shaped)
                return false;

            ParameterInfo[] sayParameters = say.GetParameters();
            ParameterInfo[] hideParameters = hide.GetParameters();
            return sayParameters.Length == 4 &&
                   sayParameters[0].Name == "locale" &&
                   sayParameters[1].Name == "on_complete" &&
                   sayParameters[2].Name == "sprite" &&
                   sayParameters[3].Name == "voice" &&
                   hideParameters.Length == 1 &&
                   hideParameters[0].Name == "play_hide_sound";
        }

        private static bool Prepare() => ShouldPatch(typeof(CornerTalkGUI));

        [HarmonyPatch(
            typeof(CornerTalkGUI),
            "Say",
            new[]
            {
                typeof(string), typeof(GJCommons.VoidDelegate), typeof(string),
                typeof(SmartSpeechEngine.VoiceID)
            })]
        [HarmonyPrefix]
        private static void SayPrefix(
            string locale, string sprite, SmartSpeechEngine.VoiceID voice)
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowCornerTalk(
                        (int)voice, sprite, locale);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault(
                    "corner talk", ex);
            }
        }

        [HarmonyPatch(typeof(CornerTalkGUI), "Hide", new[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void HidePostfix()
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowCornerTalkHide();
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault(
                    "corner talk", ex);
            }
        }
    }
}
