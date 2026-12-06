using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for the two shadow presentation kinds no cutscene
    /// patch sees: the native fade and the subtitle line. Each prefix returns
    /// nothing, so the game's method always runs, catches everything, and does
    /// work only while a shadow presentation is open. Prepare installs the
    /// class only when both exact targets, with the parameter names the
    /// prefixes bind to, and the field the fade hook reads exist, so a game
    /// build without them leaves the patch pass and every other feature as
    /// they were.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowPatches
    {
        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private const BindingFlags InstanceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private const string PlayingTransitionField = "_playing_transition";

        // The game refuses a fade while another transition plays; the hook
        // reads the same flag so a refused fade sends nothing.
        private static readonly FieldInfo PlayingTransition =
            typeof(CameraTools).GetField(PlayingTransitionField, BindingFlags.Static | BindingFlags.NonPublic);

        internal static bool ShouldPatch(Type cameraToolsType, Type illustrationsType)
        {
            if (cameraToolsType == null || illustrationsType == null)
                return false;

            MethodInfo fade = cameraToolsType.GetMethod(
                nameof(CameraTools.PlayFade),
                StaticFlags,
                null,
                new[] { typeof(bool), typeof(GJCommons.VoidDelegate), typeof(float?), typeof(Color?) },
                null);
            MethodInfo text = illustrationsType.GetMethod(
                nameof(IllustrationsGUI.SetText),
                InstanceFlags,
                null,
                new[] { typeof(string), typeof(float).MakeByRefType() },
                null);
            FieldInfo playing = cameraToolsType.GetField(
                PlayingTransitionField, BindingFlags.Static | BindingFlags.NonPublic);
            bool shaped = fade != null && fade.ReturnType == typeof(void) &&
                          text != null && text.ReturnType == typeof(void) &&
                          playing != null && playing.FieldType == typeof(bool);
            if (!shaped)
                return false;

            // Harmony binds a prefix's parameters by name, so a renamed native
            // parameter would fail the whole patch pass; refuse it here instead.
            ParameterInfo[] fadeParameters = fade.GetParameters();
            ParameterInfo[] textParameters = text.GetParameters();
            return fadeParameters[0].Name == "fade_in" && fadeParameters[2].Name == "time" &&
                   fadeParameters[3].Name == "color" && textParameters[0].Name == "new_text";
        }

        private static bool Prepare() => ShouldPatch(typeof(CameraTools), typeof(IllustrationsGUI));

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.PlayFade),
            new[] { typeof(bool), typeof(GJCommons.VoidDelegate), typeof(float?), typeof(Color?) })]
        [HarmonyPrefix]
        private static void PlayFadePrefix(bool fade_in, float? time, Color? color)
        {
            try
            {
                // A fade this machine applies for a received command emits no frame.
                if (PresentationNativeScreenSink.IsApplyingPresentationCommand)
                    return;

                // Every other fade is this player's own: it takes the screen from an applied presentation.
                PresentationNativeScreenSink.NoteLocalFadeWrite();
                if (!CutsceneSyncPatches.HasOpenPresentationShadow || PlayingTransition == null ||
                    (bool)PlayingTransition.GetValue(null))
                {
                    return;
                }

                CutsceneSyncPatches.EmitPresentationShadowFade(fade_in, time, color);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("fade", ex);
            }
        }

        [HarmonyPatch(
            typeof(IllustrationsGUI),
            nameof(IllustrationsGUI.SetText),
            new[] { typeof(string), typeof(float) },
            new[] { ArgumentType.Normal, ArgumentType.Out })]
        [HarmonyPrefix]
        private static void SetTextPrefix(string new_text)
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowSubtitle(new_text);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("subtitle", ex);
            }
        }
    }
}
