using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hook for the perspective text. <c>Flow_PerspectiveTextGUI</c>
    /// finds the window and asks it to slide its text, and no other code makes
    /// that call, so an open presentation is the only scope the hook needs. The
    /// window's type is internal to the game assembly, so its method is
    /// resolved by reflection, and a game build without it installs nothing.
    /// The postfix reports only that the sequence started: the text is the
    /// prefab's own label, which each machine localises, and the slide speed is
    /// the prefab's, quartered in a Japanese, Chinese or Korean game, so
    /// neither is sent. The game has no stop node; the sequence's own end is
    /// sent by the next class.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowPerspectiveTextPatch
    {
        private const string WindowTypeName = "PerspectiveTextGUI";
        private const string SlideMethodName = "OpenSlidingText";

        private const BindingFlags PublicInstance =
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static MethodInfo target;

        internal static bool ShouldPatch(Type windowType)
        {
            if (windowType == null)
                return false;

            MethodInfo slide = windowType.GetMethod(
                SlideMethodName, PublicInstance, null, new[] { typeof(GJCommons.VoidDelegate) }, null);
            return slide != null && slide.ReturnType == typeof(void);
        }

        internal static bool TryResolve(out MethodInfo resolved)
        {
            resolved = null;
            Type windowType = typeof(CameraTools).Assembly.GetType(WindowTypeName, false);
            if (!ShouldPatch(windowType))
                return false;

            resolved = windowType.GetMethod(
                SlideMethodName, PublicInstance, null, new[] { typeof(GJCommons.VoidDelegate) }, null);
            return resolved != null;
        }

        private static bool Prepare()
        {
            target = null;
            return TryResolve(out target);
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            return target == null ? new MethodBase[0] : new MethodBase[] { target };
        }

        [HarmonyPostfix]
        private static void SlidePostfix()
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowPerspectiveText();
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("perspective text", ex);
            }
        }
    }

    /// <summary>
    /// Observe-only hook for the perspective text's own end. When the camera
    /// reaches the end of the text, the window's <c>Update</c> calls its private
    /// <c>PlayCameraFade</c> once, and no other code calls it. That call starts
    /// the closing fade, and its callback later hides the window, restores the
    /// camera, stops the music and runs the node's continuation. The prefix sends
    /// the end before the closing fade starts, as the same kind with the flag
    /// clear, and the emitter sends it only while a text this presentation started
    /// is held. The method is private on an internal type, so it is resolved by
    /// reflection by its exact signature, and a game build without it installs
    /// nothing: the start is still sent, and the text is then held until the
    /// presentation's cleanup or end.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowPerspectiveTextEndPatch
    {
        private const string WindowTypeName = "PerspectiveTextGUI";
        private const string EndMethodName = "PlayCameraFade";

        private const BindingFlags PrivateInstance =
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static MethodInfo target;

        internal static bool ShouldPatch(Type windowType)
        {
            if (windowType == null)
                return false;

            MethodInfo fade = windowType.GetMethod(
                EndMethodName, PrivateInstance, null, new[] { typeof(GJCommons.VoidDelegate) }, null);
            return fade != null && fade.IsPrivate && fade.ReturnType == typeof(void);
        }

        internal static bool TryResolve(out MethodInfo resolved)
        {
            resolved = null;
            Type windowType = typeof(CameraTools).Assembly.GetType(WindowTypeName, false);
            if (!ShouldPatch(windowType))
                return false;

            resolved = windowType.GetMethod(
                EndMethodName, PrivateInstance, null, new[] { typeof(GJCommons.VoidDelegate) }, null);
            return resolved != null;
        }

        private static bool Prepare()
        {
            target = null;
            return TryResolve(out target);
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            return target == null ? new MethodBase[0] : new MethodBase[] { target };
        }

        [HarmonyPrefix]
        private static void EndPrefix()
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowPerspectiveTextEnd();
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("perspective text", ex);
            }
        }
    }

    /// <summary>
    /// Observe-only hooks for the tutorial window. Other code opens the same
    /// window: the pause menu's controls help and tutorial list, the build
    /// desk's first use, and the technology sync, which shows a remote player's
    /// tutorial with no callback. So an open presentation is not scope enough.
    /// <c>Flow_TutorialWindow</c> always hands the window a callback, a closure
    /// nested in the node's class, and no other caller can hand over that
    /// closure, so the open is sent only for a call whose callback the node
    /// created. The close is sent only while a window the open sent is held.
    /// Nothing is applied, and the patches are installed only when the exact
    /// methods and the parameter names the open binds exist.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowTutorialPatches
    {
        // Named by text, not by type: a patch file that names a Flow node class
        // by type is a patch on that node, and these hooks patch no node.
        private const string NodeTypeName = "FlowCanvas.Nodes.Flow_TutorialWindow";

        private const BindingFlags InstanceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.DeclaredOnly;

        internal static bool ShouldPatch(Type tutorialType)
        {
            if (tutorialType == null)
                return false;

            MethodInfo open = tutorialType.GetMethod(
                nameof(TutorialGUI.Open), InstanceFlags, null,
                new[] { typeof(string), typeof(GJCommons.VoidDelegate) }, null);
            MethodInfo hide = tutorialType.GetMethod(
                nameof(TutorialGUI.Hide), InstanceFlags, null, new[] { typeof(bool) }, null);
            bool shaped = open != null && open.ReturnType == typeof(void) &&
                          hide != null && hide.ReturnType == typeof(void);
            if (!shaped)
                return false;

            // Harmony binds a postfix's parameters by name, so a renamed
            // native parameter would fail the whole patch pass; refuse it here.
            ParameterInfo[] openParameters = open.GetParameters();
            return openParameters.Length == 2 &&
                   openParameters[0].Name == "id" &&
                   openParameters[1].Name == "on_closed" &&
                   hide.GetParameters().Length == 1;
        }

        private static bool Prepare() =>
            ShouldPatch(typeof(TutorialGUI)) &&
            typeof(CameraTools).Assembly.GetType(NodeTypeName, false) != null;

        [HarmonyPatch(
            typeof(TutorialGUI),
            nameof(TutorialGUI.Open),
            new[] { typeof(string), typeof(GJCommons.VoidDelegate) })]
        [HarmonyPostfix]
        private static void OpenPostfix(string id, GJCommons.VoidDelegate on_closed)
        {
            try
            {
                // A window this player has seen before opens only for them
                // (user decision 12-04).
                if (CutsceneSyncPatches.HasOpenPresentationShadow &&
                    PresentationNodeScope.IsCreatedBy(on_closed, NodeTypeName) &&
                    TechSync.Instance?.IsLocalTutorialReplay(id) != true)
                {
                    CutsceneSyncPatches.EmitPresentationShadowTutorial(id);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("tutorial", ex);
            }
        }

        // A prefix: the window runs the node's closed callback inside its own
        // hide, and the nodes after the node run there, so the close is sent
        // before them and not after.
        [HarmonyPatch(typeof(TutorialGUI), nameof(TutorialGUI.Hide), new[] { typeof(bool) })]
        [HarmonyPrefix]
        private static void HidePrefix()
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowTutorialHide();
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("tutorial", ex);
            }
        }
    }

    /// <summary>
    /// Observe-only hook for the intro. The game calls its intro from two
    /// places: the world load, on every load, and <c>Flow_ShowIntro</c>, in one
    /// cutscene. The postfix sends only a call whose callback the node created,
    /// which keeps out the load's call, the mod's own wrapped nested call and a
    /// call the load barrier replays, and it runs once for the node's call
    /// whether or not the mod's intro patch skipped the native method. No
    /// presentation is open during the intro of a new game. Nothing is
    /// applied, and the patch is installed only when the exact method and the
    /// parameter names the postfix binds exist.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowIntroPatches
    {
        // Named by text, not by type, as the tutorial hook names its node.
        private const string NodeTypeName = "FlowCanvas.Nodes.Flow_ShowIntro";

        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        internal static bool ShouldPatch(Type introType)
        {
            if (introType == null)
                return false;

            MethodInfo show = introType.GetMethod(
                nameof(Intro.ShowIntro), StaticFlags, null,
                new[] { typeof(Action), typeof(bool), typeof(bool) }, null);
            if (show == null || show.ReturnType != typeof(void))
                return false;

            ParameterInfo[] parameters = show.GetParameters();
            return parameters.Length == 3 &&
                   parameters[0].Name == "on_finished" &&
                   parameters[1].Name == "no_words" &&
                   parameters[2].Name == "stop_all_playlist";
        }

        private static bool Prepare() =>
            ShouldPatch(typeof(Intro)) &&
            typeof(CameraTools).Assembly.GetType(NodeTypeName, false) != null;

        [HarmonyPatch(
            typeof(Intro),
            nameof(Intro.ShowIntro),
            new[] { typeof(Action), typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        private static void ShowIntroPostfix(Action on_finished, bool no_words)
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow &&
                    PresentationNodeScope.IsCreatedBy(on_finished, NodeTypeName))
                {
                    CutsceneSyncPatches.EmitPresentationShadowIntroPlay(no_words);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("intro", ex);
            }
        }
    }
}
