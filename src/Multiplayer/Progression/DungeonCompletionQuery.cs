using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using DungeonGenerator;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Campaign predicates must not finalize whichever TextureDrawer happens to
    // be loaded. Completion mutations belong to the save/next-floor paths, not
    // the Game of Crone floor-8 story gate (or another read-only Flow query).
    internal static class DungeonCompletionQuery
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo LevelField = Field("dungeon_lvl_in", typeof(ValueInput<int>));
        private static readonly FieldInfo YesField = Field("yes", typeof(FlowOutput));
        private static readonly FieldInfo NoField = Field("no", typeof(FlowOutput));
        private static readonly FieldInfo OutputField = Field("dungeon_lvl_completed_out", typeof(ValueOutput<bool>));
        private static readonly FieldInfo ResultField = Field("dungeon_lvl_completed_out_value", typeof(bool));
        private static readonly FieldInfo RowsField = typeof(SavedDungeonsList).GetField("_saved_dungeons", PrivateInstance);
        private static Frame active;
        private static int threadId;

        // Harmony prefix convention: true preserves the complete offline native
        // implementation; false either published an online result or cancelled
        // an expired/unavailable evaluation without choosing a story branch.
        internal static bool Run(Flow_IsDungeonLvlCompleted node, Flow flow)
        {
            if (active == null && OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if ((expected != 0 && expected != thread) || LevelField == null || YesField == null ||
                NoField == null || OutputField == null || ResultField == null || RowsField?.FieldType != typeof(List<SavedDungeon>)) return false;
            var parent = active;
            if (parent != null && !parent.IsCurrent()) return false;
            var frame = new Frame(node, parent);
            if (!frame.TryAdmit()) return false;
            active = frame;
            try
            {
                // A Flow value may run arbitrary upstream nodes. Bind the
                // invocation before evaluating it, and never reread it for logs.
                int level = frame.Level.value;
                if (!frame.IsCurrent()) return false;
                bool available = frame.TryRead(level, out bool completed);
                if (!frame.IsCurrent() || (!available && frame.IsHost)) return false;
                // The guest predicate asks whether completion is host-confirmed.
                // Without installed evidence it must take native No, not keep a
                // live global zone graph forever waiting on an unfired output.
                // The story's negative path ends the script without consuming
                // its quest flag; a fresh zone entry can check again later.
                if (!available) completed = false;
                ResultField.SetValue(node, completed);
                // No native refresh, scene lookup, allocation of missing save
                // rows, or quest callback occurs between publication and Out.
                (completed ? frame.Yes : frame.No).Call(flow);
                return false;
            }
            finally { active = parent; }
        }

        private static FieldInfo Field(string name, Type type)
        {
            var field = typeof(Flow_IsDungeonLvlCompleted).GetField(name, PrivateInstance);
            return field != null && field.FieldType == type ? field : null;
        }

        private sealed class Frame
        {
            internal readonly ValueInput<int> Level;
            internal bool IsHost => host;
            internal readonly FlowOutput Yes, No;
            private readonly ValueOutput<bool> output;
            private readonly Frame parent;
            private readonly int depth, thread = Thread.CurrentThread.ManagedThreadId;
            private readonly Flow_IsDungeonLvlCompleted node;
            private readonly Graph graph;
            private readonly FlowScriptController controller;
            private readonly Transform source, worldRoot;
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly SavedDungeonsList registry;
            private readonly List<SavedDungeon> rows;
            private readonly object map, objects = WorldMap.objs;
            private readonly object worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly DungeonSync sync = DungeonSync.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private ActorOperationSessionBinding session;
            private bool expired;

            internal Frame(Flow_IsDungeonLvlCompleted node, Frame parent)
            {
                this.node = node; this.parent = parent; depth = (parent?.depth ?? 0) + 1;
                graph = node?.graph; controller = node?.graphAgent as FlowScriptController;
                source = controller == null ? null : controller.transform;
                save = game?.save; registry = save?.dungeons; map = save?.map; worldRoot = game?.world_root;
                if (registry != null) rows = RowsField.GetValue(registry) as List<SavedDungeon>;
                if (node == null) return;
                Level = LevelField.GetValue(node) as ValueInput<int>;
                Yes = YesField.GetValue(node) as FlowOutput;
                No = NoField.GetValue(node) as FlowOutput;
                output = OutputField.GetValue(node) as ValueOutput<bool>;
            }

            internal bool TryAdmit()
            {
                if (depth > 64 || !IsCurrent() || transport == null ||
                    !transport.TryGetStateReceiverSession(out var binding) || binding == null ||
                    (parent != null && !ReferenceEquals(parent.session, binding))) return false;
                session = binding;
                return IsCurrent();
            }

            internal bool IsCurrent()
            {
                if (expired) return false;
                bool valid = thread == Thread.CurrentThread.ManagedThreadId && !SyncBehaviour.GlobalRemoteApplyActive &&
                    (parent == null || parent.IsCurrent()) &&
                    node != null && graph != null && controller != null && controller.enabled &&
                    controller.gameObject.activeInHierarchy && source != null &&
                    ReferenceEquals(node.graph, graph) && ReferenceEquals(node.graphAgent, controller) &&
                    ReferenceEquals(controller.graph, graph) && ReferenceEquals(graph.agent, controller) &&
                    ReferenceEquals(controller.transform, source) && graph.isRunning && !graph.isPaused &&
                    Level != null && Yes != null && No != null && output != null && ReferenceEquals(output.parent, node) &&
                    ReferenceEquals(node.GetOutputPort("is_completed"), output) && ReferenceEquals(OutputField.GetValue(node), output) &&
                    ReferenceEquals(Level.parent, node) &&
                    ReferenceEquals(Yes.parent, node) && ReferenceEquals(No.parent, node) &&
                    ReferenceEquals(node.GetInputPort("lvl_number"), Level) &&
                    ReferenceEquals(node.GetOutputPort("Yes"), Yes) && ReferenceEquals(node.GetOutputPort("No"), No) &&
                    ReferenceEquals(LevelField.GetValue(node), Level) && ReferenceEquals(YesField.GetValue(node), Yes) &&
                    ReferenceEquals(NoField.GetValue(node), No) && game != null && MainGame.game_started &&
                    save != null && registry != null && rows != null && map != null && worldRoot != null && objects != null &&
                    ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                    ReferenceEquals(save.dungeons, registry) && ReferenceEquals(RowsField.GetValue(registry), rows) &&
                    ReferenceEquals(save.map, map) && ReferenceEquals(game.world_root, worldRoot) &&
                    ReferenceEquals(WorldMap.objs, objects) &&
                    ReferenceEquals(worldToken, DungeonFloorCallbacks.GetWorldLifetimeToken()) &&
                    online != null && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    online.IsOnlineCoopEnabled && online.IsHost == host &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    (host || (sync != null && ReferenceEquals(DungeonSync.Instance, sync))) &&
                    (session == null || (session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                        transport != null && transport.IsStateReceiverSessionBound(session)));
                if (!valid) expired = true;
                return valid;
            }

            internal bool TryRead(int level, out bool completed)
            {
                completed = false;
                if (!host) return sync.TryReadStoryCompletion(save, session, level, out completed);
                // Native GetSavedDungeon grows the list, and indexes -1 for
                // zero. An absent (or invalid) floor is simply not completed.
                if (level < 1 || level > rows.Count) return true;
                var row = rows[level - 1];
                if (row == null) return false; // Corrupt/unavailable is not a negative story decision.
                completed = row.is_completed;
                return true;
            }
        }
    }
}
