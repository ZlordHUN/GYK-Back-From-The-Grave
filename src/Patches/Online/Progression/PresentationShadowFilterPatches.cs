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
    /// Observe-only hook for the screen-filter nodes: the postfix on the read
    /// of a boolean input. A filter node reads its "Remove filter?" input once,
    /// and then adds its components or removes them, so that one read says
    /// which of the two it does, and the hook learns it without reading the
    /// input a second time, which would evaluate the graph again. The getter is
    /// global, because every boolean port of every graph reads through it, so
    /// the hook hands each read to the handler scope, which keeps it only when
    /// the port is the one the armed filter node holds and does nothing at all
    /// while no node is armed. Nothing is sent from here: the node's first output
    /// call reports the read after the node's native calls ran. Nothing is
    /// applied, and the class is installed only when the getter has the shape the
    /// hook binds to, which is a getter of a generic type instantiated over a
    /// value type, so its code is its own and not shared with another instance.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowFilterReadPatch
    {
        private const BindingFlags Declared =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        /// <summary>The getter of the boolean input's value, or null when the type has none of this shape.</summary>
        internal static MethodInfo ReadMethod(Type valueInputOfBool)
        {
            if (valueInputOfBool == null)
                return null;

            PropertyInfo value = valueInputOfBool.GetProperty("value", Declared, null, typeof(bool), Type.EmptyTypes, null);
            return value == null ? null : value.GetGetMethod(true);
        }

        internal static bool ShouldPatch(Type valueInputOfBool)
        {
            if (valueInputOfBool == null || !valueInputOfBool.IsGenericType ||
                valueInputOfBool.IsGenericTypeDefinition ||
                valueInputOfBool.GetGenericArguments().Length != 1 ||
                valueInputOfBool.GetGenericArguments()[0] != typeof(bool))
            {
                return false;
            }

            MethodInfo read = ReadMethod(valueInputOfBool);
            return read != null && !read.IsStatic && !read.IsVirtual && !read.IsAbstract &&
                   read.ReturnType == typeof(bool) && read.GetParameters().Length == 0 &&
                   read.DeclaringType == valueInputOfBool;
        }

        private static bool Prepare() => ShouldPatch(typeof(ValueInput<bool>));

        private static MethodBase TargetMethod() => ReadMethod(typeof(ValueInput<bool>));

        [HarmonyPostfix]
        private static void ReadPostfix(object __instance, bool __result)
        {
            try
            {
                PresentationHandlerScope.ObserveInput(__instance, __result);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("screen filter read", ex);
            }
        }
    }

    /// <summary>
    /// The shape of each screen-filter node as the lane knows it, for the shared
    /// node hooks (PresentationShadowScopePatches.cs) to resolve. Each handler
    /// is a <c>RegisterPorts</c> closure that captures the "Remove filter?"
    /// port and the output, reads the port, removes its filter's components or
    /// adds them, and calls its output. The resolver checks that the closure
    /// holds exactly those two ports and that its IL calls the read, the removal
    /// and the addition of each component type of the node's filter, and the
    /// output, so a node a game update changed to another effect is not taken
    /// for the filter. The watched port is the one the arming hands the scope.
    /// </summary>
    internal static class PresentationShadowFilterNodeShapes
    {
        internal static PresentationHandlerShape[] Shapes()
        {
            MethodInfo output = PresentationShadowScopeNative.Find(typeof(FlowOutput), "Call", typeof(Flow));
            MethodInfo read = PresentationShadowFilterReadPatch.ReadMethod(typeof(ValueInput<bool>));
            MethodInfo remove = PresentationShadowScopeNative.Find(
                typeof(ExtentionTools), "DestroyComponentIfExists", typeof(GameObject));
            MethodInfo add = PresentationShadowScopeNative.Find(typeof(GameObject), "AddComponent", Type.EmptyTypes);

            PresentationHandlerCapturedField[] ports =
            {
                Port("par_remove", typeof(ValueInput<bool>)),
                Port("flow_out", typeof(FlowOutput))
            };

            return new[]
            {
                Closure(PresentationScopedNode.CameraFilterVcrGlitch, typeof(Flow_CameraFilterVCRGlitch), ports,
                    new MethodBase[]
                    {
                        read,
                        PresentationShadowScopeNative.Close(remove, typeof(CameraFilterPack_FX_Glitch1)),
                        PresentationShadowScopeNative.Close(remove, typeof(CameraFilterPack_TV_Vcr)),
                        PresentationShadowScopeNative.Close(add, typeof(CameraFilterPack_FX_Glitch1)),
                        PresentationShadowScopeNative.Close(add, typeof(CameraFilterPack_TV_Vcr)),
                        output
                    }),
                Closure(PresentationScopedNode.CameraFilterTvWideScreen, typeof(Flow_CameraFilterTVWideScreen), ports,
                    new MethodBase[]
                    {
                        read,
                        PresentationShadowScopeNative.Close(remove, typeof(CameraFilterPack_TV_WideScreenHV)),
                        PresentationShadowScopeNative.Close(add, typeof(CameraFilterPack_TV_WideScreenHV)),
                        output
                    }),
                Closure(PresentationScopedNode.AddCameraFilterSceneInThePast, typeof(Flow_AddCameraFilterSceneInThePast),
                    ports,
                    new MethodBase[]
                    {
                        read,
                        PresentationShadowScopeNative.Close(remove, typeof(CameraFilterPack_Blur_Tilt_Shift_Hole)),
                        PresentationShadowScopeNative.Close(remove, typeof(CameraFilterPack_TV_WideScreenCircle)),
                        PresentationShadowScopeNative.Close(add, typeof(CameraFilterPack_Blur_Tilt_Shift_Hole)),
                        PresentationShadowScopeNative.Close(add, typeof(CameraFilterPack_TV_WideScreenCircle)),
                        output
                    })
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
            MethodBase[] requiredCalls)
        {
            return PresentationShadowScopeNative.Closure(node, nodeType, fields, requiredCalls, null, "par_remove");
        }
    }
}
