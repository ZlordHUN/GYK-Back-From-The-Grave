using System;
using System.Reflection;
using System.Threading;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound glue for the guest's side of scene.write:v1 (decisions 90, 93 and CS, notes CS and CX). It owns the
    /// guest's context, token table, sender and answer log, binds the sender to the client sender and the node index to the
    /// game's graph loader, and opens and closes the tokens of the approved starts and the sermon. The pure parts live in
    /// <see cref="SceneWriteNodeContext"/>, <see cref="SceneWriteGuestTokens"/>, <see cref="SceneWriteOpenStartQueue"/>,
    /// <see cref="SceneWriteGuestSender"/> and <see cref="SceneWriteAnswerLog"/>. The context is written on the Unity main
    /// thread only. The family hooks (Patches/Online/Progression/SceneWriteFamilyPatches.cs) call <see cref="Write"/> after
    /// their native write. A guest's own start of an open-route lobby-host scene asks the host for its token (d-cov3c): the
    /// pending token opens here, and the host's answer makes it live or drops its queue.
    /// </summary>
    internal static class SceneWriteGuestLive
    {
        // The stale-hold check reads the running graphs of this machine (slice d-cov5w, fix round). The first use of this class sets it.
        static SceneWriteGuestLive()
        {
            EnvironmentHold.RunningGraphNames = EnvironmentHoldLiveness.RunningGraphNames;
        }

        private static SceneWriteNodeContext context;
        private static SceneWriteAnswerLog answers;
        private static SceneWriteGuestSender sender;
        private static SceneWriteNodeIndex nodeIndex;
        private static readonly SceneWriteGuestTokens Tokens = new SceneWriteGuestTokens();

        /// <summary>The current-node context. Created on the first use, which is on the Unity main thread.</summary>
        internal static SceneWriteNodeContext Context
        {
            get
            {
                if (context == null)
                    context = new SceneWriteNodeContext(Thread.CurrentThread.ManagedThreadId);
                return context;
            }
        }

        private static SceneWriteAnswerLog Answers
        {
            get
            {
                if (answers == null)
                    answers = new SceneWriteAnswerLog(line => CoopMod.Logger.LogInfo("[scene.write] " + line));
                return answers;
            }
        }

        private static SceneWriteGuestSender Sender
        {
            get
            {
                if (sender == null)
                {
                    if (nodeIndex == null)
                        nodeIndex = new SceneWriteNodeIndex(SceneWriteGameGraphLoader.Load);
                    sender = new SceneWriteGuestSender(Context, Tokens, nodeIndex, new Facts(), new Transport(), Answers,
                        new PhraseWriteSend(), ObserverReplayMarks.ReplayCausedNow);
                }

                return sender;
            }
        }

        /// <summary>
        /// Wraps one flow input so the node's frame is on the context while its handler runs (FlowNode.AddFlowInput is the one
        /// place every FlowInput is built). A node whose ID is negative is not tracked, and its handler runs unchanged.
        /// </summary>
        internal static FlowHandler WrapFlowInput(FlowNode node, FlowHandler inner)
        {
            if (node == null || inner == null)
                return inner;
            return f =>
            {
                int threadId = Thread.CurrentThread.ManagedThreadId;
                int before = -1;
                IdlePickMarker pending = null;
                if (node.ID >= 0)
                {
                    string graph = node.graph != null ? node.graph.name : null;
                    before = Context.TryEnter(new SceneWriteNodeFrame(graph, (uint)node.ID, node.GetType().Name, node), threadId);
                    if (before >= 0)
                    {
                        IdlePreRun(node);
                        pending = BeginIdlePick(node);
                    }
                }

                bool completed = false;
                try
                {
                    // A held node of body_spawn's creation chain runs no native body on a guest (slice s-body3b). Its flow continues
                    // from it inside TryHold, so the chain's later nodes continue too.
                    if (!SceneObjectGraphChainGuest.TryHold(node, f))
                        inner(f);
                    completed = true;
                }
                finally
                {
                    if (before >= 0)
                    {
                        SceneWriteFamilyPatches.EndClear();
                        SceneWriteFamilyPatches.EndStageDestroys(node);
                        EndIdlePick(node, pending);
                        if (completed)
                            SceneWriteEnvironmentNodes.AfterBody(node);
                        Context.Exit(before, threadId);
                    }
                }
            };
        }

        /// <summary>
        /// The nodes that send before their native body runs (notes d-cov5g1 and d-cov5b2). Flow_FreeAllIdlePoints and Flow_TryFreeIdlePoint name their
        /// stock object, and TryFree its NPC branch, from the node's own ports, which the body reads first. Flow_RefugeeParams names its refugee, and
        /// Flow_DestroyWGOOrStages its list of objects, from the same ports. The send is decided from those ports, and the host decides whether the
        /// write applies. A guest that cannot name the object sends nothing, and the native body runs as before. Nothing is sent outside a guest
        /// session or a live token (the sender checks both).
        /// </summary>
        private static void IdlePreRun(FlowNode node)
        {
            try
            {
                if (node == null || !SceneWriteLive.IsGuestRun())
                    return;
                string kind = node.GetType().Name;
                if (kind == SceneWriteFamilyAppliers.FreeAllIdlePointsKind)
                    SendFreeAllIdlePoints(node);
                else if (kind == SceneWriteFamilyAppliers.TryFreeIdlePointKind)
                    SendTryFreeIdlePoint(node);
                else if (kind == SceneWriteFamilyAppliers.ClearWGOInventoryKind)
                    SceneWriteFamilyPatches.BeginClear();
                else if (kind == SceneWriteFamilyAppliers.SetGameResToWGOKind)
                    SceneWriteFamilyPatches.BeginGameRes();
                else if (kind == SceneWriteFamilyAppliers.RefugeeParamsKind)
                    SendRefugeeParams(node);
                else if (kind == SceneWriteFamilyAppliers.DestroyWGOOrStagesKind)
                    SceneWriteFamilyPatches.BeginStageDestroys(node);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The state a Flow_GetIdlePoint firing holds between its body and the end of the body (note EF).</summary>
        private sealed class IdlePickMarker
        {
            public FlowNode Node;
            public FieldInfo Field;
            public string Original;
            public string Marker;
        }

        /// <summary>
        /// Flow_GetIdlePoint's pick is made by the node's own body, so the guest cannot read it before the body runs. The node's
        /// idle_point_name is swapped for a copy of its value, a different string instance. A pick assigns a new instance, so a body
        /// that picked leaves the field unequal to the copy, and one that did not leaves it equal. The copy has the same text, so a
        /// node that reads the name in the not-found branch sees the same value as before.
        /// </summary>
        private static IdlePickMarker BeginIdlePick(FlowNode node)
        {
            try
            {
                if (node == null || node.GetType().Name != SceneWriteFamilyAppliers.GetIdlePointKind || !SceneWriteLive.IsGuestRun())
                    return null;
                FieldInfo field = node.GetType().GetField("idle_point_name", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field == null || field.FieldType != typeof(string))
                    return null;
                string original = field.GetValue(node) as string;
                if (original == null)
                    return null;
                // A new copy, except the empty string, which the runtime shares. A pick is never empty, so the sharing cannot hide one.
                string marker = original.Length == 0 ? string.Empty : new string(original.ToCharArray());
                field.SetValue(node, marker);
                return new IdlePickMarker { Node = node, Field = field, Original = original, Marker = marker };
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// After the body: a pick is sent with its stock object and the NPC, in that order, and the host decides. A body that picked nothing
        /// gets back its own value. Nothing is sent outside a guest's live run or for a shared object the lane cannot name.
        /// </summary>
        private static void EndIdlePick(FlowNode node, IdlePickMarker pending)
        {
            if (pending == null)
                return;
            try
            {
                string now = pending.Field.GetValue(pending.Node) as string;
                bool picked = !ReferenceEquals(now, pending.Marker) && !string.IsNullOrEmpty(now);
                if (!picked)
                {
                    pending.Field.SetValue(pending.Node, pending.Original);
                    return;
                }

                if (!SceneWriteLive.IsGuestRun() || !TryReadPort(node, SceneWriteFamilyAppliers.IdlePointPrefixName, out string prefix) ||
                    prefix == null || !TryReadPort(node, "Stock WGO", out WorldGameObject stock))
                    return;
                TryReadPort(node, "WGO", out WorldGameObject fed);
                WorldGameObject npc = fed ?? FlowCanvas.Nodes.MyFlowNode.GetWGOFromNode(node);
                if (!IsSharedWorldObject(stock) || !IsSharedWorldObject(npc))
                    return;
                WriteTargets(SceneWriteFamilyAppliers.GetIdlePointKind, new[] { stock.unique_id, npc.unique_id },
                    new[] { new SceneWriteLiteral(SceneWriteFamilyAppliers.IdlePointPickName, now),
                            new SceneWriteLiteral(SceneWriteFamilyAppliers.IdlePointPrefixName, prefix) }, null);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Flow_RefugeeParams: the refugee the node writes, its "Refugee WGO" port when fed and else the object that runs the graph
        /// (MyFlowNode.WGOParamOrSelf). The node's list is carried by the node index, so the write needs no computed value.
        /// </summary>
        private static void SendRefugeeParams(FlowNode node)
        {
            if (!TryReadPort(node, SceneWriteFamilyAppliers.RefugeeWGOName, out WorldGameObject fed))
                return;
            WorldGameObject target = fed ?? FlowCanvas.Nodes.MyFlowNode.GetWGOFromNode(node);
            if (!IsSharedWorldObject(target))
                return;
            Write(SceneWriteFamilyAppliers.RefugeeParamsKind, target.unique_id);
        }

        private static bool IsSharedWorldObject(WorldGameObject target)
        {
            return target != null && target.unique_id > 0L && !target.is_player && target.GetComponent<PlayerComponent>() == null;
        }

        private static void SendFreeAllIdlePoints(FlowNode node)
        {
            // The node's prefix port is an IdlePointPrefix. The index and the wire carry its name, as the node index formats it.
            if (!TryReadPort(node, SceneWriteFamilyAppliers.FreeAllPrefixName, out object prefixValue) ||
                !SceneWriteGraphReflection.TryFormatLiteral(prefixValue, out string prefixName) ||
                !Enum.TryParse(prefixName, false, out GDPoint.IdlePointPrefix prefix) || prefix == GDPoint.IdlePointPrefix.None)
                return;
            // The node's own lookup (MainGame stock by custom tag). Nothing is sent when it does not resolve, as the node writes nothing then.
            WorldGameObject stock = WorldMap.GetWorldGameObjectByCustomTag(GDPoint.GetIdlePrefix(prefix) + "stock", false);
            if (!IsSharedWorldObject(stock))
                return;
            Write(SceneWriteFamilyAppliers.FreeAllIdlePointsKind, stock.unique_id,
                new[] { new SceneWriteLiteral(SceneWriteFamilyAppliers.FreeAllPrefixName, prefixName) });
        }

        private static void SendTryFreeIdlePoint(FlowNode node)
        {
            if (!TryReadPort(node, "Points Prefix", out string prefix) || string.IsNullOrEmpty(prefix))
                return;
            if (!TryReadPort(node, "NPC", out WorldGameObject npc))
                npc = null;
            string branch;
            string pointName;
            if (npc != null)
            {
                // The node's own branch: the NPC's current point under the prefix frees on the stock, a personal point frees on the NPC.
                string current = npc.cur_gd_point ?? string.Empty;
                if (current.StartsWith(prefix, StringComparison.Ordinal))
                {
                    branch = SceneWriteFamilyAppliers.TryFreeStockBranch;
                    pointName = current;
                }
                else if (current.StartsWith(SceneWriteFamilyAppliers.PersonalPointPrefix, StringComparison.Ordinal) && IsSharedWorldObject(npc))
                {
                    branch = SceneWriteFamilyAppliers.TryFreePersonalBranch;
                    pointName = current;
                    Write(SceneWriteFamilyAppliers.TryFreeIdlePointKind, npc.unique_id, TryFreeLiterals(branch, pointName));
                    return;
                }
                else
                {
                    return;
                }
            }
            else
            {
                // Without an NPC the node frees prefix plus its free point number, which must be positive.
                if (!TryReadPort(node, "Free Point Num", out int number) || number <= 0)
                    return;
                branch = SceneWriteFamilyAppliers.TryFreeStockBranch;
                pointName = prefix + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (!TryReadPort(node, "Stock WGO", out WorldGameObject stock) || !IsSharedWorldObject(stock))
                return;
            Write(SceneWriteFamilyAppliers.TryFreeIdlePointKind, stock.unique_id, TryFreeLiterals(branch, pointName));
        }

        private static SceneWriteLiteral[] TryFreeLiterals(string branch, string pointName)
        {
            return new[]
            {
                new SceneWriteLiteral(SceneWriteFamilyAppliers.TryFreeBranchName, branch),
                new SceneWriteLiteral(SceneWriteFamilyAppliers.TryFreePointNameName, pointName),
            };
        }

        /// <summary>The approved start runs under its press nonce. False when the token is not opened (the copy then sends nothing).</summary>
        internal static bool OpenApproved(string scene, byte[] nonce)
        {
            return Tokens.TryOpenApproved(scene, nonce);
        }

        /// <summary>
        /// The approved start's On finished, with the token released when the copy ends (the game calls it from TerminateMe,
        /// CustomFlowScript.cs:105-110). The caller's own On finished, when given, still runs after it.
        /// </summary>
        internal static CustomFlowScript.OnFinishedDelegate WrapApprovedFinished(string scene, byte[] nonce,
            CustomFlowScript.OnFinishedDelegate onFinished)
        {
            return name =>
            {
                Tokens.Close(scene, nonce);
                if (onFinished != null)
                    onFinished(name);
            };
        }

        /// <summary>Releases an approved token, for a start that could not run.</summary>
        internal static void CloseApproved(string scene, byte[] nonce)
        {
            Tokens.Close(scene, nonce);
        }

        /// <summary>The guest's token table, read by the open-start announce (d-cov3c).</summary>
        internal static SceneWriteGuestTokens TokenTable => Tokens;

        /// <summary>The guest's write sender, which takes the host's answer to an open start (d-cov3c).</summary>
        internal static SceneWriteGuestSender Writer => Sender;

        /// <summary>The host answered the open start: accepted sends the queued writes in order, refused drops them.</summary>
        internal static void ResolveOpenStart(string scene, byte[] nonce, bool accepted)
        {
            Sender.ResolveOpenStart(scene, nonce, accepted);
        }

        /// <summary>The open start's copy ended on this guest: its open-start token is released (d-cov3c).</summary>
        internal static void CloseOpenStart(string scene)
        {
            Tokens.CloseOpenStart(scene);
        }

        /// <summary>The pray graph finished on this guest: its sermon token closes (the sermon lifetime fix).</summary>
        internal static void CloseSermon()
        {
            Tokens.CloseSermon();
        }

        /// <summary>
        /// The pray graph finished on this guest: the starter's sermon token is taken out of the table and its press nonce is
        /// returned, so the guest can end the host's pray copy under that nonce. False when no sermon token is live.
        /// </summary>
        internal static bool TryTakeSermon(out byte[] nonce)
        {
            return Tokens.TryTakeSermon(out nonce);
        }

        /// <summary>The sermon was accepted: the starter's pray token opens. The next accepted sermon replaces it.</summary>
        internal static bool OpenSermon(byte[] nonce)
        {
            return Tokens.TryOpenSermon(nonce);
        }

        /// <summary>One family write, after the guest's own native write has run. Only the sender decides what goes out.</summary>
        internal static SceneWriteSendOutcome Write(string kind, long targetId)
        {
            return Sender.Write(kind, targetId);
        }

        /// <summary>
        /// One family write with the values the native write used. <paramref name="written"/> are sent as the request's
        /// literals, validated by the host's applier for the kind.
        /// </summary>
        internal static SceneWriteSendOutcome Write(string kind, long targetId, SceneWriteLiteral[] written)
        {
            return Sender.Write(kind, targetId, written);
        }

        /// <summary>One write that names a bounded list of objects for one firing (note d-cov5b2). The host applies the list whole or refuses it whole.</summary>
        internal static SceneWriteSendOutcome WriteTargets(string kind, long[] targetIds, SceneWriteLiteral[] written, Action<byte, long> onAnswer)
        {
            return Sender.WriteTargets(kind, targetIds, written, onAnswer);
        }

        /// <summary>
        /// One family write with an answer callback (note DE). The callback gets the host's answer code and, for an applied spawn, the
        /// canonical ID the host's object took. It is never called for a write the sender does not take.
        /// </summary>
        internal static SceneWriteSendOutcome Write(string kind, long targetId, SceneWriteLiteral[] written, Action<byte, long> onAnswer)
        {
            return Sender.Write(kind, targetId, written, onAnswer);
        }

        /// <summary>
        /// The value a running node's input port holds now (its literal, or what a connection feeds it). Read by reflection,
        /// since the port accessor is protected. False when the node is missing or the port cannot be read.
        /// </summary>
        internal static bool TryReadPort<T>(object node, string port, out T value)
        {
            value = default(T);
            try
            {
                if (node == null || string.IsNullOrEmpty(port))
                    return false;
                MethodInfo accessor = null;
                foreach (MethodInfo method in node.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (method.Name == "GetInputValuePort" && method.IsGenericMethodDefinition &&
                        method.GetParameters().Length == 1)
                        accessor = method;
                }

                if (accessor == null)
                    return false;
                object input = accessor.MakeGenericMethod(typeof(T)).Invoke(node, new object[] { port });
                PropertyInfo valueProperty = input?.GetType().GetProperty("value", BindingFlags.Instance | BindingFlags.Public);
                if (valueProperty == null)
                    return false;
                value = (T)valueProperty.GetValue(input, null);
                return true;
            }
            catch (Exception)
            {
                value = default(T);
                return false;
            }
        }

        /// <summary>True when a live token covers the running node on this guest, so the scene lane takes its write (decision CS).</summary>
        internal static bool CoversCurrentNode()
        {
            return Sender.CoversNode();
        }

        /// <summary>True when the scene lane would take this write now, with nothing sent (the capture asks before the native call).</summary>
        internal static bool WouldTake(string kind, long targetId, SceneWriteLiteral[] written)
        {
            return Sender.WouldTake(kind, targetId, written);
        }

        /// <summary>The running node's frame, when a node is running on this guest's owner thread. Empty otherwise.</summary>
        internal static SceneWriteNodeFrame CurrentFrame()
        {
            return Context.HasCurrent ? Context.Current : default(SceneWriteNodeFrame);
        }

        /// <summary>A new session, or a leave: the context, the tokens and the answer log are cleared.</summary>
        internal static void ResetForSession()
        {
            Context.Clear();
            Tokens.Clear();
            Answers.Clear();
            EnvironmentHold.Clear();
        }

        private sealed class Facts : ISceneWriteGuestFacts
        {
            public bool IsGuestSession
            {
                get { return SceneWriteLive.IsGuestRun(); }
            }

            public bool GraphInScene(string scene, string graph)
            {
                return SceneWriteLive.GraphInSharedWriteReach(scene, graph);
            }
        }

        private sealed class Transport : ISceneWriteTransport
        {
            public bool Send(ActorOperationTriggerIdentity trigger, byte[] payload, Action<byte, long> onAnswer)
            {
                HostCommandClientSender client = HostCommandClientSender.Current;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (client == null || transport == null)
                    return false;

                byte[] intent = Guid.NewGuid().ToByteArray();
                var receiver = new SceneWriteAnswerReceiver(onAnswer);
                if (!client.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(), receiver.Receive,
                        out byte[] message, out HostCommandClientFailure _))
                    return false;

                transport.SendHostCommandRequestFromClient(client.HostSteamId, message);
                return true;
            }
        }
    }
}
