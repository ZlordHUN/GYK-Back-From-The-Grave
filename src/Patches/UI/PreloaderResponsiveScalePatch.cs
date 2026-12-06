using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Shrinks the startup loading screen (logo, "Loading..." and progress bar) in windows
    /// shorter than 900 pixels, where it otherwise runs off the top of the screen. Uses the
    /// game's own rule for short screens: its GUIs are scaled by height / 900 (ResolutionConfig).
    /// </summary>
    [HarmonyPatch(typeof(Preloader), nameof(Preloader.Awake))]
    public static class PreloaderResponsiveScalePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Preloader __instance)
        {
            if (__instance == null)
                return;

            UIRoot root = __instance.GetComponentInChildren<UIRoot>(true);
            if (root != null && root.GetComponent<PreloaderResponsiveScale>() == null)
                root.gameObject.AddComponent<PreloaderResponsiveScale>();
        }
    }

    internal sealed class PreloaderResponsiveScale : MonoBehaviour
    {
        private const float ReferenceHeight = 900f;

        private readonly Dictionary<Transform, Vector3> nativeScales = new Dictionary<Transform, Vector3>();
        private float appliedScale = -1f;

        private void LateUpdate()
        {
            float scale = Mathf.Min(1f, Screen.height / ReferenceHeight);
            if (Mathf.Approximately(scale, appliedScale) && nativeScales.Count == ContentChildCount())
                return;

            appliedScale = scale;
            foreach (Transform child in transform)
            {
                // The UI camera renders the root; scaling it would not shrink anything.
                if (child.GetComponent<Camera>() != null)
                    continue;

                if (!nativeScales.TryGetValue(child, out Vector3 native))
                {
                    native = child.localScale;
                    nativeScales[child] = native;
                }

                child.localScale = new Vector3(native.x * scale, native.y * scale, native.z);
            }
        }

        private int ContentChildCount()
        {
            int count = 0;
            foreach (Transform child in transform)
            {
                if (child.GetComponent<Camera>() == null)
                    count++;
            }
            return count;
        }
    }
}
