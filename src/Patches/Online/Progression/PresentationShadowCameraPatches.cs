using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for the two camera effects of the shadow lane that no
    /// cutscene patch sees: the cinematic flight and the timed cinematic. Each
    /// prefix returns nothing, catches everything and sends only while a shadow
    /// presentation is open. The flight binds the exact native method; the
    /// cinematic binds the world-object overload and only the node's own ease
    /// time, because the movement follow passes another. Nothing is applied, and
    /// the class is installed only when both signatures and the parameter names
    /// the prefixes bind to exist.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowCameraPatches
    {
        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        internal static bool ShouldPatch(Type cameraToolsType)
        {
            if (cameraToolsType == null)
                return false;

            MethodInfo fly = cameraToolsType.GetMethod(
                nameof(CameraTools.CameraCinematicFly),
                StaticFlags,
                null,
                new[] { typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(float) },
                null);
            MethodInfo cinematics = cameraToolsType.GetMethod(
                nameof(CameraTools.PlayCinematics),
                StaticFlags,
                null,
                new[]
                {
                    typeof(WorldGameObject), typeof(float), typeof(float),
                    typeof(GJCommons.VoidDelegate)
                },
                null);
            bool shaped = fly != null && fly.ReturnType == typeof(void) &&
                          cinematics != null && cinematics.ReturnType == typeof(void);
            if (!shaped)
                return false;

            // Harmony binds a prefix's parameters by name, so a renamed native
            // parameter would fail the whole patch pass; refuse it here instead.
            ParameterInfo[] flyParameters = fly.GetParameters();
            ParameterInfo[] cinematicsParameters = cinematics.GetParameters();
            return flyParameters.Length == 3 &&
                   flyParameters[0].Name == "transform" &&
                   flyParameters[2].Name == "duration" &&
                   cinematicsParameters.Length == 4 &&
                   cinematicsParameters[0].Name == "obj" &&
                   cinematicsParameters[1].Name == "ease_in_duration" &&
                   cinematicsParameters[2].Name == "hold_duration";
        }

        private static bool Prepare() => ShouldPatch(typeof(CameraTools));

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.CameraCinematicFly),
            new[] { typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(float) })]
        [HarmonyPrefix]
        private static void CameraCinematicFlyPrefix(Transform transform, float duration)
        {
            try
            {
                if (CutsceneSyncPatches.HasOpenPresentationShadow)
                    CutsceneSyncPatches.EmitPresentationShadowCameraCinematicFly(transform, duration);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("cinematic camera", ex);
            }
        }

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.PlayCinematics),
            new[]
            {
                typeof(WorldGameObject), typeof(float), typeof(float),
                typeof(GJCommons.VoidDelegate)
            })]
        [HarmonyPrefix]
        private static void PlayCinematicsPrefix(
            WorldGameObject obj, float ease_in_duration, float hold_duration)
        {
            try
            {
                // MovementComponent's follow passes 0.5 s and holds for 100 s or
                // forever; only Flow_CameraCinematics eases in 1 s, and it is
                // the timed cinematic this lane sends. A cinematic the game
                // refuses because another plays is not sent.
                if (ease_in_duration != 1f || CameraTools.cinematics.IsPlaying ||
                    !CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    return;
                }

                CutsceneSyncPatches.EmitPresentationShadowCameraCinematics(obj, hold_duration);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("cinematics", ex);
            }
        }
    }

    /// <summary>
    /// Observe-only hook for the shake: <c>Flow_CameraShake</c> loads the preset
    /// asset and asks the camera's shaker to play it. The shaker lives in the
    /// plugin assembly rather than the game assembly, so its type and the
    /// single-preset <c>Shake</c> overload are resolved by reflection; a game
    /// build without them installs nothing and the patch pass is unchanged.
    /// The prefix sends the preset's asset name, which is the name the node
    /// keeps, and never the vibration, which is the initiator's own input.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowCameraShakePatch
    {
        private const string ShakerTypeName = "Com.LuisPedroFonseca.ProCamera2D.ProCamera2DShake";
        private const string PresetTypeName = "Com.LuisPedroFonseca.ProCamera2D.ShakePreset";
        private const string ShakerAssemblyName = "Assembly-CSharp-firstpass";

        private const BindingFlags PublicInstance =
            BindingFlags.Public | BindingFlags.Instance;

        private static MethodInfo target;

        internal static bool ShouldPatch(Type shakerType, Type presetType)
        {
            if (shakerType == null || presetType == null)
                return false;

            MethodInfo shake = shakerType.GetMethod(
                "Shake", PublicInstance, null, new[] { presetType }, null);
            return shake != null && shake.ReturnType == typeof(void);
        }

        internal static bool TryResolve(out MethodInfo resolved)
        {
            resolved = null;
            Type shakerType = FindType(ShakerTypeName);
            Type presetType = FindType(PresetTypeName);
            if (!ShouldPatch(shakerType, presetType))
                return false;

            resolved = shakerType.GetMethod(
                "Shake", PublicInstance, null, new[] { presetType }, null);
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
        private static void ShakePrefix(object[] __args)
        {
            try
            {
                UnityEngine.Object preset = __args != null && __args.Length > 0
                    ? __args[0] as UnityEngine.Object
                    : null;
                if (preset == null || !CutsceneSyncPatches.HasOpenPresentationShadow)
                    return;

                CutsceneSyncPatches.EmitPresentationShadowCameraShake(preset.name);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("camera shake", ex);
            }
        }

        private static Type FindType(string fullName)
        {
            Type type = Type.GetType(fullName + ", " + ShakerAssemblyName, false);
            if (type != null)
                return type;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = assembly.GetType(fullName, false);
                if (type != null)
                    return type;
            }

            return null;
        }
    }
}
