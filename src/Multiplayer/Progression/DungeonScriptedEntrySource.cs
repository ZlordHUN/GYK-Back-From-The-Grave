using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using FlowCanvas;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The graph half of one scripted entry. World, session, local actor and
    // floor continuity are independently owned by DungeonPickerTransition.Entry.
    internal sealed class DungeonScriptedEntrySource
    {
        private static readonly FieldInfo InputField = Field("in", typeof(FlowInput));
        private static readonly FieldInfo OutputField = Field("out", typeof(FlowOutput));
        private static readonly FieldInfo LevelField = Field("level_in", typeof(ValueInput<int>));
        private static readonly ConditionalWeakTable<Graph, GraphLifetime> GraphLifetimes =
            new ConditionalWeakTable<Graph, GraphLifetime>();
        private readonly Flow_CustomTeleportToDungeonLvl node;
        private readonly Graph graph;
        private readonly GraphLifetime lifetime;
        private readonly object lifetimeToken;
        private readonly FlowScriptController controller;
        private readonly Transform source;
        private readonly FlowInput input;
        private readonly FlowOutput output;
        private readonly ValueInput<int> level;
        private readonly Flow flow;
        private readonly int thread = Thread.CurrentThread.ManagedThreadId;
        private volatile bool expired;
        private bool levelRead, levelReady, continued;

        internal sealed class ExpiredSourceException : InvalidOperationException { }

        private sealed class GraphLifetime
        {
            internal object Token = new object();
        }

        private DungeonScriptedEntrySource(Flow_CustomTeleportToDungeonLvl node, Flow flow)
        {
            this.node = node; this.flow = flow;
            graph = node.graph;
            lifetime = GraphLifetimes.GetValue(graph, ignored => new GraphLifetime());
            lifetimeToken = Volatile.Read(ref lifetime.Token);
            controller = node.graphAgent as FlowScriptController;
            source = controller == null ? null : controller.transform;
            input = InputField.GetValue(node) as FlowInput;
            output = OutputField.GetValue(node) as FlowOutput;
            level = LevelField.GetValue(node) as ValueInput<int>;
        }

        internal static void InvalidateGraph(Graph graph)
        {
            // Native stop/restart and pause/unpause reuse the same graph and
            // ports. Observe their boundaries even when no callback polls the
            // stopped state; Time.time is not a unique same-frame generation.
            if (!ReferenceEquals(graph, null) && GraphLifetimes.TryGetValue(graph, out var tracked))
                Interlocked.Exchange(ref tracked.Token, new object());
        }

        internal static object CaptureGraphLifetime(Graph graph)
        {
            if (graph == null) return null;
            var tracked = GraphLifetimes.GetValue(graph, ignored => new GraphLifetime());
            return Volatile.Read(ref tracked.Token);
        }

        internal static bool IsGraphLifetimeCurrent(Graph graph, object token) =>
            graph != null && token != null && GraphLifetimes.TryGetValue(graph, out var tracked) &&
            ReferenceEquals(Volatile.Read(ref tracked.Token), token);

        internal static bool TryCapture(Flow_CustomTeleportToDungeonLvl node, Flow flow,
            out DungeonScriptedEntrySource source)
        {
            source = null;
            if (node == null || InputField == null || OutputField == null || LevelField == null) return false;
            try
            {
                // Capture the exact current registrations before evaluating
                // any callback-backed value or scheduling the native delay.
                var candidate = new DungeonScriptedEntrySource(node, flow);
                if (!candidate.IsCurrent()) return false;
                source = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool IsCurrent()
        {
            if (expired) return false;
            if (thread != Thread.CurrentThread.ManagedThreadId)
            {
                expired = true;
                return false;
            }
            bool valid = node != null && graph != null && controller != null && source != null &&
                ReferenceEquals(Volatile.Read(ref lifetime.Token), lifetimeToken) &&
                controller.enabled && controller.gameObject.activeInHierarchy &&
                ReferenceEquals(node.graph, graph) && ReferenceEquals(node.graphAgent, controller) &&
                ReferenceEquals(controller.graph, graph) && ReferenceEquals(graph.agent, controller) &&
                ReferenceEquals(controller.transform, source) && graph.isRunning && !graph.isPaused &&
                input != null && output != null && level != null &&
                ReferenceEquals(input.parent, node) && ReferenceEquals(output.parent, node) &&
                ReferenceEquals(level.parent, node) &&
                ReferenceEquals(node.GetInputPort("In"), input) &&
                ReferenceEquals(node.GetInputPort("lvl_number"), level) &&
                ReferenceEquals(node.GetOutputPort("Out"), output) &&
                ReferenceEquals(InputField.GetValue(node), input) &&
                ReferenceEquals(OutputField.GetValue(node), output) &&
                ReferenceEquals(LevelField.GetValue(node), level);
            if (!valid) expired = true;
            return valid;
        }

        internal int ReadLevel()
        {
            if (levelRead || !IsCurrent()) throw Expire();
            // Consume before entering upstream graphs: nested or repeated calls
            // cannot evaluate another level under this transition's identity.
            levelRead = true;
            try
            {
                int value = level.value;
                if (!IsCurrent()) throw Expire();
                levelReady = true;
                return value;
            }
            catch { expired = true; throw; }
        }

        internal void Continue()
        {
            if (!levelReady || continued || !IsCurrent()) throw Expire();
            continued = true;
            // Out may legitimately end or pause its own graph. Preserve that
            // native callback and its exception instead of rereading any input.
            try { output.Call(flow); }
            catch { expired = true; throw; }
        }

        private ExpiredSourceException Expire()
        {
            expired = true;
            return new ExpiredSourceException();
        }

        private static FieldInfo Field(string name, Type type)
        {
            var field = typeof(Flow_CustomTeleportToDungeonLvl).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic);
            return field != null && field.FieldType == type ? field : null;
        }
    }
}
