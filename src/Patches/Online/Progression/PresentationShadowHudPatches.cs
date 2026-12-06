using System;
using System.Reflection;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Observe-only hooks for the two native methods that change the HUD: the
    /// switch of the HUD object, which only <c>Flow_HUDEnable</c> calls and
    /// which the mod's intro patch calls too, and the HUD alpha, which the
    /// game's player switch and cinematic switch call. Both are global, and the
    /// player switch is also called by fishing, the vendor window, resurrection,
    /// the time machine and the death sequence, so each hook asks the handler
    /// scope first and does nothing unless a HUD node whose own work includes
    /// the call is running its handler. The calls come after the game ran
    /// them, with the argument the game was given; the emitter combines the
    /// two states into the one flag the command carries and sends only a
    /// change. Nothing is applied, and the class is installed only when every
    /// method and parameter name the hooks bind to exists.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowHudNativePatches
    {
        internal static bool ShouldPatch(Type guiElementsType)
        {
            if (guiElementsType == null)
                return false;

            MethodInfo enable = PresentationShadowScopeNative.Find(guiElementsType, "EnableHUD", typeof(bool));
            MethodInfo alpha = PresentationShadowScopeNative.Find(
                guiElementsType, "ChangeHUDAlpha", typeof(bool), typeof(bool));
            return PresentationShadowScopeNative.Shaped(enable, false, typeof(void), "enable") &&
                   PresentationShadowScopeNative.Shaped(alpha, true, typeof(void), "show", "animated");
        }

        private static bool Prepare() => ShouldPatch(typeof(GUIElements));

        [HarmonyPatch(typeof(GUIElements), "EnableHUD", new[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void EnableHudPostfix(bool enable)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.EnableHud) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowHudObject(enable);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("hud", ex);
            }
        }

        [HarmonyPatch(typeof(GUIElements), "ChangeHUDAlpha", new[] { typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        private static void ChangeHudAlphaPostfix(bool show)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.ChangeHudAlpha) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow)
                {
                    CutsceneSyncPatches.EmitPresentationShadowHudAlpha(show);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("hud", ex);
            }
        }
    }

    /// <summary>
    /// The shape of each HUD node as the lane knows it, for the shared node
    /// hooks (PresentationShadowScopePatches.cs) to resolve. <c>Flow_HUDEnable</c>
    /// switches the HUD object; <c>Flow_AffectCinematic</c> calls the game's
    /// cinematic switch, whose IL must in turn set the HUD alpha, which is the
    /// call the scope observes. <c>Flow_PlayerEnable</c>, the third HUD node,
    /// is armed with its music in the audio shapes.
    /// </summary>
    internal static class PresentationShadowHudNodeShapes
    {
        internal static PresentationHandlerShape[] Shapes()
        {
            MethodInfo output = PresentationShadowScopeNative.Find(typeof(FlowOutput), "Call", typeof(Flow));
            MethodInfo hudObject = PresentationShadowScopeNative.Find(typeof(GUIElements), "EnableHUD", typeof(bool));
            MethodInfo hudAlpha = PresentationShadowScopeNative.Find(
                typeof(GUIElements), "ChangeHUDAlpha", typeof(bool), typeof(bool));
            MethodInfo cinematicSwitch = PresentationShadowScopeNative.Find(typeof(GS), "AffectCinematic", typeof(bool));

            return new[]
            {
                Closure(PresentationScopedNode.HudEnable, typeof(Flow_HUDEnable),
                    new[]
                    {
                        Port("en", typeof(ValueInput<bool>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { hudObject, output }, null),
                Closure(PresentationScopedNode.AffectCinematic, typeof(Flow_AffectCinematic),
                    new[]
                    {
                        Port("par_cinematic", typeof(ValueInput<bool>)),
                        Port("flow_out", typeof(FlowOutput))
                    },
                    new MethodBase[] { cinematicSwitch, output },
                    new[] { new PresentationHandlerNestedCall(cinematicSwitch, hudAlpha) })
            };
        }

        private static PresentationHandlerCapturedField Port(string name, Type type)
        {
            return PresentationShadowScopeNative.Port(name, type);
        }

        private static PresentationHandlerShape Closure(
            PresentationScopedNode node,
            Type nodeType,
            PresentationHandlerCapturedField[] fields,
            MethodBase[] requiredCalls,
            PresentationHandlerNestedCall[] nestedCalls)
        {
            return PresentationShadowScopeNative.Closure(node, nodeType, fields, requiredCalls, nestedCalls);
        }
    }
}
