using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using Pathfinding;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // This owns only host ChunkManager rescan requests. Direct native navigation
    // calls, local co-op and client intake retain their existing behavior.
    [HarmonyPatch(typeof(ChunkManager))]
    internal static class OnlineNavigationRescanPatches
    {
        private static readonly NavigationRescanQueue pending = new NavigationRescanQueue();
        private static readonly FieldInfo GraphQueue = AccessTools.Field(typeof(AstarPath), "graphUpdateQueue");
        private static readonly FieldInfo WorkQueue = AccessTools.Field(typeof(AstarPath), "workItems");
        private static readonly FieldInfo GraphRegistered = AccessTools.Field(typeof(AstarPath), "isRegisteredForUpdate");
        private static readonly MethodInfo GraphWorkInit = AccessTools.Method(typeof(AstarPath), "QueueGraphUpdatesInternal");
        private static readonly FieldInfo RegularQueue = AccessTools.Field(typeof(AstarPath), "graphUpdateQueueRegular");
        private static readonly FieldInfo AsyncQueue = AccessTools.Field(typeof(AstarPath), "graphUpdateQueueAsync");
        private static readonly FieldInfo AsyncIdle = AccessTools.Field(typeof(AstarPath), "processingGraphUpdatesAsync");
        private static WorldScope world;
        private static volatile Ticket inFlight;
        private static int lastScheduleFrame = -1;
        private static float lastWarning = float.NegativeInfinity;
        private static long fallbackCount, completedBatches;

        internal static int PendingTileCount => pending.Count;
        internal static bool HasBatchInFlight => inFlight != null;
        internal static long NativeFallbackCount => fallbackCount;
        internal static long CompletedBatches => completedBatches;

        private sealed class WorldScope
        {
            internal readonly MainGame Game;
            private readonly GameSave save;
            private readonly Transform root;
            private readonly object map, objects;

            internal WorldScope(MainGame game)
            {
                Game = game;
                save = game.save;
                root = game.world_root;
                map = save?.map;
                objects = WorldMap.objs;
            }

            internal bool IsCurrent()
            {
                try
                {
                    return Application.isPlaying && Game != null && save != null && root != null &&
                        map != null && objects != null && ReferenceEquals(MainGame.me, Game) &&
                        ReferenceEquals(Game.save, save) && ReferenceEquals(Game.world_root, root) &&
                        ReferenceEquals(save.map, map) && ReferenceEquals(WorldMap.objs, objects);
                }
                catch (Exception) { return false; }
            }
        }

        // Binding lasts until native completion, not merely UpdateGraphs return.
        // No source-object or peer lease: removing an obstacle/actor must not
        // erase the current world's pending topology repair.
        private sealed class Ticket : INavigationRescanBatchBoundary
        {
            internal readonly AstarPath Path;
            private readonly WorldScope scope;
            private readonly AstarData data;
            private readonly NavGraph[] graphs, graphIdentities;
            private readonly NavigationRescanBatch batch;
            private readonly NavigationRescanBatchRunner runner;
            private readonly AstarPath.AstarWorkItem preparation;
            private bool registered, entered;
            private int failed, lastRecoveryFrame;
            private NavigationRescanBatchRunner recoveryRunner;

            internal Ticket(WorldScope scope, AstarPath path, NavigationRescanBatch batch)
            {
                this.scope = scope;
                Path = path;
                data = path.astarData;
                graphs = path.graphs;
                graphIdentities = (NavGraph[])graphs.Clone();
                this.batch = batch;
                lastRecoveryFrame = Time.frameCount;
                runner = new NavigationRescanBatchRunner(batch, this, Finish);
                preparation = new AstarPath.AstarWorkItem(force =>
                {
                    entered = true;
                    bool prepared = runner.Prepare(force);
                    if (!prepared) Warn("Rescan preparation is waiting for native queue recovery; requests remain pending.");
                    return prepared;
                });
            }

            public bool IsCurrent
            {
                get
                {
                    try
                    {
                        if (!ReferenceEquals(inFlight, this) || !ReferenceEquals(world, scope) || !scope.IsCurrent() ||
                            Path == null || !ReferenceEquals(AstarPath.active, Path) || Path.isScanning ||
                            !ReferenceEquals(Path.astarData, data) || !ReferenceEquals(Path.graphs, graphs) ||
                            graphs.Length != graphIdentities.Length) return false;
                        for (int i = 0; i < graphs.Length; i++)
                            if (!ReferenceEquals(graphs[i], graphIdentities[i])) return false;
                        return true;
                    }
                    catch (Exception) { return false; }
                }
            }

            internal void Register()
            {
                if (registered || entered || !IsCurrent) return;
                AddOwnedWorkItem(Path, preparation);
                registered = true;
            }

            public void EnqueueUpdate(NavigationRescanTile tile, int floodGraph, bool requiresFloodFill)
            {
                var bounds = new Bounds();
                const float size = NavigationRescanQueue.TileSize;
                bounds.SetMinMax(new Vector3(tile.TileX * size, tile.TileY * size, tile.MinZ),
                    new Vector3((tile.TileX + 1) * size, (tile.TileY + 1) * size, tile.MaxZ));
                var update = new OwnedUpdate(bounds, this)
                {
                    only_specific_graph = floodGraph,
                    requiresFloodFill = requiresFloodFill,
                    // Preserve native all-graph area selection. The field above
                    // selects ONLY flood fill in this game's Astar fork.
                    nnConstraint = new TicketConstraint(this)
                };
                try { Path.UpdateGraphs(update); }
                catch (Exception)
                {
                    // Native enqueues before scheduling/coroutine work. An
                    // exception after that append is not permission to append
                    // an unbounded number of duplicate GUOs on retries.
                    if (!(GraphQueue?.GetValue(Path) is Queue<GraphUpdateObject> queue) || !queue.Contains(update))
                        throw;
                    Warn("Native graph scheduling failed after accepting a rescan; explicit queue registration will retry.");
                }
            }

            public void QueueGraphUpdates()
            {
                try { Path.QueueGraphUpdates(); }
                catch (Exception)
                {
                    if (HasGraphWork())
                    {
                        Warn("Native graph registration reported failure after accepting its work item.");
                        return;
                    }
                    // This runs only inside our head-of-queue preparation gate:
                    // no graph work can be executing ahead of it at this point.
                    // Native sets this flag BEFORE AddWorkItem, so a failed
                    // append must not let the next retry silently skip the work.
                    GraphRegistered.SetValue(Path, false);
                    throw;
                }
                if (!HasGraphWork())
                {
                    GraphRegistered.SetValue(Path, false);
                    throw new InvalidOperationException("Native graph work has no registration receipt.");
                }
            }

            private bool HasGraphWork()
            {
                if (!(WorkQueue.GetValue(Path) is Queue<AstarPath.AstarWorkItem> queue)) return false;
                foreach (var work in queue)
                    if (work.init != null && ReferenceEquals(work.init.Target, Path) && work.init.Method == GraphWorkInit)
                        return true;
                return false;
            }

            public void ScheduleCompletion(Action completed)
            {
                AddOwnedWorkItem(Path, new AstarPath.AstarWorkItem(force => CompleteNative(completed, force)));
            }

            internal void MarkFailed() => Interlocked.Exchange(ref failed, 1);

            private bool CompleteNative(Action completed, bool force)
            {
                try
                {
                    if (!IsCurrent) { completed(); return true; }
                    if (Volatile.Read(ref failed) == 0 && recoveryRunner == null)
                    {
                        completed();
                        return true;
                    }
                    // Native drops throwing graph work items and may swallow
                    // asynchronous errors. Queue progression alone is no ACK.
                    // Keep this marker as a gate until repair can proceed, with
                    // at most one recovery attempt per frame (even when forced).
                    if (lastRecoveryFrame == Time.frameCount) return false;
                    lastRecoveryFrame = Time.frameCount;
                    Warn("Native graph work failed; retaining and retrying the pending topology repair.");
                    if (recoveryRunner != null)
                    {
                        bool prepared = recoveryRunner.Prepare(force);
                        if (prepared) recoveryRunner = null;
                        return prepared;
                    }
                    if (!(AsyncIdle.GetValue(Path) is WaitHandle idle) || !idle.WaitOne(0)) return false;
                    if (HasNativePending(GraphQueue) || HasNativePending(RegularQueue) || HasNativePending(AsyncQueue))
                    {
                        // Drain leftover native work first, without appending
                        // more GUOs. Persistent native failures cannot grow an
                        // unbounded duplicate repair queue on every retry.
                        QueueGraphUpdates();
                        ScheduleCompletion(completed);
                        return true;
                    }
                    Interlocked.Exchange(ref failed, 0);
                    recoveryRunner = new NavigationRescanBatchRunner(batch, this, Finish);
                    bool ready = recoveryRunner.Prepare(force);
                    if (ready) recoveryRunner = null;
                    return ready;
                }
                catch (Exception)
                {
                    Warn("Native rescan completion is waiting for queue recovery; no dirty requests were acknowledged.");
                    return false;
                }
            }

            private bool HasNativePending(FieldInfo field) =>
                field.GetValue(Path) is System.Collections.ICollection queue && queue.Count != 0;

            private sealed class OwnedUpdate : GraphUpdateObject
            {
                internal readonly Ticket Owner;
                internal OwnedUpdate(Bounds bounds, Ticket owner) : base(bounds) { Owner = owner; }
                internal static void Record(GraphUpdateObject update)
                {
                    if (update is OwnedUpdate owned) owned.Owner.MarkFailed();
                }
            }

            internal static void RecordAreaFailure(GraphUpdateObject update) => OwnedUpdate.Record(update);

            private void Finish(bool completed)
            {
                if (!ReferenceEquals(inFlight, this)) return;
                if (completed && IsCurrent && Volatile.Read(ref failed) == 0)
                {
                    pending.Commit(batch);
                    if (completedBatches < long.MaxValue) completedBatches++;
                }
                inFlight = null;
            }

            private sealed class TicketConstraint : NNConstraint
            {
                private readonly Ticket ticket;
                internal TicketConstraint(Ticket ticket)
                {
                    this.ticket = ticket;
                    graphMask = -1;
                    constrainWalkability = constrainArea = constrainTags = constrainDistance = false;
                }
                public override bool SuitableGraph(int graphIndex, NavGraph graph) =>
                    ticket.IsCurrent && graphIndex >= 0 && graphIndex < ticket.graphIdentities.Length &&
                    ReferenceEquals(ticket.graphIdentities[graphIndex], graph);
            }
        }

        private static void AddOwnedWorkItem(AstarPath path, AstarPath.AstarWorkItem item)
        {
            try { path.AddWorkItem(item); }
            catch (Exception)
            {
                if (WorkQueue?.GetValue(path) is Queue<AstarPath.AstarWorkItem> queue)
                    foreach (var queued in queue)
                        if (queued.init == item.init && queued.update == item.update)
                        {
                            Warn("Native work registration failed after accepting the rescan gate; retaining its completion ticket.");
                            return;
                        }
                throw;
            }
        }

        private static void RefreshWorld()
        {
            if (world != null && !world.IsCurrent()) InvalidateWorld();
        }

        private static bool CanCapture()
        {
            var online = OnlineCoopManager.Instance;
            return MainGame.game_started && online != null && online.IsOnlineCoopEnabled && online.IsHost &&
                LocalCoop.LocalCoopManager.Instance?.IsLocalCoopEnabled != true;
        }

        [HarmonyPatch("RecalcAStarBounds"), HarmonyPrefix]
        internal static bool Intake(Bounds b)
        {
            try
            {
                RefreshWorld();
                if (!CanCapture()) return true;
                if (GraphQueue?.FieldType != typeof(Queue<GraphUpdateObject>) ||
                    WorkQueue?.FieldType != typeof(Queue<AstarPath.AstarWorkItem>) ||
                    GraphRegistered?.FieldType != typeof(bool) || GraphWorkInit == null ||
                    RegularQueue == null || AsyncQueue == null || AsyncIdle?.FieldType != typeof(ManualResetEvent) ||
                    !typeof(System.Collections.ICollection).IsAssignableFrom(RegularQueue.FieldType) ||
                    !typeof(System.Collections.ICollection).IsAssignableFrom(AsyncQueue.FieldType))
                {
                    if (fallbackCount < long.MaxValue) fallbackCount++;
                    Warn("Unsupported native Astar queue hooks; using native rescan handling.");
                    return true;
                }
                if (world == null && MainGame.me != null)
                {
                    var candidate = new WorldScope(MainGame.me);
                    if (candidate.IsCurrent()) world = candidate;
                }
                var path = AstarPath.active;
                if (world == null || path == null || path.isScanning || path.graphs == null ||
                    path.graphs.Length < 3 || path.graphs[0] == null || path.graphs[2] == null)
                    return true;
                if (!OnlineNavigationFailurePatches.SupportsGraphs(path.graphs))
                {
                    if (fallbackCount < long.MaxValue) fallbackCount++;
                    Warn("Unobserved native graph implementation; using native rescan handling.");
                    return true;
                }
                Vector3 min = b.min, max = b.max;
                var admission = pending.TryEnqueue(min.x, max.x, min.y, max.y, min.z, max.z);
                if (admission == NavigationRescanAdmission.Accepted) return false;
                if (fallbackCount < long.MaxValue) fallbackCount++;
                Warn("Rescan uses native fallback: " + admission + ". Pending repair requests were retained.");
                return true;
            }
            catch (Exception error)
            {
                Warn("Rescan intake uses native fallback: " + error.GetType().Name);
                return true;
            }
        }

        [HarmonyPatch("Update"), HarmonyPostfix]
        internal static void Tick()
        {
            try
            {
                RefreshWorld();
                if (world == null) return;
                if (inFlight != null && !inFlight.IsCurrent) inFlight = null;
                if (lastScheduleFrame == Time.frameCount) return;
                lastScheduleFrame = Time.frameCount;
                if (inFlight != null)
                {
                    inFlight.Register();
                    return;
                }
                var path = AstarPath.active;
                if (path == null || path.isScanning || path.graphs == null || path.graphs.Length < 3 ||
                    path.graphs[0] == null || path.graphs[2] == null ||
                    !OnlineNavigationFailurePatches.SupportsGraphs(path.graphs) || !pending.TryPeek(out var batch)) return;
                inFlight = new Ticket(world, path, batch);
                inFlight.Register();
            }
            catch (Exception error) { Warn("Rescan scheduling will retry: " + error.GetType().Name); }
        }

        internal static void InvalidateWorld()
        {
            inFlight = null;
            world = null;
            pending.Clear();
            lastScheduleFrame = -1;
        }

        internal static void PathDestroyed(AstarPath path)
        {
            if (inFlight != null && ReferenceEquals(inFlight.Path, path)) inFlight = null;
            // Same-world pending topology repairs may use a replacement pathfinder.
        }

        // Error observers may run on the Astar worker. Only managed identity and
        // atomic ticket flags are touched here: no Unity API, logging or registry.
        internal static void RecordAreaFailure(GraphUpdateObject update) => Ticket.RecordAreaFailure(update);

        internal static void RecordPathFailure(AstarPath path)
        {
            Ticket ticket = inFlight;
            if (ticket != null && ReferenceEquals(ticket.Path, path)) ticket.MarkFailed();
        }

        private static void Warn(string message)
        {
            float now = Time.realtimeSinceStartup;
            if (now - lastWarning < 5f) return;
            lastWarning = now;
            CoopMod.Logger?.LogWarning("[OnlineNavigationRescan] " + message);
        }
    }

    [HarmonyPatch(typeof(SaveSlotsMenuGUI), "PrepareScene")]
    internal static class OnlineNavigationSceneResetPatch
    {
        [HarmonyPrefix]
        internal static void Prefix() => OnlineNavigationRescanPatches.InvalidateWorld();
    }

    [HarmonyPatch(typeof(AstarPath), "OnDestroy")]
    internal static class OnlineNavigationPathDestroyPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(AstarPath __instance) => OnlineNavigationRescanPatches.PathDestroyed(__instance);
    }
}
