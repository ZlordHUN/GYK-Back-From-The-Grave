using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Story rewards go straight into the triggering player's bag (decision A7). Ten native NPC story nodes drop a
    /// reward on the ground; this patch wraps the one native In callback of Flow_DropItem and, for exactly those ten
    /// pinned nodes (<see cref="StoryRewardNodeDelivery.Rows"/>), puts the node's own item into the local player's bag, or
    /// drops it at the player's feet when the bag cannot take it, and then calls Out once. The native ground copy runs
    /// only when nothing was confirmed or a personal root changes within the same live world. Every other Flow_DropItem
    /// in every graph keeps its native callback untouched, as does offline or solo-host play, a run on behalf of another
    /// character, a replayed run and a node that differs from its pin.
    /// </summary>
    [HarmonyPatch(typeof(Flow_DropItem), "RegisterPorts")]
    internal static class StoryRewardNodeDeliveryPatches
    {
        private static readonly BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;
        private static readonly BindingFlags StaticFields =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly BindingFlags InstanceMethods =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private const string CreateItemTypeName = "FlowCanvas.Nodes.Flow_CreateItem";
        private const string GhostCustomTag = "npc_ghost";
        private const string GerryCustomTag = "talking_skull";
        private const string GerryObjectId = "talking_skull";
        private const string GerryEventName = "tutor_cemetery";
        private const string GhostRelayUid = "8cb373bb-df2a-4ef8-9b48-7849fa905153";

        private static readonly FieldInfo NodePositionField = FindNodePositionField();
        private static readonly FieldInfo NativeWgoControllerField = FindNativeWgoControllerField();
        private static readonly FieldInfo GlobalScriptsField = FindGlobalScriptsField();

        private static readonly HashSet<string> LoggedRefusals = new HashSet<string>(StringComparer.Ordinal);

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            MethodInfo expected = AccessTools.Method(
                typeof(Flow_DropItem), "RegisterPorts", Type.EmptyTypes);
            MethodInfo actual = __originalMethod as MethodInfo;
            if (expected == null || actual == null || !actual.Equals(expected) ||
                actual.DeclaringType != typeof(Flow_DropItem) ||
                !string.Equals(actual.Name, "RegisterPorts", StringComparison.Ordinal) ||
                actual.GetParameters().Length != 0 ||
                actual.ReturnType != typeof(void) || instructions == null)
                throw new InvalidOperationException(
                    "unsupported Flow_DropItem registration target");

            ConstructorInfo handlerConstructor = typeof(FlowHandler).GetConstructor(
                new[] { typeof(object), typeof(IntPtr) });
            MethodInfo addInput = typeof(FlowNode).GetMethod(
                "AddFlowInput", InstanceMethods, null,
                new[] { typeof(string), typeof(FlowHandler), typeof(string) }, null);
            MethodInfo bind = typeof(StoryRewardNodeDeliveryPatches).GetMethod(
                nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic, null,
                new[] { typeof(FlowHandler), typeof(Flow_DropItem) }, null);
            if (handlerConstructor == null || addInput == null || bind == null)
                throw new InvalidOperationException(
                    "Flow_DropItem registration members changed");

            var code = new List<CodeInstruction>();
            var significant = new List<int>();
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction == null)
                    throw new InvalidOperationException(
                        "Flow_DropItem registration contains a null instruction");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                copy.blocks.AddRange(instruction.blocks);
                if (copy.opcode != OpCodes.Nop)
                    significant.Add(code.Count);
                code.Add(copy);
            }

            int handlers = 0;
            int addInputs = 0;
            int insertion = -1;
            for (int index = 0; index < significant.Count; index++)
            {
                CodeInstruction instruction = code[significant[index]];
                if (Equals(instruction.operand, addInput)) addInputs++;
                if (!Equals(instruction.operand, handlerConstructor)) continue;
                handlers++;
                if (instruction.opcode != OpCodes.Newobj || index < 1 ||
                    index + 2 >= significant.Count ||
                    code[significant[index - 1]].opcode != OpCodes.Ldftn ||
                    !Equals(code[significant[index + 1]].operand, string.Empty) ||
                    !Equals(code[significant[index + 2]].operand, addInput))
                    throw new InvalidOperationException(
                        "Flow_DropItem callback binding shape changed");
                insertion = significant[index];
            }
            if (handlers != 1 || addInputs != 1 || insertion < 0)
                throw new InvalidOperationException(
                    "Flow_DropItem must register exactly one native In callback");

            var result = new List<CodeInstruction>(code.Count + 2);
            for (int index = 0; index < code.Count; index++)
            {
                result.Add(code[index]);
                if (index != insertion) continue;
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, bind));
            }
            return result;
        }

        private static FlowHandler Bind(FlowHandler native, Flow_DropItem node)
        {
            if (native == null || node == null)
                return native;
            return flow =>
            {
                // RegisterPorts builds this delegate before the graph agent and the sibling ports are necessarily in place,
                // so the node is read when the callback actually runs. Anything that is not one admitted pinned run keeps
                // the native callback; an exception before the first write does too.
                LiveRun run;
                try { run = LiveRun.TryBegin(node); }
                catch (Exception exception)
                {
                    LogRefusalOnce("read", exception.GetType().Name);
                    run = null;
                }
                if (run == null)
                {
                    native(flow);
                    return;
                }

                run.Flow = flow;
                // Run catches everything the game's callbacks throw, except the continuation, which the native node leaves
                // uncaught too. Nothing here runs the native callback after the first write unless Run says so.
                StoryRewardOutcome outcome = StoryRewardNodeDelivery.Run(
                    run, run.ItemId, run.Amount, run.MayHaveSideEffects);
                if (outcome == StoryRewardOutcome.FellBackToNative)
                    native(flow);
                try { LogOutcome(run, outcome); }
                catch (Exception) { }
            };
        }

        private static void LogOutcome(LiveRun run, StoryRewardOutcome outcome)
        {
            string what = run.ItemId + " x" + run.Amount + " (" + run.GraphName + " node " +
                run.NodeX + "," + run.NodeY + ")";
            switch (outcome)
            {
                case StoryRewardOutcome.Delivered:
                    CoopMod.Logger.LogInfo("[StoryReward] Delivered " + what + " into the local player's bag");
                    break;
                case StoryRewardOutcome.DroppedAtFeet:
                    CoopMod.Logger.LogInfo("[StoryReward] The bag could not take all of " + what +
                        "; the rest was dropped at the local player's feet");
                    break;
                case StoryRewardOutcome.Abandoned:
                    CoopMod.Logger.LogWarning("[StoryReward] Stopped " + what +
                        ": the local actor, session, save or character data changed during the delivery");
                    break;
                case StoryRewardOutcome.AlreadyDelivered:
                    CoopMod.Logger.LogInfo("[StoryReward] Continued " + what +
                        " without another shovel; this character already has its Gerry shovel receipt");
                    break;
                case StoryRewardOutcome.AdoptedExistingItem:
                    CoopMod.Logger.LogInfo("[StoryReward] Continued " + what +
                        " after recording the shovel already held by the local character");
                    break;
                default:
                    CoopMod.Logger.LogWarning("[StoryReward] Delivery of " + what +
                        " was not confirmed; the native ground copy runs");
                    break;
            }
        }

        private static void LogRefusalOnce(string key, string detail)
        {
            string text = key + ":" + detail;
            if (!LoggedRefusals.Add(text)) return;
            try
            {
                CoopMod.Logger.LogWarning("[StoryReward] A pinned reward node was left native (" + text + ")");
            }
            catch (Exception)
            {
            }
        }

        private static bool TryReadNodePosition(FlowNode node, out Vector2 position)
        {
            position = default(Vector2);
            if (node == null || NodePositionField == null)
                return false;
            try
            {
                object value = NodePositionField.GetValue(node);
                if (!(value is Vector2)) return false;
                position = (Vector2)value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static FieldInfo FindNodePositionField()
        {
            for (Type current = typeof(FlowNode); current != null;
                 current = current.BaseType)
            {
                FieldInfo field = current.GetField("_position", InstanceFields);
                if (field != null && field.FieldType == typeof(Vector2))
                    return field;
            }
            return null;
        }

        private static FieldInfo FindGlobalScriptsField()
        {
            for (Type current = typeof(GS); current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField("_globals_scripts", StaticFields);
                if (field != null && field.FieldType == typeof(GameObject)) return field;
            }
            return null;
        }

        private static FieldInfo FindNativeWgoControllerField()
        {
            for (Type current = typeof(WorldGameObject); current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField("_fsc", InstanceFields);
                if (field != null && field.FieldType == typeof(FlowScriptController)) return field;
            }
            return null;
        }

        private static bool IsNativeWgoController(WorldGameObject host, FlowScriptController controller)
        {
            if (host == null || controller == null || NativeWgoControllerField == null) return false;
            try { return ReferenceEquals(NativeWgoControllerField.GetValue(host), controller); }
            catch (Exception) { return false; }
        }

        private static GameObject ReadGlobalScriptsObject()
        {
            try { return GlobalScriptsField?.GetValue(null) as GameObject; }
            catch (Exception) { return null; }
        }

        internal static void ObserveGerryCemeteryEvent(
            WorldGameObject host, string eventId, float delay, FlowScriptController controller)
        {
            GerryCemeteryEventContext.Observe(host, eventId, delay, controller);
        }

        private static class GerryCemeteryEventContext
        {
            private static readonly object Gate = new object();
            private static readonly ConditionalWeakTable<WorldGameObject, GerryCemeteryEventToken> Tokens =
                new ConditionalWeakTable<WorldGameObject, GerryCemeteryEventToken>();

            internal static void Observe(
                WorldGameObject host, string eventId, float delay, FlowScriptController controller)
            {
                if (!IsCurrentGerry(host)) return;
                lock (Gate) Tokens.Remove(host);
                if (!string.Equals(eventId, GerryEventName, StringComparison.Ordinal)) return;

                bool localEvent = Math.Abs(delay) <= 0.00001f && controller != null &&
                    ReferenceEquals(controller.gameObject, host.gameObject) && controller.graph != null &&
                    IsNativeWgoController(host, controller) &&
                    string.Equals(controller.graph.name, "talking_skull", StringComparison.Ordinal) &&
                    ReferenceEquals(controller.graph.agent, controller) && controller.enabled &&
                    controller.gameObject.activeInHierarchy && !ObserverReplayMarks.ReplayCausedNow() &&
                    !ObserverReplayMarks.OnBehalfCausedNow() &&
                    !CutsceneSyncPatches.IsApplyingRemotePresentation &&
                    !SyncBehaviour.GlobalRemoteApplyActive && !HostAuthorityInteractionSync.IsApplyingZeroHpMutation &&
                    NpcInteractionSyncPatches.IsLocalCutsceneNpcActor(host);
                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                        out LivePersonalMutationAuthority authority, out _);
                localEvent = localEvent && resolution == LivePersonalMutationResolution.Authorized &&
                    authority != null && authority.OnlineCoopEnabled;

                var binding = new StoryRewardActorBinding(
                    MainGame.me, OnlineCoopManager.Instance, WorldMap.objs, controller?.graph,
                    authority?.Player, authority?.Save, authority?.Data, authority?.Parameters, authority?.Handle,
                    SteamIdCharacterResolver.SessionGeneration, localEvent,
                    authority != null && authority.OnlineCoopEnabled);
                var token = new GerryCemeteryEventToken(controller, binding, localEvent && WorldMap.objs != null);
                lock (Gate)
                {
                    Tokens.Remove(host);
                    Tokens.Add(host, token);
                }
            }

            internal static GerryCemeteryEventToken Peek(
                WorldGameObject host, FlowScriptController controller)
            {
                if (host == null || controller == null) return null;
                lock (Gate)
                {
                    return Tokens.TryGetValue(host, out GerryCemeteryEventToken token) &&
                        ReferenceEquals(token.Controller, controller) ? token : null;
                }
            }

            internal static bool TryConsume(
                WorldGameObject host, FlowScriptController controller, GerryCemeteryEventToken expected)
            {
                if (host == null || controller == null || expected == null) return false;
                lock (Gate)
                {
                    if (!Tokens.TryGetValue(host, out GerryCemeteryEventToken current)) return false;
                    Tokens.Remove(host);
                    return ReferenceEquals(current, expected) && ReferenceEquals(current.Controller, controller);
                }
            }

            private static bool IsCurrentGerry(WorldGameObject host)
            {
                if (host == null || host.is_removed ||
                    !string.Equals(host.obj_id, GerryObjectId, StringComparison.Ordinal) ||
                    !string.Equals(host.custom_tag, GerryCustomTag, StringComparison.Ordinal) ||
                    !string.Equals(host.obj_def?.attached_script, GerryObjectId, StringComparison.Ordinal))
                    return false;
                try
                {
                    WorldGameObject current = WorldMap.GetWorldGameObjectByCustomTag(GerryCustomTag, false);
                    return current != null && !current.is_removed && ReferenceEquals(current, host);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>One admitted run of one pinned node: the live local player's bag and the node's own Out.</summary>
        private sealed class LiveRun : IStoryRewardBag
        {
            private readonly Flow_DropItem node;
            private readonly Graph graph;
            private readonly FlowScriptController controller;
            private readonly CustomFlowScript flowScript;
            private readonly WorldGameObject host;
            private readonly WorldGameObject targetWgo;
            private readonly FlowOutput output;
            private readonly LivePersonalMutationAuthority authority;
            private readonly StoryRewardNodeRow row;
            private readonly GerryCemeteryEventToken gerryEventToken;
            private Item added;
            private bool continued;

            private LiveRun(
                Flow_DropItem node, Graph graph, FlowScriptController controller, CustomFlowScript flowScript,
                WorldGameObject host, WorldGameObject targetWgo, FlowOutput output,
                LivePersonalMutationAuthority authority, StoryRewardNodeRow row,
                GerryCemeteryEventToken gerryEventToken,
                float nodeX, float nodeY, bool mayHaveSideEffects)
            {
                this.node = node;
                this.graph = graph;
                this.controller = controller;
                this.flowScript = flowScript;
                this.host = host;
                this.targetWgo = targetWgo;
                this.output = output;
                this.authority = authority;
                this.row = row;
                this.gerryEventToken = gerryEventToken;
                NodeX = nodeX;
                NodeY = nodeY;
                MayHaveSideEffects = mayHaveSideEffects;
            }

            internal Flow Flow { get; set; }
            internal string ItemId => row.ItemId;
            internal int Amount => row.Amount;
            internal string GraphName => row.GraphName;
            internal float NodeX { get; }
            internal float NodeY { get; }
            internal bool MayHaveSideEffects { get; }

            /// <summary>
            /// Reads the running node and decides whether this is one admitted pinned run. Null means the native callback
            /// runs. Nothing is written here.
            /// </summary>
            internal static LiveRun TryBegin(Flow_DropItem node)
            {
                Graph graph = node.graph;
                if (graph == null || !TryReadNodePosition(node, out Vector2 position))
                    return null;
                if (!StoryRewardNodeDelivery.IsCandidate(graph.name, position.x, position.y))
                {
                    // Every other drop node runs natively without a read. A pinned position under another graph name
                    // is logged once, so a graph whose runtime name differs from its pin is visible in a live run.
                    if (StoryRewardNodeDelivery.IsPinnedPosition(position.x, position.y))
                        LogRefusalOnce(graph.name + "@" + position.x + "," + position.y,
                            "a pinned position in another graph");
                    return null;
                }

                StoryRewardNodeFacts facts = default(StoryRewardNodeFacts);
                if (!TryReadFacts(node, graph, position, out facts, out FlowScriptController controller,
                        out CustomFlowScript flowScript, out WorldGameObject host,
                        out WorldGameObject targetWgo, out GerryCemeteryEventToken gerryEventToken,
                        out FlowOutput output, out string reason))
                {
                    LogRefusalOnce(graph.name + "@" + position.x + "," + position.y, reason);
                    return null;
                }
                if (!StoryRewardNodeDelivery.TryMatch(facts, out StoryRewardNodeRow row))
                {
                    LogRefusalOnce(graph.name + "@" + position.x + "," + position.y,
                        "the node differs from its pin");
                    return null;
                }

                if (StoryRewardNodeDelivery.IsGerryShovel(row.ItemId, row.ReceiptId) &&
                    !GerryCemeteryEventContext.TryConsume(host, controller, gerryEventToken))
                {
                    LogRefusalOnce(graph.name + "@" + position.x + "," + position.y,
                        "the local tutor_cemetery trigger could not be tied to this resumed graph");
                    return null;
                }

                StoryRewardActor actor = StoryRewardActor.Refused;
                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                        out LivePersonalMutationAuthority authority, out string error);
                if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                    actor = StoryRewardActor.Offline;
                else if (resolution == LivePersonalMutationResolution.Authorized && authority != null)
                    actor = StoryRewardActor.Admitted;
                if (gerryEventToken != null && !gerryEventToken.MatchesCurrentAuthority(authority))
                {
                    LogRefusalOnce(graph.name + "@" + position.x + "," + position.y,
                        "the local keeper or session changed after tutor_cemetery started");
                    return null;
                }
                bool replayCaused = ObserverReplayMarks.ReplayCausedNow();
                bool onBehalfCaused = ObserverReplayMarks.OnBehalfCausedNow();
                bool remotePresentation = CutsceneSyncPatches.IsApplyingRemotePresentation;
                bool graphRunning = graph.isRunning && !graph.isPaused;
                bool onlineCoopEnabled = authority != null && authority.OnlineCoopEnabled;
                if (!StoryRewardNodeDelivery.Admit(actor, replayCaused, onBehalfCaused,
                        remotePresentation, graphRunning, onlineCoopEnabled))
                {
                    // An offline game and a run that is not the local player's own are the ordinary native route.
                    if (actor == StoryRewardActor.Refused || replayCaused || onBehalfCaused ||
                        (actor == StoryRewardActor.Admitted && !onlineCoopEnabled))
                        LogRefusalOnce(graph.name + "@" + position.x + "," + position.y,
                            string.IsNullOrEmpty(error) ? "not the local player's own run" : error);
                    return null;
                }

                WorldGameObject player = authority.Player;
                Item probe = new Item(row.ItemId, row.Amount);
                var run = new LiveRun(node, graph, controller, flowScript, host, targetWgo, output, authority, row,
                    gerryEventToken, position.x, position.y, MayHaveSideEffectsFor(player, probe));
                return run.IsCurrent() && run.IsGraphCurrent() ? run : null;
            }

            private static bool TryReadFacts(
                Flow_DropItem node, Graph graph, Vector2 position, out StoryRewardNodeFacts facts,
                out FlowScriptController controller, out CustomFlowScript flowScript,
                out WorldGameObject host, out WorldGameObject targetWgo,
                out GerryCemeteryEventToken gerryEventToken, out FlowOutput output,
                out string reason)
            {
                facts = default(StoryRewardNodeFacts);
                controller = node.graphAgent as FlowScriptController;
                flowScript = null;
                host = null;
                targetWgo = null;
                gerryEventToken = null;
                output = null;
                reason = "the node's ports or graph host could not be read";
                var target = node.GetInputPort("WGO to drop") as ValueInput<WorldGameObject>;
                var resource = node.GetInputPort("Res_id") as ValueInput<string>;
                var itemPort = node.GetInputPort("Item") as ValueInput<Item>;
                var amountPort = node.GetInputPort("Amount") as ValueInput<int>;
                var directionPort = node.GetInputPort("Direction") as ValueInput<Direction>;
                output = node.GetOutputPort("Out") as FlowOutput;
                if (controller == null || target == null || resource == null || itemPort == null ||
                    amountPort == null || directionPort == null || output == null ||
                    !ReferenceEquals(controller.graph, graph) || !ReferenceEquals(graph.agent, controller))
                    return false;

                host = node.wgo;
                facts.NodeType = node.GetType().FullName;
                facts.GraphName = graph.name;
                facts.X = position.x;
                facts.Y = position.y;
                string attached = host?.obj_def?.attached_script;
                flowScript = controller.GetComponent<CustomFlowScript>();
                facts.HostKind = StoryRewardNodeDelivery.ClassifyHost(attached,
                    host != null && ReferenceEquals(host.gameObject, controller.gameObject),
                    flowScript?.script_name, out facts.HostName);
                if (facts.HostKind == StoryRewardHostKind.None) return false;

                facts.TargetWired = target.isConnected;
                facts.ResourceWired = resource.isConnected;
                facts.ItemWired = itemPort.isConnected;
                facts.AmountWired = amountPort.isConnected;
                facts.DirectionWired = directionPort.isConnected;
                reason = "the node's wiring differs from its pin";
                // A wired Res_id, Amount or Direction is never a pinned node. The one wired target is admitted only
                // after its full native relay/speaker graph has been traced below; no target value is read first.
                if (facts.ResourceWired || facts.AmountWired || facts.DirectionWired)
                    return false;

                if (!TryReadTargetOccurrence(node, graph, position, controller, host, target,
                        flowScript, out facts.TargetKind, out targetWgo, out gerryEventToken))
                    return false;
                facts.TargetIsCurrentOccurrence = targetWgo != null;
                if (!facts.TargetIsCurrentOccurrence) return false;

                if (facts.ItemWired && !TryReadItemSource(node, ref facts))
                    return false;

                // The item Flow_DropItem would drop, computed as its own callback does and without writing the stored Item.
                Item inItem = itemPort.value;
                int amount = amountPort.value;
                if (inItem == null || inItem.IsEmpty())
                {
                    facts.ItemId = resource.value;
                    facts.Amount = amount;
                }
                else
                {
                    facts.ItemId = inItem.id;
                    facts.Amount = amount > 0 ? amount : inItem.value;
                }
                facts.Direction = directionPort.value.ToString();
                reason = string.Empty;
                return true;
            }

            private static bool TryReadTargetOccurrence(
                Flow_DropItem node, Graph graph, Vector2 position, FlowScriptController controller,
                WorldGameObject host, ValueInput<WorldGameObject> target, CustomFlowScript flowScript,
                out StoryRewardTargetKind kind, out WorldGameObject targetWgo,
                out GerryCemeteryEventToken gerryEventToken)
            {
                kind = StoryRewardTargetKind.HostObject;
                targetWgo = null;
                gerryEventToken = null;
                List<BinderConnection> targetConnections = InputConnections(node, "WGO to drop");
                if (target == null || target.isConnected != (targetConnections.Count == 1) ||
                    targetConnections.Count > 1)
                    return false;

                if (!target.isConnected)
                {
                    if (targetConnections.Count != 0 || host == null || host.is_removed ||
                        !ReferenceEquals(host.gameObject, controller.gameObject))
                        return false;

                    // Gerry's reward occurs on the exact attached talking-skull object, and only on the
                    // tutor_cemetery event path that sets the quest's wait flag and opens tutorial tut_1.
                    if (string.Equals(graph.name, "talking_skull", StringComparison.Ordinal) &&
                        position.x == 7140f && position.y == 5760f &&
                        (!string.Equals(host.obj_id, GerryObjectId, StringComparison.Ordinal) ||
                         !string.Equals(host.custom_tag, GerryCustomTag, StringComparison.Ordinal) ||
                         !TryGetCurrentCustomTag(GerryCustomTag, out WorldGameObject currentGerry) ||
                         !ReferenceEquals(host, currentGerry) ||
                         !IsNativeWgoController(host, controller) ||
                         !TryReadGerryCemeteryOccurrence(graph, node)))
                        return false;

                    if (string.Equals(graph.name, "talking_skull", StringComparison.Ordinal) &&
                        position.x == 7140f && position.y == 5760f)
                        gerryEventToken = GerryCemeteryEventContext.Peek(host, controller);

                    targetWgo = host;
                    return true;
                }

                if (!string.Equals(graph.name, "ghost_comes_after_players_sleep", StringComparison.Ordinal) ||
                    position.x != 9855f || position.y != 5445f ||
                    !TryReadGhostSpeakerTarget(graph, node, target, targetConnections[0], flowScript,
                        out targetWgo))
                    return false;

                kind = StoryRewardTargetKind.GhostSpeaker;
                return true;
            }

            private static bool TryGetCurrentCustomTag(string customTag, out WorldGameObject current)
            {
                current = null;
                try
                {
                    current = WorldMap.GetWorldGameObjectByCustomTag(customTag, false);
                    return current != null && !current.is_removed &&
                        string.Equals(current.custom_tag, customTag, StringComparison.Ordinal);
                }
                catch (Exception)
                {
                    current = null;
                    return false;
                }
            }

            private static bool TryReadGhostSpeakerTarget(
                Graph graph, Flow_DropItem drop, ValueInput<WorldGameObject> target,
                BinderConnection dropTargetConnection, CustomFlowScript flowScript,
                out WorldGameObject targetWgo)
            {
                targetWgo = null;
                if (flowScript == null ||
                    !CutsceneSyncPatches.IsNativeFlowSourceLifetimeCurrent(flowScript) ||
                    !IsWgoConnection(dropTargetConnection) ||
                    !string.Equals(dropTargetConnection.targetPortID, "WGO to drop", StringComparison.Ordinal) ||
                    !TryReadNodePosition(dropTargetConnection.sourceNode as FlowNode, out Vector2 relayOutputPosition) ||
                    relayOutputPosition.x != 9885f || relayOutputPosition.y != 5640f ||
                    !IsRelayNode(dropTargetConnection.sourceNode as FlowNode, "RelayValueOutput") ||
                    !string.Equals(dropTargetConnection.sourcePortID, "Value", StringComparison.Ordinal))
                    return false;

                FlowNode relayOutput = dropTargetConnection.sourceNode as FlowNode;
                if (!TryReadStringMember(relayOutput, "_sourceInputUID", out string uid) ||
                    !string.Equals(uid, GhostRelayUid, StringComparison.Ordinal))
                    return false;

                // Other receiver nodes legitimately share this UID. Pin the sole receiver at the drop coordinate,
                // then keep the UID check on this exact connected output instead of requiring graph-wide uniqueness.
                Node[] relayOutputsAtDrop = graph.allNodes.Where(candidate => candidate != null &&
                    IsRelayNode(candidate as FlowNode, "RelayValueOutput") &&
                    TryReadNodePosition(candidate as FlowNode, out Vector2 outputPosition) &&
                    outputPosition.x == 9885f && outputPosition.y == 5640f).ToArray();
                if (relayOutputsAtDrop.Length != 1 || !ReferenceEquals(relayOutputsAtDrop[0], relayOutput))
                    return false;

                Node[] relayInputs = graph.allNodes.Where(candidate => candidate != null &&
                    IsRelayNode(candidate as FlowNode, "RelayValueInput") &&
                    TryReadStringMember(candidate, "_UID", out string inputUid) &&
                    string.Equals(inputUid, uid, StringComparison.Ordinal)).ToArray();
                if (relayInputs.Length != 1 ||
                    !TryReadNodePosition(relayInputs[0] as FlowNode, out Vector2 relayInputPosition) ||
                    relayInputPosition.x != 5490f || relayInputPosition.y != 5835f)
                    return false;

                FlowNode talk = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_Talk", 5460f, 5445f);
                FlowNode finder = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_FindWGO", 5460f, 5685f);
                if (talk == null || finder == null || !HasExactIncomingConnection(
                        drop, "WGO to drop", relayOutput, "Value", requireWgoConnection: true) ||
                    !HasExactIncomingConnection(relayInputs[0] as FlowNode, "Value", talk, "WGO",
                        requireWgoConnection: true) ||
                    !HasExactIncomingConnection(talk, "WGO", finder, "WGO", requireWgoConnection: true))
                    return false;

                ValueInput<string> text = talk.GetInputPort("Text") as ValueInput<string>;
                ValueInput<bool> playerTalk = talk.GetInputPort("Player talk") as ValueInput<bool>;
                ValueInput<string> customTag = finder.GetInputPort("custom_tag") as ValueInput<string>;
                ValueInput<bool> ignoreError = finder.GetInputPort("ignore_error") as ValueInput<bool>;
                if (text == null || playerTalk == null || customTag == null || ignoreError == null ||
                    text.isConnected || playerTalk.isConnected || customTag.isConnected || ignoreError.isConnected ||
                    !HasNoInputConnections(talk, "Text") || !HasNoInputConnections(talk, "Player talk") ||
                    !HasNoInputConnections(finder, "custom_tag") || !HasNoInputConnections(finder, "ignore_error") ||
                    !string.Equals(text.value, "ghost_0", StringComparison.Ordinal) || playerTalk.value ||
                    !string.Equals(customTag.value, GhostCustomTag, StringComparison.Ordinal) || ignoreError.value)
                    return false;

                // The native effective target is read only after the one connected wire is proven to be this exact
                // Flow_Talk -> RelayValueInput/Output route and the Flow_FindWGO selector is its literal npc_ghost tag.
                // WorldMap's non-loading lookup supplies the current instance; no arbitrary port evaluation is used.
                WorldGameObject effectiveTarget;
                WorldGameObject currentGhost;
                try
                {
                    effectiveTarget = target.value;
                    currentGhost = WorldMap.GetWorldGameObjectByCustomTag(GhostCustomTag, false);
                }
                catch (Exception)
                {
                    return false;
                }
                if (effectiveTarget == null || effectiveTarget.is_removed ||
                    !string.Equals(effectiveTarget.custom_tag, GhostCustomTag, StringComparison.Ordinal) ||
                    !ReferenceEquals(effectiveTarget, currentGhost))
                    return false;
                targetWgo = effectiveTarget;
                return true;
            }

            private static bool TryReadGerryCemeteryOccurrence(Graph graph, Flow_DropItem drop)
            {
                FlowNode customEvent = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.CustomEvent", 5250f, 5760f);
                FlowNode playerEnable = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_PlayerEnable", 5670f, 5760f);
                FlowNode waitParam = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_SetPlayerParam", 6000f, 5760f);
                FlowNode talk = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_Talk", 6300f, 5760f);
                FlowNode tutorial = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_TutorialWindow", 6585f, 5760f);
                FlowNode burialParam = FindUniqueFlowNode(graph, "FlowCanvas.Nodes.Flow_SetPlayerParam", 6870f, 5760f);
                if (customEvent == null || playerEnable == null || waitParam == null || talk == null ||
                    tutorial == null || burialParam == null ||
                    !HasExactIncomingFlowEdge(playerEnable, "In", customEvent, "Received") ||
                    !HasExactIncomingFlowEdge(waitParam, "In", playerEnable, "Out") ||
                    !HasExactIncomingFlowEdge(talk, "In", waitParam, "Out") ||
                    !HasExactIncomingFlowEdge(tutorial, "In", talk, "On Finished") ||
                    !HasExactIncomingFlowEdge(burialParam, "In", tutorial, "On Closed") ||
                    !HasExactIncomingFlowEdge(drop, "In", burialParam, "Out"))
                    return false;

                var exactCustomEvent = customEvent as CustomEvent;
                BBParameter<string> eventName = exactCustomEvent?.eventName;
                if (exactCustomEvent == null || exactCustomEvent.GetType() != typeof(CustomEvent) ||
                    eventName == null || eventName.useBlackboard || eventName.isNull ||
                    !string.Equals(eventName.value, GerryEventName, StringComparison.Ordinal))
                    return false;

                ValueInput<bool> enable = playerEnable.GetInputPort("Enable player") as ValueInput<bool>;
                ValueInput<bool> affectCinematic = playerEnable.GetInputPort("Affect cinematic") as ValueInput<bool>;
                ValueInput<string> waitName = waitParam.GetInputPort("Param name") as ValueInput<string>;
                ValueInput<float> waitValue = waitParam.GetInputPort("Value") as ValueInput<float>;
                ValueInput<string> talkText = talk.GetInputPort("Text") as ValueInput<string>;
                ValueInput<bool> talkPlayer = talk.GetInputPort("Player talk") as ValueInput<bool>;
                ValueInput<string> tutorialId = tutorial.GetInputPort("id") as ValueInput<string>;
                ValueInput<string> burialName = burialParam.GetInputPort("Param name") as ValueInput<string>;
                ValueInput<float> burialValue = burialParam.GetInputPort("Value") as ValueInput<float>;
                return enable != null && affectCinematic != null && waitName != null && waitValue != null &&
                    talkText != null && talkPlayer != null && tutorialId != null && burialName != null &&
                    burialValue != null &&
                    HasNoInputConnections(playerEnable, "Enable player") &&
                    HasNoInputConnections(playerEnable, "Affect cinematic") &&
                    HasNoInputConnections(waitParam, "Param name") && HasNoInputConnections(waitParam, "Value") &&
                    HasNoInputConnections(talk, "Text") && HasNoInputConnections(talk, "Player talk") &&
                    HasNoInputConnections(tutorial, "id") &&
                    HasNoInputConnections(burialParam, "Param name") && HasNoInputConnections(burialParam, "Value") &&
                    !enable.isConnected && !affectCinematic.isConnected && !waitName.isConnected &&
                    !waitValue.isConnected && !talkText.isConnected && !talkPlayer.isConnected &&
                    !tutorialId.isConnected && !burialName.isConnected && !burialValue.isConnected &&
                    !enable.value && affectCinematic.value &&
                    string.Equals(waitName.value, "skull_wait_in_cemetery", StringComparison.Ordinal) &&
                    waitValue.value == 0f &&
                    string.Equals(talkText.value, "skull_5_0", StringComparison.Ordinal) && !talkPlayer.value &&
                    string.Equals(tutorialId.value, "tut_1", StringComparison.Ordinal) &&
                    string.Equals(burialName.value, "waiting_for_first_bureal", StringComparison.Ordinal) &&
                    burialValue.value == 1f;
            }

            private static FlowNode FindUniqueFlowNode(Graph graph, string fullTypeName, float x, float y)
            {
                if (graph?.allNodes == null) return null;
                FlowNode match = null;
                foreach (Node candidate in graph.allNodes)
                {
                    FlowNode flow = candidate as FlowNode;
                    if (flow == null || !string.Equals(flow.GetType().FullName, fullTypeName, StringComparison.Ordinal) ||
                        !TryReadNodePosition(flow, out Vector2 position) || position.x != x || position.y != y)
                        continue;
                    if (match != null) return null;
                    match = flow;
                }
                return match;
            }

            private static bool HasNoInputConnections(FlowNode node, string inputPort)
            {
                int count = 0;
                List<Connection> connections = node?.inConnections;
                for (int index = 0; connections != null && index < connections.Count; index++)
                {
                    var binder = connections[index] as BinderConnection;
                    if (binder != null && string.Equals(binder.targetPortID, inputPort, StringComparison.Ordinal))
                        count++;
                }
                return count == 0;
            }

            private static bool HasExactIncomingConnection(
                FlowNode target, string targetPort, FlowNode source, string sourcePort,
                bool requireWgoConnection)
            {
                int count = 0;
                bool matches = false;
                List<Connection> connections = target?.inConnections;
                for (int index = 0; connections != null && index < connections.Count; index++)
                {
                    var binder = connections[index] as BinderConnection;
                    if (binder == null || !string.Equals(binder.targetPortID, targetPort, StringComparison.Ordinal))
                        continue;
                    count++;
                    matches = ReferenceEquals(binder.sourceNode, source) &&
                        string.Equals(binder.sourcePortID, sourcePort, StringComparison.Ordinal) &&
                        (!requireWgoConnection || IsWgoConnection(binder));
                }
                return count == 1 && matches;
            }

            private static bool HasExactIncomingFlowEdge(
                FlowNode target, string targetPort, FlowNode source, string sourcePort)
            {
                int count = 0;
                bool matches = false;
                List<Connection> connections = target?.inConnections;
                for (int index = 0; connections != null && index < connections.Count; index++)
                {
                    var binder = connections[index] as BinderConnection;
                    if (binder == null || binder.GetType() != typeof(BinderConnection) ||
                        !string.Equals(binder.targetPortID, targetPort, StringComparison.Ordinal))
                        continue;
                    count++;
                    matches = ReferenceEquals(binder.sourceNode, source) &&
                        string.Equals(binder.sourcePortID, sourcePort, StringComparison.Ordinal);
                }
                return count == 1 && matches;
            }

            private static List<BinderConnection> InputConnections(FlowNode node, string inputPort)
            {
                var result = new List<BinderConnection>();
                List<Connection> connections = node?.inConnections;
                for (int index = 0; connections != null && index < connections.Count; index++)
                {
                    var binder = connections[index] as BinderConnection;
                    if (binder != null && string.Equals(binder.targetPortID, inputPort, StringComparison.Ordinal))
                        result.Add(binder);
                }
                return result;
            }

            private static bool IsWgoConnection(BinderConnection connection)
            {
                Type type = connection?.GetType();
                return type != null && type.IsGenericType &&
                    type.GetGenericTypeDefinition() == typeof(BinderConnection<>) &&
                    type.GetGenericArguments()[0] == typeof(WorldGameObject);
            }

            private static bool IsRelayNode(FlowNode node, string relayName)
            {
                Type type = node?.GetType();
                return type != null && type.IsGenericType && type.GetGenericArguments().Length == 1 &&
                    type.GetGenericArguments()[0] == typeof(WorldGameObject) &&
                    string.Equals(type.Namespace, "FlowCanvas.Nodes", StringComparison.Ordinal) &&
                    string.Equals(type.Name, relayName + "`1", StringComparison.Ordinal);
            }

            private static bool TryReadStringMember(object instance, string name, out string value)
            {
                value = null;
                return TryReadMember(instance, name, out object raw) && raw is string text &&
                    (value = text) != null;
            }

            private static bool TryReadBooleanMember(object instance, string name, out bool value)
            {
                value = false;
                if (!TryReadMember(instance, name, out object raw) || !(raw is bool flag)) return false;
                value = flag;
                return true;
            }

            private static bool TryReadMember(object instance, string name, out object value)
            {
                value = null;
                if (instance == null || string.IsNullOrEmpty(name)) return false;
                const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly;
                for (Type current = instance.GetType(); current != null; current = current.BaseType)
                {
                    FieldInfo field = current.GetField(name, members);
                    if (field != null)
                    {
                        value = field.GetValue(instance);
                        return true;
                    }
                    PropertyInfo property = current.GetProperty(name, members);
                    if (property != null && property.GetIndexParameters().Length == 0 && property.GetGetMethod(true) != null)
                    {
                        value = property.GetValue(instance, null);
                        return true;
                    }
                }
                return false;
            }

            private static bool TryReadNodePosition(FlowNode node, out Vector2 position)
            {
                position = default(Vector2);
                if (node == null || NodePositionField == null) return false;
                try
                {
                    object value = NodePositionField.GetValue(node);
                    if (!(value is Vector2)) return false;
                    position = (Vector2)value;
                    return true;
                }
                catch (Exception) { return false; }
            }

            private static bool TryReadItemSource(Flow_DropItem node, ref StoryRewardNodeFacts facts)
            {
                BinderConnection source = null;
                int sources = 0;
                List<Connection> incoming = node.inConnections;
                for (int index = 0; incoming != null && index < incoming.Count; index++)
                {
                    var binder = incoming[index] as BinderConnection;
                    if (binder == null || !string.Equals(binder.targetPortID, "Item", StringComparison.Ordinal))
                        continue;
                    sources++;
                    source = binder;
                }
                var sourceNode = source?.sourceNode as FlowNode;
                if (sources != 1 || sourceNode == null) return false;
                // The wired source is the pure Flow_CreateItem function node, wrapped for the flow graph. It is named, not
                // patched: this file replaces no native member of that node.
                Type type = sourceNode.GetType();
                if (!type.IsGenericType || type.GetGenericArguments().Length != 1 ||
                    !string.Equals(type.GetGenericArguments()[0].FullName, CreateItemTypeName, StringComparison.Ordinal))
                    return true;
                var itemId = sourceNode.GetInputPort("item_id") as ValueInput<string>;
                var count = sourceNode.GetInputPort("value") as ValueInput<int>;
                if (itemId == null || count == null || !TryReadNodePosition(sourceNode, out Vector2 where))
                    return false;
                facts.SourceIsCreateItem = true;
                facts.SourceX = where.x;
                facts.SourceY = where.y;
                facts.SourceItemIdWired = itemId.isConnected;
                facts.SourceCountWired = count.isConnected;
                if (facts.SourceItemIdWired || facts.SourceCountWired) return true;
                facts.SourceItemId = itemId.value;
                facts.SourceCount = count.value;
                return true;
            }

            private static bool MayHaveSideEffectsFor(WorldGameObject player, Item item)
            {
                try
                {
                    ItemDefinition definition = item?.definition;
                    if (definition == null || (definition.can_be_used && definition.autouse))
                        return true;
                    List<CustomItemInsertion> insertions = player?.obj_def?.custom_insertions;
                    if (insertions == null) return true;
                    foreach (CustomItemInsertion insertion in insertions)
                        if (insertion != null && string.Equals(insertion.item_id, item.id, StringComparison.Ordinal))
                            return true;
                    return false;
                }
                catch (Exception)
                {
                    return true;
                }
            }

            public bool IsCurrent() => authority.IsStillCurrentPassive() && IsGraphCurrent();

            public bool IsSameWorld() => authority.IsSameWorldPassive() && IsGraphCurrent();

            public bool IsGraphCurrent()
            {
                bool exactControllerOwner = false;
                if (row.HostKind == StoryRewardHostKind.AttachedScript)
                {
                    exactControllerOwner = host != null &&
                        string.Equals(host.obj_def?.attached_script, row.HostName, StringComparison.Ordinal) &&
                        ReferenceEquals(host.gameObject, controller?.gameObject) && flowScript == null;
                }
                else if (row.HostKind == StoryRewardHostKind.FlowScript && flowScript != null)
                {
                    GameObject globalScripts = ReadGlobalScriptsObject();
                    exactControllerOwner = host == null &&
                        string.Equals(flowScript.script_name, row.HostName, StringComparison.Ordinal) &&
                        ReferenceEquals(flowScript.gameObject, controller?.gameObject) && globalScripts != null &&
                        ReferenceEquals(flowScript.transform.parent, globalScripts.transform) &&
                        ReferenceEquals(controller.transform.parent, globalScripts.transform) &&
                        CutsceneSyncPatches.IsNativeFlowSourceLifetimeCurrent(flowScript);
                }

                bool exactTarget = false;
                if (row.TargetKind == StoryRewardTargetKind.GhostSpeaker)
                {
                    exactTarget = targetWgo != null && !targetWgo.is_removed &&
                        string.Equals(targetWgo.custom_tag, GhostCustomTag, StringComparison.Ordinal) &&
                        TryGetCurrentCustomTag(GhostCustomTag, out WorldGameObject currentGhost) &&
                        ReferenceEquals(targetWgo, currentGhost);
                }
                else if (StoryRewardNodeDelivery.IsGerryShovel(row.ItemId, row.ReceiptId))
                {
                    exactTarget = host != null && ReferenceEquals(targetWgo, host) &&
                        string.Equals(host.obj_id, GerryObjectId, StringComparison.Ordinal) &&
                        string.Equals(host.custom_tag, GerryCustomTag, StringComparison.Ordinal) &&
                        IsNativeWgoController(host, controller) &&
                        TryGetCurrentCustomTag(GerryCustomTag, out WorldGameObject currentGerry) &&
                        ReferenceEquals(host, currentGerry) && gerryEventToken != null &&
                        gerryEventToken.MatchesCurrentAuthority(authority);
                }
                else
                {
                    exactTarget = host != null && ReferenceEquals(targetWgo, host);
                }

                return authority != null && authority.IsSameWorldPassive() && exactControllerOwner && exactTarget &&
                    node != null && graph != null && controller != null && output != null &&
                    ReferenceEquals(node.graph, graph) && ReferenceEquals(node.graphAgent, controller) &&
                    ReferenceEquals(controller.graph, graph) && ReferenceEquals(graph.agent, controller) &&
                    controller.enabled && controller.gameObject.activeInHierarchy &&
                    ReferenceEquals(node.GetOutputPort("Out"), output) && (host == null || !host.is_removed) &&
                    graph.isRunning && !graph.isPaused;
            }

            public bool TryCount(string itemId, out int count)
            {
                Item data = authority.Player?.data;
                count = data == null ? -1 : data.GetItemsCount(itemId, true);
                return count >= 0;
            }

            public StoryRewardReceiptDisposition PrepareReceipt(string itemId)
            {
                if (!StoryRewardNodeDelivery.IsGerryShovel(itemId, row.ReceiptId))
                    return StoryRewardReceiptDisposition.Deliver;
                if (!IsCurrent()) return StoryRewardReceiptDisposition.Refused;

                Item data = authority.Player?.data;
                if (data == null) return StoryRewardReceiptDisposition.Refused;
                bool ownsShovel = LedgerGrantApplication.HoldsItem(data, itemId);
                bool hasSharedReceipt = data.GetParam(SharedGerryShovelGrantPolicy.ReceiptId, 0f) >= 0.5f;
                if (!hasSharedReceipt && SharedGerryShovelGrantPolicy.TryGetProofReceipt(
                        SharedGerryShovelGrantPolicy.ReceiptId, () => ownsShovel, out string proofReceipt))
                    hasSharedReceipt = data.GetParam(proofReceipt, 0f) >= 0.5f;
                if (!IsCurrent() || !ReferenceEquals(authority.Player?.data, data))
                    return StoryRewardReceiptDisposition.Refused;

                SharedProgressionRewardReceiptDecision decision = SharedProgressionRewardReceiptPolicy.Decide(
                    hasSharedReceipt, ownsShovel);
                if (decision == SharedProgressionRewardReceiptDecision.AlreadyReceived)
                    return StoryRewardReceiptDisposition.AlreadyDelivered;
                if (decision == SharedProgressionRewardReceiptDecision.AdoptExistingItem)
                    return RecordReceiptAfterPossession(itemId)
                        ? StoryRewardReceiptDisposition.AdoptedExistingItem
                        : StoryRewardReceiptDisposition.Refused;
                return StoryRewardReceiptDisposition.Deliver;
            }

            public bool RecordReceiptAfterPossession(string itemId)
            {
                if (!StoryRewardNodeDelivery.IsGerryShovel(itemId, row.ReceiptId) || !IsCurrent())
                    return !StoryRewardNodeDelivery.IsGerryShovel(itemId, row.ReceiptId);

                Item data = authority.Player?.data;
                if (data == null || !LedgerGrantApplication.HoldsItem(data, itemId) ||
                    !IsCurrent() || !ReferenceEquals(authority.Player?.data, data) ||
                    !authority.TryEnterCallbackScope(
                        out LivePersonalMutationAuthority.CallbackScope scope, out string error))
                    return false;
                using (scope)
                {
                    if (!IsCurrent() || !ReferenceEquals(authority.Player?.data, data) ||
                        !LedgerGrantApplication.HoldsItem(data, itemId))
                        return false;

                    if (data.GetParam(SharedGerryShovelGrantPolicy.ReceiptId, 0f) < 0.5f)
                    {
                        data.SetParam(SharedGerryShovelGrantPolicy.ReceiptId, 1f);
                        PlayerParamSync.Instance?.MarkDirty();
                    }
                    if (!IsCurrent() || !ReferenceEquals(authority.Player?.data, data) ||
                        !LedgerGrantApplication.HoldsItem(data, itemId))
                        return false;

                    if (data.GetParam(row.ReceiptId, 0f) < 0.5f)
                    {
                        data.SetParam(row.ReceiptId, 1f);
                        PlayerParamSync.Instance?.MarkDirty();
                    }
                    return IsCurrent() && ReferenceEquals(authority.Player?.data, data) &&
                        LedgerGrantApplication.HoldsItem(data, itemId);
                }
            }

            public bool Add(string itemId, int amount)
            {
                if (!authority.TryEnterCallbackScope(
                        out LivePersonalMutationAuthority.CallbackScope scope, out string error))
                    throw new InvalidOperationException(error);
                using (scope)
                {
                    Item item = new Item(itemId, amount);
                    added = item;
                    return authority.Player.AddToInventory(item);
                }
            }

            public void Present(string itemId, int amount)
            {
                Item item = added;
                if (item == null) return;
                if (!authority.TryEnterCallbackScope(
                        out LivePersonalMutationAuthority.CallbackScope scope, out string error))
                    return;
                using (scope)
                {
                    // The same two calls the native pickup makes after a full add: the tool equips itself when its slot is
                    // empty (single-slot items only) and the pickup popup shows the item. An item whose durability
                    // drops by itself (the blacksmith's broken_sword) is already broken by the time a native pickup
                    // sees it, so the native equip refuses it; this fresh copy is still whole, so it is not equipped.
                    ItemDefinition definition = item.definition;
                    if (definition != null && definition.item_size == 1 &&
                        !(definition.has_durability && definition.durability_decrease > 0f))
                        authority.Player.TryEquipPickupedDrop(item, true);
                    DropCollectGUI.OnDropCollected(item);
                }
            }

            public bool DropAtFeet(string itemId, int amount)
            {
                if (amount <= 0) return true;
                if (!authority.TryEnterCallbackScope(
                        out LivePersonalMutationAuthority.CallbackScope scope, out string error))
                    return false;
                using (scope)
                {
                    authority.Player.DropItem(new Item(itemId, amount), Direction.None);
                    return true;
                }
            }

            public void Continue()
            {
                if (continued || output == null || !IsGraphCurrent()) return;
                continued = true;
                output.Call(Flow);
            }
        }
    }

    /// <summary>
    /// Carries the exact local Gerry interaction actor across Flow_Talk and the tutorial's latent wait. A later drop may
    /// use the token only for the same script controller, keeper, save, character data, parameter root and session.
    /// </summary>
    internal sealed class GerryCemeteryEventToken
    {
        private readonly StoryRewardActorBinding binding;
        private readonly bool eligible;

        internal GerryCemeteryEventToken(
            FlowScriptController controller, StoryRewardActorBinding binding, bool eligible)
        {
            Controller = controller;
            this.binding = binding;
            this.eligible = eligible;
        }

        internal FlowScriptController Controller { get; }

        internal bool MatchesCurrentAuthority(LivePersonalMutationAuthority authority)
        {
            if (!eligible || binding == null || authority == null || !SteamIdCharacterResolver.IsSessionActive ||
                !authority.IsStillCurrentPassive())
                return false;

            var current = new StoryRewardActorBinding(
                MainGame.me, OnlineCoopManager.Instance, WorldMap.objs, Controller?.graph,
                authority.Player, authority.Save, authority.Data, authority.Parameters, authority.Handle,
                SteamIdCharacterResolver.SessionGeneration, true, authority.OnlineCoopEnabled);
            if (!binding.Matches(current)) return false;

            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle ambient, out CharacterHandleFailure failure))
                return ReferenceEquals(ambient, binding.ActorHandle);
            return failure == CharacterHandleFailure.MissingActorContext;
        }
    }

    /// <summary>Records the local actor before the exact tutor_cemetery event starts its asynchronous native graph.</summary>
    [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.FireEvent), new[] { typeof(string), typeof(float) })]
    internal static class StoryRewardNodeDeliveryGerryTriggerPatch
    {
        [HarmonyPrefix]
        private static void Prefix(
            WorldGameObject __instance, string event_id, float delay, FlowScriptController ____fsc)
        {
            StoryRewardNodeDeliveryPatches.ObserveGerryCemeteryEvent(__instance, event_id, delay, ____fsc);
        }
    }
}
