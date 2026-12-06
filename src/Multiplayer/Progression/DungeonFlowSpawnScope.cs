using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Explicit generic Flow-node spawn ownership only. Global/player scripts,
    // guest entry, combat authority and dynamic-spawn persistence stay native.
    internal static class DungeonFlowSpawnScope
    {
        private static Frame active;
        private static int threadId;
        private const int MaximumDepth = 64;
        private static readonly FieldInfo WgoResult = typeof(Flow_SpawnWGO).GetField("o_wgo",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        internal static FlowHandler BindWGO(FlowHandler handler, Flow_SpawnWGO node)
        {
            var ports = new BoundPorts(node, true);
            return flow => Invoke(node, handler, ports, flow);
        }

        internal static FlowHandler BindWSO(FlowHandler handler, Flow_SpawnWSO node)
        {
            var ports = new BoundPorts(node, false);
            return flow => Invoke(node, handler, ports, flow);
        }

        internal static WorldGameObject SpawnWGO(string id, Transform position, string customTag, Flow_SpawnWGO node)
        {
            var scope = Require(node);
            if (scope == null || !scope.IsFloor) return GS.Spawn(id, position, customTag);
            scope.BeginSpawn();
            // Keep the audited GS.Spawn sequence, including its second
            // OnJustSpawned call and all child graph starts. Only the explicit
            // parent changes; WorldMap's inner callbacks/timers remain native.
            var spawned = WorldMap.SpawnWGO(scope.SpawnParent, id,
                new Vector3?(position == null ? Vector3.zero : position.position));
            scope.RequireCurrent();
            scope.SpawnedWGO = spawned;
            if (!ReferenceEquals(spawned, null)) scope.RequireSpawned(spawned);
            // GS.Spawn dereferences a genuinely null result here. Preserve that
            // native exception instead of converting it to a successful null.
            NativeWgoIdResolver.AssignCustomTag(spawned, customTag);
            spawned.OnJustSpawned();
            scope.RequireSpawned(spawned);
            var owners = spawned.GetComponentsInChildren<GraphOwner>();
            scope.RequireSpawned(spawned);
            foreach (var owner in owners)
            {
                owner.StartBehaviour();
                scope.RequireSpawned(spawned);
                Debug.Log(owner.name, owner);
                scope.RequireSpawned(spawned);
            }
            Debug.Log(string.Concat(new string[]
            {
                "Spawned ", id, " (", spawned.obj_id, ") at: ",
                (spawned.transform.position / 96f).ToString()
            }), spawned);
            scope.RequireSpawned(spawned);
            // Owned calls bypass native GS.Spawn, so retain this mod's existing
            // post-GS cutscene registration at its original late boundary.
            CutsceneFlowActorRegistration.RegisterDirectFlowActor(spawned, "GS.Spawn");
            scope.RequireSpawned(spawned);
            return spawned;
        }

        internal static WorldSimpleObject InstantiateWSO(WorldSimpleObject prefab, Transform nativeParent,
            bool worldPositionStays, Flow_SpawnWSO node)
        {
            var scope = Require(node);
            if (scope == null || !scope.IsFloor)
                return UnityEngine.Object.Instantiate<WorldSimpleObject>(prefab, nativeParent, worldPositionStays);
            scope.BeginSpawn();
            var spawned = UnityEngine.Object.Instantiate<WorldSimpleObject>(prefab, scope.SpawnParent, worldPositionStays);
            scope.RequireCurrent();
            scope.SpawnedWSO = spawned;
            // Native Instantiate exceptions and genuinely null returns retain
            // Flow_SpawnWSO's original catch/log behavior.
            if (!ReferenceEquals(spawned, null)) scope.RequireSpawned(spawned);
            return spawned;
        }

        internal static void SetWSOPosition(Transform target, Vector3 position, Flow_SpawnWSO node)
        {
            var scope = Require(node);
            if (scope != null && scope.IsFloor)
            {
                scope.RequireSpawned(scope.SpawnedWSO);
                if (!ReferenceEquals(target, scope.SpawnedWSO.transform)) scope.Fail();
            }
            target.position = position;
            if (scope != null) scope.RequireCurrent();
        }

        internal static void OnCameToPoint(WorldGameObject spawned, GDPoint point, Flow_SpawnWGO node)
        {
            var scope = Require(node);
            if (scope != null && scope.IsFloor)
            {
                if (!ReferenceEquals(spawned, scope.SpawnedWGO)) scope.Fail();
                scope.RequireSpawned(spawned);
            }
            spawned.OnCameToGDPoint(point);
            if (scope != null && scope.IsFloor) scope.RequireSpawned(spawned);
            else if (scope != null) scope.RequireCurrent();
        }

        // Injected after callback-backed inputs and before native Out calls.
        internal static void Validate(FlowNode node)
        {
            var scope = Require(node);
            if (scope != null) scope.ValidateProduced();
        }

        // The original WSO handler catches Exception around Instantiate. A
        // private expired-scope cancellation must bypass its logging/port reads;
        // ordinary native exceptions are left for that original catch.
        internal static void RethrowCancellation(Exception error)
        {
            if (error is ExpiredSpawn) throw error;
        }

        private static void Invoke(FlowNode node, FlowHandler handler, BoundPorts ports, Flow flow)
        {
            if (active == null && !Online) { handler(flow); return; }
            if (!IsThread()) return;
            var parent = active;
            Frame scope;
            try
            {
                if (parent != null) parent.RequireCurrent();
                scope = new Frame(node, ports, parent);
                if (scope.Depth > MaximumDepth || !scope.TryAdmit() || !ReferenceEquals(active, parent)) return;
                if (parent != null) parent.RequireCurrent();
            }
            catch (Exception) { return; }
            // A non-floor handler is an explicit native-parent frame, never
            // an inherited ambient floor from a synchronous caller.
            active = scope;
            try
            {
                handler(flow);
                scope.RequireCurrent();
                scope.ValidateProduced();
            }
            catch (ExpiredSpawn) { }
            finally { active = parent; }
        }

        private static Frame Require(FlowNode node)
        {
            var scope = active;
            if (scope == null)
            {
                if (Online) throw new InvalidOperationException("Dungeon Flow spawn has no bound native handler.");
                return null;
            }
            if (!IsThread() || !ReferenceEquals(scope.Node, node)) scope.Fail();
            scope.RequireCurrent();
            return scope;
        }

        private static bool Online => OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
        private static bool IsThread()
        {
            int current = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, current, 0);
            return expected == 0 || expected == current;
        }

        private sealed class ExpiredSpawn : InvalidOperationException { }

        private sealed class Frame
        {
            internal readonly FlowNode Node;
            internal readonly int Depth;
            internal readonly TextureDrawer Floor;
            internal readonly Transform SpawnParent;
            internal bool IsFloor => !ReferenceEquals(Floor, null);
            // The owner was found and its parents reach the world root with no
            // dungeon floor on the way.
            internal readonly bool TracedOverworld;
            internal WorldGameObject SpawnedWGO;
            internal WorldSimpleObject SpawnedWSO;
            private readonly int thread = Thread.CurrentThread.ManagedThreadId;
            private readonly Graph graph;
            private readonly FlowScriptController controller;
            private readonly Transform sourceTransform;
            private readonly OwnerTrace source;
            private readonly BoundPorts ports;
            private readonly object worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly object map, savedRegistry, objects, points;
            private readonly Transform worldRoot;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly object floorToken, savedFloor, dungeon, drawingToken;
            private readonly DungeonPreset preset;
            private ActorOperationSessionBinding session;
            private bool expired, spawnStarted;

            internal Frame(FlowNode node, BoundPorts ports, Frame parent)
            {
                Node = node; Depth = (parent?.Depth ?? 0) + 1; session = parent?.session;
                this.ports = ports;
                save = game?.save; map = save?.map; savedRegistry = save?.dungeons;
                worldRoot = game?.world_root; objects = WorldMap.objs; points = WorldMap.gd_points;
                graph = node?.graph;
                controller = node?.graphAgent as FlowScriptController;
                if (controller == null) return;
                sourceTransform = controller.transform;
                source = new OwnerTrace(sourceTransform);
                Floor = source.Floor;
                TracedOverworld = !IsFloor && !source.Malformed;
                if (!IsFloor || Floor == null) return;
                SpawnParent = Floor.transform;
                floorToken = DungeonFloorCallbacks.GetFloorLifetimeToken(Floor);
                preset = Floor.cur_dungeon_preset; savedFloor = Floor.cur_saved_dungeon; dungeon = Floor.cur_dungeon;
                if (!Floor.dungeon_is_loaded_now) drawingToken = DungeonGenerationScope.CaptureDrawingFloor(Floor);
            }

            internal bool TryAdmit()
            {
                RequireCurrent();
                if (!IsFloor) return true;
                if (Node is Flow_SpawnWGO && (WgoResult == null || WgoResult.FieldType != typeof(WorldGameObject))) return false;
                var expected = session;
                if (!transport.TryGetStateReceiverSession(out var current) || current == null ||
                    (expected != null && !ReferenceEquals(current, expected))) return false;
                session = current;
                RequireCurrent();
                return true;
            }

            internal void BeginSpawn()
            {
                RequireCurrent();
                if (spawnStarted) Fail();
                spawnStarted = true;
            }

            internal void RequireSpawned(Component spawned)
            {
                RequireCurrent();
                if (spawned == null || spawned.transform == null ||
                    !ReferenceEquals(spawned.transform.parent, SpawnParent)) Fail();
                RequirePassive();
            }

            internal void ValidateProduced()
            {
                if (!IsFloor) return;
                if (!ReferenceEquals(SpawnedWGO, null))
                {
                    RequireSpawned(SpawnedWGO);
                    // Native stores this only AFTER our GS adapter returns.
                    // A later reentrant input may overwrite it with another
                    // invocation's result; never publish that as this flow's
                    // output, and do not roll back the nested invocation.
                    if (!ReferenceEquals(WgoResult.GetValue(Node), SpawnedWGO)) Fail();
                }
                if (!ReferenceEquals(SpawnedWSO, null)) RequireSpawned(SpawnedWSO);
            }

            internal void RequireCurrent()
            {
                RequirePassive();
                if (TracedOverworld) return;
                if (!source.IsCurrent()) Fail();
                foreach (var input in ports.Inputs)
                    if (!ReferenceEquals(Node.GetInputPort(input.Id), input.Port)) Fail();
                if (!ReferenceEquals(Node.GetOutputPort("Out"), ports.Out)) Fail();
                RequirePassive();
            }

            private void RequirePassive()
            {
                if (expired || thread != Thread.CurrentThread.ManagedThreadId || Node == null) Fail();
                // A graph whose owner was traced to the overworld runs the
                // game's own spawn whatever state that owner is in, as it does
                // offline. A story graph often spawns after its own NPC was
                // moved to the stock point and switched off (talking_skull
                // parks Gerry, then spawns crafting_skull_3 in the morgue when
                // the tutorial closes); refusing dropped the spawn without a
                // trace. Only the owner's state is exempt: the world, the
                // session and an ancestor's binding are checked below. An owner
                // that could not be traced stays refused here.
                if (!TracedOverworld && (graph == null ||
                    controller == null || !controller.enabled || !controller.gameObject.activeInHierarchy ||
                    !ReferenceEquals(Node.graph, graph) || !ReferenceEquals(Node.graphAgent, controller) ||
                    !ReferenceEquals(controller.graph, graph) || !ReferenceEquals(graph.agent, controller) ||
                    !graph.isRunning || graph.isPaused || sourceTransform == null ||
                    !ReferenceEquals(controller.transform, sourceTransform) || source == null || source.Malformed ||
                    !source.ParentsCurrent())) Fail();
                if (!ReferenceEquals(worldToken, DungeonFloorCallbacks.GetWorldLifetimeToken()) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) || online == null || !online.IsOnlineCoopEnabled ||
                    online.IsHost != host || !ReferenceEquals(MainGame.me, game) ||
                    !ReferenceEquals(game?.save, save) || !ReferenceEquals(save?.map, map) ||
                    !ReferenceEquals(save?.dungeons, savedRegistry) || !ReferenceEquals(game?.world_root, worldRoot) ||
                    !ReferenceEquals(WorldMap.objs, objects) || !ReferenceEquals(WorldMap.gd_points, points) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) || ports == null ||
                    !ReferenceEquals(ports.Node, Node) || ports.Out == null || !ReferenceEquals(ports.Out.parent, Node) ||
                    (Node is Flow_SpawnWGO ? ports.Inputs.Count != 4 : !(Node is Flow_SpawnWSO) || ports.Inputs.Count != 2)) Fail();
                foreach (var input in ports.Inputs)
                    if (input.Port == null || !ReferenceEquals(input.Port.parent, Node)) Fail();
                if (IsFloor && (game == null || !MainGame.game_started || save == null || map == null ||
                    savedRegistry == null || worldRoot == null || objects == null || points == null || transport == null ||
                    Floor == null || SpawnParent == null || !ReferenceEquals(Floor.transform, SpawnParent) ||
                    preset == null || savedFloor == null ||
                    (drawingToken == null ? (!Floor.dungeon_is_loaded_now || dungeon == null) :
                        !DungeonGenerationScope.IsDrawingFloorCurrent(Floor, drawingToken)) ||
                    !ReferenceEquals(Floor.cur_dungeon_preset, preset) || !ReferenceEquals(Floor.cur_saved_dungeon, savedFloor) ||
                    !ReferenceEquals(Floor.cur_dungeon, dungeon) ||
                    !DungeonFloorCallbacks.IsFloorLifetimeCurrent(Floor, floorToken))) Fail();
                // Explicit non-floor frames carry an ancestor's session while
                // nested, but have no independent floor-auth requirement.
                if (session != null && (transport == null || session.Role !=
                    (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) ||
                    !transport.IsStateReceiverSessionBound(session))) Fail();
            }

            internal void Fail() { expired = true; throw new ExpiredSpawn(); }
        }

        private sealed class Input
        {
            internal readonly string Id;
            internal readonly Port Port;
            internal Input(string id, Port port) { Id = id; Port = port; }
        }

        // Native closures retain these registration-time ports. Capture only
        // those identities here, never a world/graph lifetime: a later port
        // rebuild must not let the old closure execute its abandoned inputs.
        private sealed class BoundPorts
        {
            internal readonly FlowNode Node;
            internal readonly List<Input> Inputs = new List<Input>();
            internal readonly FlowOutput Out;
            internal BoundPorts(FlowNode node, bool wgo)
            {
                Node = node;
                if (node == null) return;
                Capture<GameObject>("Point");
                Capture<string>(wgo ? "Object id" : "WSO id");
                if (wgo)
                {
                    Capture<string>("Custom tag"); Capture<bool>("Do OnCame to GDPoint");
                }
                Out = node.GetOutputPort("Out") as FlowOutput;
            }

            private void Capture<T>(string id) => Inputs.Add(new Input(id, Node.GetInputPort(id) as ValueInput<T>));
        }

        private sealed class OwnerTrace
        {
            private const int MaximumParents = 256;
            private readonly List<Ancestor> ancestors = new List<Ancestor>();
            internal readonly TextureDrawer Floor;
            internal readonly bool Malformed;

            internal OwnerTrace(Transform transform)
            {
                if (transform == null) { Malformed = true; return; }
                var cursor = transform;
                while (cursor != null && ancestors.Count < MaximumParents)
                {
                    var parent = cursor.parent;
                    var floor = cursor.GetComponent<TextureDrawer>();
                    ancestors.Add(new Ancestor(cursor, parent, floor));
                    if (!ReferenceEquals(floor, null))
                    {
                        Floor = floor;
                        Malformed = floor == null || !ReferenceEquals(floor.transform, cursor);
                        return;
                    }
                    cursor = parent;
                }
                Malformed = !ReferenceEquals(cursor, null);
            }

            internal bool IsCurrent()
            {
                if (Malformed || !ParentsCurrent()) return false;
                foreach (var ancestor in ancestors)
                    if (!ReferenceEquals(ancestor.Transform.GetComponent<TextureDrawer>(), ancestor.Floor) ||
                        (!ReferenceEquals(ancestor.Floor, null) && (ancestor.Floor == null ||
                            !ReferenceEquals(ancestor.Floor.transform, ancestor.Transform)))) return false;
                return ParentsCurrent();
            }

            internal bool ParentsCurrent()
            {
                foreach (var ancestor in ancestors)
                    if (ancestor.Transform == null || !ReferenceEquals(ancestor.Transform.parent, ancestor.Parent)) return false;
                return true;
            }
        }

        private sealed class Ancestor
        {
            internal readonly Transform Transform, Parent;
            internal readonly TextureDrawer Floor;
            internal Ancestor(Transform transform, Transform parent, TextureDrawer floor)
            { Transform = transform; Parent = parent; Floor = floor; }
        }
    }
}
