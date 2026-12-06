using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Captures the worker returned by the exact Flow_SpawnNewWorker node in an attached host script. The node's out_wgo is
    /// assigned from SavedWorkersList.CreateNewWorker's input before its flow output runs; a script's finished callback then
    /// reports that captured Worker after the rest of the graph has applied its final placement.
    /// </summary>
    [HarmonyPatch(typeof(FlowNode))]
    internal static class ZombieWorkerFlowSpawnPatches
    {
        private sealed class SpawnFrame
        {
            internal Flow_SpawnNewWorker Node;
            internal CustomFlowScript Script;
            internal ZombieWorkerFlowCreationTickets.Ticket Ticket;
            internal Worker Worker;
        }

        private static readonly ZombieWorkerFlowCreationTickets Tickets = new ZombieWorkerFlowCreationTickets();
        private static readonly FieldInfo OutputWgoField = AccessTools.Field(typeof(Flow_SpawnNewWorker), "out_wgo");
        [ThreadStatic] private static Stack<SpawnFrame> frames;

        internal static bool Register(CustomFlowScript script, Action<ZombieWorkerCreated> onCreated)
        {
            return Tickets.Register(script, onCreated, out _);
        }

        internal static bool TryFinish(CustomFlowScript script, out Action<ZombieWorkerCreated> onCreated,
            out object worker, out bool ready)
        {
            return Tickets.TryFinish(script, out onCreated, out worker, out ready);
        }

        internal static void EndWithoutDelivery(CustomFlowScript script)
        {
            Tickets.EndWithoutDelivery(script);
        }

        [HarmonyPatch(typeof(FlowNode), nameof(FlowNode.AddFlowInput), new[] { typeof(string), typeof(FlowHandler), typeof(string) })]
        [HarmonyPrefix]
        private static void AddFlowInput_Prefix(FlowNode __instance, ref FlowHandler pointer)
        {
            if (!(__instance is Flow_SpawnNewWorker node) || pointer == null)
                return;

            FlowHandler inner = pointer;
            pointer = flow =>
            {
                CustomFlowScript script = node.graph?.agent == null
                    ? null : node.graph.agent.GetComponent<CustomFlowScript>();
                if (!Tickets.TryBeginNode(script, out ZombieWorkerFlowCreationTickets.Ticket ticket))
                {
                    inner(flow);
                    return;
                }

                Stack<SpawnFrame> stack = frames ?? (frames = new Stack<SpawnFrame>());
                var frame = new SpawnFrame { Node = node, Script = script, Ticket = ticket };
                stack.Push(frame);
                try
                {
                    inner(flow);
                }
                finally
                {
                    if (stack.Count > 0 && ReferenceEquals(stack.Peek(), frame))
                        stack.Pop();
                    else
                        stack.Clear();
                    CaptureNodeOutput(frame);
                    if (Tickets.TryEndNode(ticket, script, out Action<ZombieWorkerCreated> callback, out object worker))
                        Deliver(callback, worker);
                }
            };
        }

        [HarmonyPatch(typeof(SavedWorkersList), nameof(SavedWorkersList.CreateNewWorker))]
        [HarmonyPostfix]
        private static void CreateNewWorker_Postfix(SavedWorkersList __instance, WorldGameObject zombie_wgo, Worker __result)
        {
            Stack<SpawnFrame> stack = frames;
            if (stack == null || stack.Count == 0 || __result == null || zombie_wgo == null ||
                !ReferenceEquals(MainGame.me?.save?.workers, __instance) || !ReferenceEquals(__result.worker_wgo, zombie_wgo))
                return;

            SpawnFrame frame = stack.Peek();
            // Each reviewed creation graph contains one Flow_SpawnNewWorker. The first create in that node's handler
            // is its output; downstream/reentrant nodes have their own top frame and cannot replace this identity.
            if (frame.Worker == null)
                frame.Worker = __result;
        }

        [HarmonyPatch(typeof(CustomFlowScript), nameof(CustomFlowScript.TerminateMe))]
        [HarmonyPostfix]
        private static void TerminateMe_Postfix(CustomFlowScript __instance)
        {
            EndWithoutDelivery(__instance);
        }

        private static void CaptureNodeOutput(SpawnFrame frame)
        {
            if (frame?.Worker == null || frame.Node == null || frame.Ticket == null || OutputWgoField == null)
                return;
            try
            {
                WorldGameObject output = OutputWgoField.GetValue(frame.Node) as WorldGameObject;
                if (output != null && ReferenceEquals(output, frame.Worker.worker_wgo))
                    Tickets.TryCaptureWorker(frame.Ticket, frame.Script, frame.Worker);
            }
            catch (Exception)
            {
                // This is observe-only: a capture failure leaves the native graph and its output untouched.
            }
        }

        internal static void Deliver(Action<ZombieWorkerCreated> callback, object worker)
        {
            if (callback == null || !(worker is Worker createdWorker) ||
                !ZombieWorkerLiveStations.TryDescribeCreatedWorker(createdWorker, out ZombieWorkerCreated created))
                return;
            try { callback(created); }
            catch (Exception) { }
        }
    }
}
