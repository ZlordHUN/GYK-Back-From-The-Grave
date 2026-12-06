using System;
using FlowCanvas;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound half of the observer replay marks (note FD). A replayed run is marked on the script instance that
    /// the mod starts (GS.RunFlowScript returns it). A node belongs to that replay when its graph's agent, the
    /// FlowScriptController that NodeCanvas sets in Graph.StartGraph, sits on the same object as the marked script. Nested
    /// scripts that a replayed node starts (GS.RunFlowScript, postfix in ObserverReplayFlowPatches) are marked the same way.
    /// Nodes that a replayed node runs on the same synchronous call stack (WorldGameObject.FireEvent, CustomFlowScript.FireEvent)
    /// count as replay-caused too, because <see cref="Frames"/> holds the whole chain.
    /// </summary>
    internal static class ObserverReplayMarks
    {
        private static readonly ObserverReplayRegistry<CustomFlowScript> Registry =
            new ObserverReplayRegistry<CustomFlowScript>();

        // Notes FM (decision 111): scripts the host starts on behalf of a member's craft. Their personal nodes are skipped.
        private static readonly ObserverReplayRegistry<CustomFlowScript> OnBehalfRegistry =
            new ObserverReplayRegistry<CustomFlowScript>();

        private static readonly ObserverReplayFrames<FlowNode> Frames =
            new ObserverReplayFrames<FlowNode>();

        internal static void RegisterReplay(CustomFlowScript script, string source)
        {
            if (script == null)
                return;
            Registry.Register(script);
            CoopMod.Logger.LogInfo($"[ObserverReplay] Marked replay of '{script.script_name}' ({source})");
        }

        /// <summary>A script that a replayed node starts is part of that replay.</summary>
        internal static void InheritFromCurrent(CustomFlowScript child)
        {
            if (child == null)
                return;
            if (ReplayCausedNow())
                RegisterReplay(child, "started by a replayed node");
            if (OnBehalfCausedNow())
                RegisterOnBehalf(child);
        }

        /// <summary>
        /// Marks a script the host started on behalf of a member's craft (notes FM). Its personal nodes are skipped on the
        /// host. Call it before the script's first node can run.
        /// </summary>
        internal static void RegisterOnBehalf(CustomFlowScript script)
        {
            if (script == null)
                return;
            OnBehalfRegistry.Register(script);
        }

        /// <summary>True when a node on the current call chain belongs to an on-behalf run.</summary>
        internal static bool OnBehalfCausedNow()
        {
            return Frames.Any(node => IsInRegistry(OnBehalfRegistry, node));
        }

        /// <summary>Called when a script terminates: its mark ends with it.</summary>
        internal static void EndReplay(CustomFlowScript script)
        {
            Registry.End(script);
            OnBehalfRegistry.End(script);
        }

        /// <summary>The session boundary: every mark and any stale frame are dropped.</summary>
        internal static void ClearForSession()
        {
            Registry.Clear();
            OnBehalfRegistry.Clear();
            Frames.Clear();
        }

        internal static bool IsRegisteredNode(FlowNode node)
        {
            return IsInRegistry(Registry, node);
        }

        private static bool IsInRegistry(ObserverReplayRegistry<CustomFlowScript> registry, FlowNode node)
        {
            Graph graph = node == null ? null : node.graph;
            Component agent = graph == null ? null : graph.agent;
            if (agent == null)
                return false;
            CustomFlowScript script = agent.GetComponent<CustomFlowScript>();
            return script != null && registry.Contains(script);
        }

        /// <summary>True when a node on the current call chain belongs to a marked replay.</summary>
        internal static bool ReplayCausedNow()
        {
            return Frames.Any(IsRegisteredNode);
        }

        internal static bool TopNodeIs(Type nodeType)
        {
            FlowNode top = Frames.Top;
            return top != null && top.GetType() == nodeType;
        }

        internal static string TopNodeName()
        {
            FlowNode top = Frames.Top;
            return top == null ? "none" : top.GetType().Name;
        }

        internal static bool TopNodeNameIs(string nodeName)
        {
            FlowNode top = Frames.Top;
            return top != null && top.GetType().Name == nodeName;
        }

        internal static bool TopNodeIsAny(Type[] nodeTypes)
        {
            FlowNode top = Frames.Top;
            if (top == null || nodeTypes == null)
                return false;
            Type type = top.GetType();
            for (int i = 0; i < nodeTypes.Length; i++)
            {
                if (type == nodeTypes[i])
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Wraps one flow input so its node is on the frame stack while the handler runs. Installed by the AddFlowInput prefix
        /// in ObserverReplayFlowPatches; the handler's arguments and result are unchanged.
        /// </summary>
        internal static FlowHandler WrapHandler(FlowNode node, FlowHandler inner)
        {
            if (node == null || inner == null)
                return inner;
            return f =>
            {
                Frames.Push(node);
                try
                {
                    inner(f);
                }
                finally
                {
                    Frames.Pop(node);
                }
            };
        }
    }
}
