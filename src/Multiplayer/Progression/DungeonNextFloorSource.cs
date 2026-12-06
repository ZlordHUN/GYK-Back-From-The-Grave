using System;
using System.Threading;
using FlowCanvas;
using FlowCanvas.Nodes;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A registered floor-door invocation, not host authority or a player-to-floor
    // occupancy record. Entry independently pins its world/session/local actor.
    internal sealed class DungeonNextFloorSource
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
        private bool continued;
        internal TextureDrawer OwnerFloor { get; }

        internal sealed class ExpiredSourceException : InvalidOperationException { }

        internal static FlowHandler Bind(FlowHandler handler, Flow_TryLoadNextDungeonLevel node)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            var registration = new Registration(handler, node);
            return registration.Handler;
        }

        internal sealed class Registration
        {
            internal readonly Flow_TryLoadNextDungeonLevel Node;
            internal readonly FlowOutput Yes, No;
            internal readonly FlowHandler Handler;
            private readonly FlowHandler native;

            internal Registration(FlowHandler handler, Flow_TryLoadNextDungeonLevel node)
            {
                native = handler; Node = node;
                // Native RegisterPorts creates both outputs before constructing
                // its In delegate. The audited patch preserves those stores.
                Yes = node?.GetOutputPort("Yes") as FlowOutput;
                No = node?.GetOutputPort("No") as FlowOutput;
                Handler = flow =>
                {
                    if (DungeonPickerTransition.RunNext(this, flow)) InvokeNative(flow);
                };
            }

            internal void InvokeNative(Flow flow) => native(flow);

            internal bool TryCapture(Flow flow, out DungeonNextFloorSource source)
            {
                source = null;
                try
                {
                    FlowInput input = Node?.GetInputPort("In") as FlowInput;
                    if (!IsCurrent(input)) return false;
                    var candidate = new DungeonNextFloorSource(this, input, flow);
                    if (!candidate.IsCurrent()) return false;
                    source = candidate;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsCurrent(FlowInput input) => Node != null && input != null && Yes != null && No != null &&
                ReferenceEquals(input.parent, Node) && ReferenceEquals(Yes.parent, Node) && ReferenceEquals(No.parent, Node) &&
                ReferenceEquals(input.pointer, Handler) && ReferenceEquals(Node.GetInputPort("In"), input) &&
                ReferenceEquals(Node.GetOutputPort("Yes"), Yes) && ReferenceEquals(Node.GetOutputPort("No"), No);
        }

        private DungeonNextFloorSource(Registration registration, FlowInput input, Flow flow)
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
            bool valid = graph != null && controller != null && source != null && sourceParent != null &&
                OwnerFloor != null && ownerTransform != null &&
                DungeonScriptedEntrySource.IsGraphLifetimeCurrent(graph, graphLifetime) &&
                registration.IsCurrent(input) && controller.enabled && controller.gameObject.activeInHierarchy &&
                ReferenceEquals(registration.Node.graph, graph) && ReferenceEquals(registration.Node.graphAgent, controller) &&
                ReferenceEquals(controller.graph, graph) && ReferenceEquals(graph.agent, controller) &&
                ReferenceEquals(controller.transform, source) && graph.isRunning && !graph.isPaused &&
                ReferenceEquals(source.parent, sourceParent) &&
                ReferenceEquals(OwnerFloor.transform, ownerTransform) &&
                ReferenceEquals(controller.GetComponentInParent<TextureDrawer>(), OwnerFloor);
            if (!valid) expired = true;
            return valid;
        }

        internal void Continue(bool succeeded)
        {
            if (continued || !IsCurrent())
            {
                expired = true;
                throw new ExpiredSourceException();
            }
            continued = true;
            // Yes may end its door-child graph just before native teardown
            // destroys the source at frame end. No graph work follows handoff.
            try { (succeeded ? registration.Yes : registration.No).Call(flow); }
            catch { expired = true; throw; }
        }
    }
}
