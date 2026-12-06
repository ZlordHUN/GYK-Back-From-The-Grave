using System;
using System.Reflection;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The shape of the teleport node for the shared node hooks (PresentationShadowScopePatches.cs) to resolve.
    /// <c>Flow_TeleportToWGO</c> calls the character's native teleport with the fade, and that call is what the
    /// scene-teleport hook observes (decisions 87-88). The ports are the node's own closure captures.
    /// </summary>
    internal static class PresentationShadowTeleportNodeShapes
    {
        internal static PresentationHandlerShape[] Shapes()
        {
            MethodInfo output = PresentationShadowScopeNative.Find(typeof(FlowOutput), "Call", typeof(Flow));
            MethodInfo teleport = PresentationShadowScopeNative.Find(
                typeof(BaseCharacterComponent),
                "TeleportWithFade",
                typeof(WorldGameObject),
                typeof(GJCommons.VoidDelegate),
                typeof(GJCommons.VoidDelegate));

            return new[]
            {
                PresentationShadowScopeNative.Closure(
                    PresentationScopedNode.TeleportWithFade,
                    typeof(Flow_TeleportToWGO),
                    new[]
                    {
                        PresentationShadowScopeNative.Port("in_who", typeof(ValueInput<WorldGameObject>)),
                        PresentationShadowScopeNative.Port("in_destination", typeof(ValueInput<string>)),
                        PresentationShadowScopeNative.Port("flow_out", typeof(FlowOutput)),
                        PresentationShadowScopeNative.Port("flow_middle", typeof(FlowOutput)),
                        PresentationShadowScopeNative.Port("flow_finished", typeof(FlowOutput))
                    },
                    new MethodBase[] { teleport, output },
                    null)
            };
        }
    }

    /// <summary>
    /// Observe-only hooks on the character's native teleport by world object. The prefix reads the character's
    /// position before the game moves it; the postfix runs after the call, inside the teleport node's own work, and
    /// emits only when that node is running (the handler scope) and the teleported character is the runner's own
    /// player inside an open shadow presentation. Nothing is skipped or changed.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowTeleportNativePatches
    {
        internal static bool ShouldPatch(Type characterType)
        {
            MethodInfo teleport = PresentationShadowScopeNative.Find(
                characterType,
                "TeleportWithFade",
                typeof(WorldGameObject),
                typeof(GJCommons.VoidDelegate),
                typeof(GJCommons.VoidDelegate));
            return PresentationShadowScopeNative.Shaped(teleport, false, typeof(void), "wgo", "middle_delegate", "finished_delegate");
        }

        private static bool Prepare() => ShouldPatch(typeof(BaseCharacterComponent));

        [HarmonyPatch(typeof(BaseCharacterComponent), "TeleportWithFade",
            new[] { typeof(WorldGameObject), typeof(GJCommons.VoidDelegate), typeof(GJCommons.VoidDelegate) })]
        [HarmonyPrefix]
        private static void TeleportPrefix(BaseCharacterComponent __instance, out Vector3 __state)
        {
            __state = Vector3.zero;
            try
            {
                if (__instance != null && __instance.wgo != null && __instance.wgo.transform != null)
                    __state = __instance.wgo.transform.position;
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("teleport", ex);
            }
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), "TeleportWithFade",
            new[] { typeof(WorldGameObject), typeof(GJCommons.VoidDelegate), typeof(GJCommons.VoidDelegate) })]
        [HarmonyPostfix]
        private static void TeleportPostfix(BaseCharacterComponent __instance, WorldGameObject wgo, Vector3 __state)
        {
            try
            {
                if (PresentationHandlerScope.Allows(PresentationScopedCall.TeleportWithFade) &&
                    CutsceneSyncPatches.HasOpenPresentationShadow && wgo != null)
                {
                    CutsceneSyncPatches.EmitSceneTeleport(__instance.wgo, __state, wgo.grid_pos);
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("teleport", ex);
            }
        }
    }
}
