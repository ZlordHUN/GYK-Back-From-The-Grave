using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The lookups every hook group of the shadow lane shares. A native method
    /// is found by its owner, name and exact parameter types, and accepted only
    /// with the return type and the parameter names the hooks bind to, because
    /// Harmony binds a prefix's parameters by name and a renamed native
    /// parameter would fail the whole patch pass. The node shapes of every
    /// group are built from the same few helpers.
    /// </summary>
    internal static class PresentationShadowScopeNative
    {
        private const BindingFlags Members =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        internal static MethodInfo Find(Type owner, string name, params Type[] parameters)
        {
            return owner == null ? null : owner.GetMethod(name, Members, null, parameters, null);
        }

        internal static bool Shaped(MethodInfo method, bool isStatic, Type returnType, params string[] parameterNames)
        {
            if (method == null || method.IsStatic != isStatic || method.ReturnType != returnType)
                return false;

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length < parameterNames.Length)
                return false;

            for (int index = 0; index < parameterNames.Length; index++)
            {
                if (parameters[index].Name != parameterNames[index])
                    return false;
            }

            return true;
        }

        /// <summary>
        /// A generic method over one type, or null when the definition or the
        /// type is missing or the type does not fit the definition, so a game
        /// build that changed it refuses only the node that needs it.
        /// </summary>
        internal static MethodInfo Close(MethodInfo definition, Type argument)
        {
            if (definition == null || argument == null || !definition.IsGenericMethodDefinition)
                return null;

            try
            {
                return definition.MakeGenericMethod(argument);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        internal static PresentationHandlerCapturedField Port(string name, Type type)
        {
            return new PresentationHandlerCapturedField(name, type);
        }

        internal static PresentationHandlerShape Closure(
            PresentationScopedNode node,
            Type nodeType,
            PresentationHandlerCapturedField[] fields,
            MethodBase[] requiredCalls,
            PresentationHandlerNestedCall[] nestedCalls,
            string watchedInput = null)
        {
            return new PresentationHandlerShape(
                node, nodeType, typeof(Flow), null, fields, requiredCalls, nestedCalls, watchedInput);
        }
    }

    /// <summary>
    /// The end of a watched node's own work, for every group: a node is done
    /// once it calls an output, and everything after belongs to the nodes
    /// downstream, so every output call clears the handler scope and hands what
    /// the node did to the glue. The prefix runs for every flow call in the
    /// game, so the common case is one thread-static read behind the same try
    /// block as every hook of the lane. It is installed with the node hooks
    /// only, because a scope that nothing ends would cover everything
    /// downstream of the node. A screen-filter node is reported here, after
    /// its native calls ran and before the nodes downstream run.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowScopeEndPatch
    {
        internal static bool ShouldPatch(Type flowOutputType, Type flowType)
        {
            if (flowOutputType == null || flowType == null)
                return false;

            MethodInfo call = PresentationShadowScopeNative.Find(flowOutputType, "Call", flowType);
            return call != null && !call.IsStatic && call.DeclaringType == flowOutputType &&
                   call.ReturnType == typeof(void);
        }

        private static bool Prepare() => ShouldPatch(typeof(FlowOutput), typeof(Flow));

        [HarmonyPatch(typeof(FlowOutput), nameof(FlowOutput.Call), new[] { typeof(Flow) })]
        [HarmonyPrefix]
        private static void CallPrefix()
        {
            try
            {
                PresentationScopeEnd ended = PresentationHandlerScope.End();
                if (ended.Node != PresentationScopedNode.None)
                    CutsceneSyncPatches.CompletePresentationShadowScope(ended);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("handler scope", ex);
            }
        }
    }

    /// <summary>
    /// Arms the handler scope while a watched node's handler runs its own
    /// work, for every group. Most handlers are <c>RegisterPorts</c> closures
    /// that the compiler put in a generated nested type, so each is resolved
    /// and checked at patch time (exactly one closure takes the flow, it
    /// captures exactly the expected ports, and its IL calls the native methods
    /// the node is known for and the output): a node that no longer matches is
    /// skipped with one log line and the others are still patched. The prefix
    /// arms the scope with the node's identity and saves what it displaced; the
    /// finalizer, which runs whatever the handler did, puts that back.
    ///
    /// A node that decides what it does by reading an input is armed with the
    /// port object its closure holds, so the hook on the read can tell the
    /// node's own read from any other. The prefix takes the port from the
    /// closure's field and never reads the port's value, which would evaluate
    /// the graph again: every value a hook sends is an argument or the result
    /// of a native call, or the node's own read of its own port, seen as the
    /// node made it. Nothing is applied, and the class is installed only when
    /// the output-call hook is available to end the scope.
    /// </summary>
    [HarmonyPatch]
    internal static class PresentationShadowScopedNodePatches
    {
        private sealed class ResolvedNode
        {
            internal MethodBase Handler;
            internal PresentationScopedNode Node;
            internal FieldInfo WatchedInput;
        }

        // The resolved handlers. A handful of entries, so a scan by method
        // identity costs less than it would take to hash.
        private static readonly List<ResolvedNode> Nodes = new List<ResolvedNode>();

        private static List<MethodBase> handlers;

        /// <summary>
        /// The shape of every watched node as the lane knows it, by group.
        /// The filter nodes are watched by their read of an input, so they are
        /// listed only when the hook on that read can be installed, and the HUD
        /// nodes only when the hooks on the HUD natives can; the audio nodes
        /// and the nodes they share are always listed. A native method that
        /// does not exist leaves a null in the node's requirements, which the
        /// resolver refuses, so only that node is skipped.
        /// </summary>
        internal static PresentationHandlerShape[] Shapes()
        {
            var shapes = new List<PresentationHandlerShape>();
            shapes.AddRange(PresentationShadowAudioNodeShapes.Shapes());
            if (PresentationShadowFilterReadPatch.ShouldPatch(typeof(ValueInput<bool>)))
                shapes.AddRange(PresentationShadowFilterNodeShapes.Shapes());
            if (PresentationShadowHudNativePatches.ShouldPatch(typeof(GUIElements)))
                shapes.AddRange(PresentationShadowHudNodeShapes.Shapes());
            if (PresentationShadowTeleportNativePatches.ShouldPatch(typeof(BaseCharacterComponent)))
                shapes.AddRange(PresentationShadowTeleportNodeShapes.Shapes());
            return shapes.ToArray();
        }

        /// <summary>
        /// Resolves every node once. A node that does not match is logged
        /// once and left out, and the others are returned.
        /// </summary>
        private static List<MethodBase> ResolveNodes()
        {
            var resolved = new List<MethodBase>();
            Nodes.Clear();
            try
            {
                foreach (PresentationHandlerShape shape in Shapes())
                {
                    MethodInfo handler;
                    FieldInfo watched;
                    string refusal;
                    if (PresentationHandlerResolver.TryResolve(shape, out handler, out watched, out refusal))
                    {
                        resolved.Add(handler);
                        Nodes.Add(new ResolvedNode { Handler = handler, Node = shape.Node, WatchedInput = watched });
                    }
                    else
                    {
                        CoopMod.Logger.LogWarning(
                            "[PresentationShadow] The node " + shape.NodeType.Name +
                            " is not hooked, so what it shows or plays is not sent: " + refusal);
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PresentationShadow] The watched nodes were not resolved: " + ex.Message);
            }

            return resolved;
        }

        private static bool Prepare()
        {
            if (!PresentationShadowScopeEndPatch.ShouldPatch(typeof(FlowOutput), typeof(Flow)))
                return false;

            handlers = ResolveNodes();
            return handlers.Count > 0;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            return handlers == null ? new MethodBase[0] : handlers.ToArray();
        }

        [HarmonyPrefix]
        private static void ArmPrefix(
            MethodBase __originalMethod, object __instance, out PresentationHandlerScope.Mark __state)
        {
            __state = default(PresentationHandlerScope.Mark);
            try
            {
                if (!CutsceneSyncPatches.HasOpenPresentationShadow)
                    return;

                for (int index = 0; index < Nodes.Count; index++)
                {
                    ResolvedNode node = Nodes[index];
                    if (PresentationHandlerResolver.SameMethod(node.Handler, __originalMethod))
                    {
                        FieldInfo input = node.WatchedInput;
                        __state = PresentationHandlerScope.Arm(
                            node.Node, input == null ? null : input.GetValue(__instance));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("handler node", ex);
            }
        }

        [HarmonyFinalizer]
        private static void ArmFinalizer(PresentationHandlerScope.Mark __state)
        {
            try
            {
                PresentationHandlerScope.PutBack(__state);
            }
            catch (Exception ex)
            {
                CutsceneSyncPatches.ReportPresentationShadowFault("handler node", ex);
            }
        }
    }
}
