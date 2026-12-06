using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hook for the floating money text of the donation box. The
    /// game's bubble call is global, so the hook sends only while the handler
    /// scope is armed by <c>Flow_DonateToBox</c> and the node's own work allows
    /// the bubble call; any other bubble is not seen. Only the white bubble is
    /// carried, which is the one the node shows. The send goes through the
    /// shadow emitter, which withholds a text it cannot carry. Nothing is
    /// applied, and the native bubble is left to run as it does.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowBubblePatches
    {
        private static readonly Type[] ShowImmediatelyArguments =
        {
            typeof(Vector3), typeof(string), typeof(EffectBubblesManager.BubbleColor), typeof(bool),
            typeof(float), typeof(bool)
        };

        private static bool Prepare()
        {
            return typeof(EffectBubblesManager).GetMethod(
                "ShowImmediately", ShowImmediatelyArguments) != null;
        }

        [HarmonyPatch(typeof(EffectBubblesManager), "ShowImmediately", new[]
        {
            typeof(Vector3), typeof(string), typeof(EffectBubblesManager.BubbleColor), typeof(bool),
            typeof(float), typeof(bool)
        })]
        [HarmonyPrefix]
        private static void ShowImmediatelyPrefix(Vector3 position, string text, EffectBubblesManager.BubbleColor color)
        {
            try
            {
                if (color != EffectBubblesManager.BubbleColor.White ||
                    !PresentationHandlerScope.Allows(PresentationScopedCall.ShowBubble))
                {
                    return;
                }

                CutsceneSyncPatches.EmitPresentationShadowBubble(position, text, PresentationBubbleColor.White);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("bubble", ex);
            }
        }
    }
}
