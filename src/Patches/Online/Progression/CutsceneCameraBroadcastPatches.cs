using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Progression;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Optional native broadcast hooks for the two supported camera commands.
    /// Isolating their target validation prevents a game-version camera API
    /// change from aborting the global PatchAll pass for unrelated features.
    /// </summary>
    [HarmonyPatch]
    internal static class CutsceneCameraBroadcastPatches
    {
        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        internal static Type CameraToolsTypeOverrideForTest { get; set; }

        internal static bool ShouldPatch(Type cameraToolsType)
        {
            if (cameraToolsType == null)
                return false;

            Type transformType = typeof(Transform);
            Type callbackType = typeof(GJCommons.VoidDelegate);
            return HasExactVoidMethod(
                       cameraToolsType,
                       nameof(CameraTools.CameraFlyTo),
                       transformType,
                       callbackType,
                       typeof(float)) &&
                   HasExactVoidMethod(
                       cameraToolsType,
                       nameof(CameraTools.CameraFlyBack),
                       callbackType,
                       typeof(float));
        }

        private static bool Prepare() => ShouldPatch(
            CameraToolsTypeOverrideForTest ?? typeof(CameraTools));

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.CameraFlyTo),
            new[] { typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(float) })]
        [HarmonyPrefix]
        private static void CameraFlyToPrefix(Transform target, float duration)
        {
            CutsceneSyncPatches.CameraFlyTo_Prefix(target, duration);
        }

        [HarmonyPatch(
            typeof(CameraTools),
            nameof(CameraTools.CameraFlyBack),
            new[] { typeof(GJCommons.VoidDelegate), typeof(float) })]
        [HarmonyPrefix]
        private static void CameraFlyBackPrefix(
            MethodBase __originalMethod,
            float duration)
        {
            if (ObserverCameraLeaseOwner.IsOwnedCameraRestoreBroadcastSuppressed(
                    __originalMethod))
            {
                return;
            }

            CutsceneSyncPatches.CameraFlyBack_Prefix(duration);
        }

        // Used only by the dependency-free portable fixture to invoke the
        // actual prefix body at its controlled native boundary. The net46
        // companion verifies Harmony dispatch against these same methods.
        internal static void DispatchCameraFlyToPrefixForPortableTest(
            Transform target,
            float duration)
        {
            CameraFlyToPrefix(target, duration);
        }

        internal static void DispatchCameraFlyBackPrefixForPortableTest(
            MethodBase originalMethod,
            float duration)
        {
            CameraFlyBackPrefix(originalMethod, duration);
        }

        private static bool HasExactVoidMethod(
            Type type,
            string name,
            params Type[] parameters)
        {
            MethodInfo method = type.GetMethod(
                name,
                StaticFlags,
                null,
                parameters,
                null);
            return method != null && method.ReturnType == typeof(void);
        }
    }
}
