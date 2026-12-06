using System;
using System.Threading;
using FlowCanvas;
using FlowCanvas.Nodes;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A registered ordinary scripted entry, not host authority or a player-to-floor
    // occupancy record. Entry independently pins its world/session/local actor.
    internal sealed class DungeonLoadSource
    {
        private readonly Registration registration;
        private readonly Graph graph;
        private readonly object graphLifetime;
        private readonly FlowScriptController controller;
        private readonly Transform source, sourceParent, ownerTransform;
        private readonly FlowInput input;
        private readonly Flow flow;
        private readonly int thread = Thread.CurrentThread.ManagedThreadId;
        private volatile bool expired;
        private bool levelRead, levelReady, continued;
        internal TextureDrawer OwnerFloor { get; }

        internal sealed class ExpiredSourceException : InvalidOperationException { }

        internal static FlowHandler Bind(FlowHandler handler, Flow_LoadDungeon node)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            var registration = new Registration(handler, node);
            return registration.Handler;
        }

        internal sealed class Registration
        {
            internal readonly Flow_LoadDungeon Node;
            internal readonly ValueInput<int> Level;
            internal readonly FlowOutput Out;
            internal readonly FlowHandler Handler;
            private readonly FlowHandler native;

            internal Registration(FlowHandler handler, Flow_LoadDungeon node)
            {
                native = handler; Node = node;
                // Native registration creates the level and Out before its
                // In delegate. Preserve those exact registered port identities.
                Level = node?.GetInputPort("Dunge level") as ValueInput<int>;
                Out = node?.GetOutputPort("Out") as FlowOutput;
                Handler = flow =>
                {
                    if (DungeonPickerTransition.RunLoad(this, flow)) InvokeNative(flow);
                };
            }

            internal void InvokeNative(Flow flow) => native(flow);

            internal bool TryCapture(Flow flow, out DungeonLoadSource source)
            {
                source = null;
                try
                {
                    FlowInput input = Node?.GetInputPort("In") as FlowInput;
                    if (!IsCurrent(input)) return false;
                    var candidate = new DungeonLoadSource(this, input, flow);
                    if (!candidate.IsCurrent()) return false;
                    source = candidate;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsCurrent(FlowInput input) => Node != null && input != null && Level != null && Out != null &&
                ReferenceEquals(input.parent, Node) && ReferenceEquals(Level.parent, Node) && ReferenceEquals(Out.parent, Node) &&
                ReferenceEquals(input.pointer, Handler) && ReferenceEquals(Node.GetInputPort("In"), input) &&
                ReferenceEquals(Node.GetInputPort("Dunge level"), Level) && ReferenceEquals(Node.GetOutputPort("Out"), Out);
        }

        private DungeonLoadSource(Registration registration, FlowInput input, Flow flow)
        {
            this.registration = registration; this.input = input; this.flow = flow;
            graph = registration.Node.graph;
            graphLifetime = DungeonScriptedEntrySource.CaptureGraphLifetime(graph);
            controller = registration.Node.graphAgent as FlowScriptController;
            source = controller == null ? null : controller.transform;
            sourceParent = source == null ? null : source.parent;
            OwnerFloor = controller == null ? null : controller.GetComponentInParent<TextureDrawer>();
            ownerTransform = OwnerFloor == null ? null : OwnerFloor.transform;
        }

        internal bool IsCurrent()
        {
            if (expired) return false;
            if (thread != Thread.CurrentThread.ManagedThreadId)
            {
                expired = true;
                return false;
            }
            bool valid = graph != null && controller != null && source != null &&
                (ReferenceEquals(sourceParent, null) || sourceParent != null) &&
                (ReferenceEquals(OwnerFloor, null) || (OwnerFloor != null && ownerTransform != null)) &&
                DungeonScriptedEntrySource.IsGraphLifetimeCurrent(graph, graphLifetime) &&
                registration.IsCurrent(input) && controller.enabled && controller.gameObject.activeInHierarchy &&
                ReferenceEquals(registration.Node.graph, graph) && ReferenceEquals(registration.Node.graphAgent, controller) &&
                ReferenceEquals(controller.graph, graph) && ReferenceEquals(graph.agent, controller) &&
                ReferenceEquals(controller.transform, source) && graph.isRunning && !graph.isPaused &&
                ReferenceEquals(source.parent, sourceParent) &&
                (ReferenceEquals(OwnerFloor, null) || ReferenceEquals(OwnerFloor.transform, ownerTransform)) &&
                ReferenceEquals(controller.GetComponentInParent<TextureDrawer>(), OwnerFloor);
            if (!valid) expired = true;
            return valid;
        }

        internal int ReadLevel()
        {
            if (levelRead || !IsCurrent())
            {
                expired = true;
                throw new ExpiredSourceException();
            }
            // Freeze one requested level before any native delay; callback-backed
            // inputs cannot change the request midway through this invocation.
            levelRead = true;
            try
            {
                int level = registration.Level.value;
                if (!IsCurrent()) throw new ExpiredSourceException();
                levelReady = true;
                return level;
            }
            catch { expired = true; throw; }
        }

        internal void Continue()
        {
            if (!levelReady || continued || !IsCurrent())
            {
                expired = true;
                throw new ExpiredSourceException();
            }
            continued = true;
            // Out may end or pause its graph. No graph work follows this handoff.
            try { registration.Out.Call(flow); }
            catch { expired = true; throw; }
        }
    }
}
