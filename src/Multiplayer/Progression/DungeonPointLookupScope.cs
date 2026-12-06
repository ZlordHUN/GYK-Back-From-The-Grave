using System;
using System.Collections.Generic;
using System.Threading;
using FlowCanvas;
using FlowCanvas.Nodes;
using NodeCanvas.Framework;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // These two Flow getters have an explicit graph owner. Other global/actor
    // lookup paths remain native until actor-to-floor occupancy is implemented.
    internal static class DungeonPointLookupScope
    {
        private static Frame active;
        private static int threadId;
        private static int detachedDepth;
        private const int MaximumDepth = 64;

        internal static ValueHandler<GameObject> BindPoint(ValueHandler<GameObject> handler, Flow_FindGDPoint node) =>
            () => Evaluate(node, handler);

        internal static ValueHandler<List<GameObject>> BindPoints(ValueHandler<List<GameObject>> handler, Flow_FindGDPoints node) =>
            () => Evaluate(node, handler);

        internal static GDPoint GetByName(string name, bool log, ValueInput<string> port)
        {
            var scope = RequirePort(port, "Name");
            if (scope == null || !scope.IsFloor) return WorldMap.GetGDPointByName(name, log);
            return Find(scope, name, false, true, log, port);
        }

        internal static GDPoint GetByTag(string tag, bool log, bool skipDisabled, ValueInput<string> port)
        {
            var scope = RequirePort(port, "GD tag");
            if (scope == null || !scope.IsFloor) return WorldMap.GetGDPointByGDTag(tag, log, skipDisabled);
            return Find(scope, tag, true, skipDisabled, log, port);
        }

        internal static List<GameObject> GetAllByName(string name, ValueInput<string> port)
        {
            var scope = RequirePort(port, "Name");
            if (scope == null || !scope.IsFloor) return WorldMap.GetGDPointsByName(name);
            return FindAll(scope, name, false, port);
        }

        internal static List<GameObject> GetAllByTag(string tag, ValueInput<string> port)
        {
            var scope = RequirePort(port, "GD tag");
            if (scope == null || !scope.IsFloor) return WorldMap.GetGDPointsByGDTag(tag);
            return FindAll(scope, tag, true, port);
        }

        private static T Evaluate<T>(FlowNode node, ValueHandler<T> handler)
        {
            if (active == null && !Online) return handler();
            if (!IsThread()) return default(T);
            if (IsDetachedOutsideFloors(node))
            {
                // The game keeps running a Flow graph after it destroys the
                // object that hosts it: Gerry's dig-up scene runs on the grave
                // the dig removes. No owner is left to place it on a dungeon
                // floor, and no floor point is registered that its lookup could
                // reach, so it is the native world lookup. With any floor point
                // registered, it stays refused below.
                var enclosing = active;
                active = null;
                detachedDepth++;
                try { return handler(); }
                finally { detachedDepth--; active = enclosing; }
            }
            var parent = active;
            Frame scope;
            try
            {
                if (parent != null) parent.RequireCurrent();
                scope = new Frame(node, parent);
                if (scope.Depth > MaximumDepth || !scope.TryAdmit() || !ReferenceEquals(active, parent)) return default(T);
                if (parent != null) parent.RequireCurrent();
            }
            catch (Exception) { return default(T); }
            // A live non-floor getter gets its own explicit pass-through frame,
            // never the ambient floor of a getter that happens to invoke it.
            active = scope;
            try
            {
                T result = handler();
                scope.RequireCurrent();
                scope.ValidateResult(result);
                return result;
            }
            catch (ExpiredLookup) { return default(T); }
            finally { active = parent; }
        }

        private static Frame RequirePort(ValueInput<string> port, string id)
        {
            if (active == null)
            {
                if (Online && detachedDepth == 0) throw new InvalidOperationException("Dungeon point lookup has no bound Flow getter.");
                return null;
            }
            if (!IsThread()) throw new ExpiredLookup();
            active.RequireCurrent();
            if (active.TracedOverworld) return active; // the caller runs the native lookup
            if (port == null || !ReferenceEquals(port.parent, active.Node) ||
                !ReferenceEquals(active.GetCapturedPort(id), port) ||
                !ReferenceEquals(active.Node.GetInputPort(id), port) ||
                !ReferenceEquals(port.parent, active.Node)) throw new ExpiredLookup();
            active.RequirePassive();
            return active;
        }

        private static GDPoint Find(Frame scope, string value, bool tag, bool skipDisabled, bool log, ValueInput<string> port)
        {
            var iterator = scope.Registry.GetEnumerator();
            try
            {
                while (Move(ref iterator))
                {
                    var point = iterator.Current;
                    if (!TryCandidate(scope, point, value, tag, skipDisabled, out var owner)) continue;
                    RequirePort(port, tag ? "GD tag" : "Name");
                    if (!CandidateCurrent(point, owner, value, tag, skipDisabled)) throw new ExpiredLookup();
                    scope.RequirePassive();
                    // List<T>.Enumerator checks its version even after the
                    // final element. Do not return a candidate through a list
                    // mutation caused by hierarchy/IsDisabled callbacks.
                    Move(ref iterator);
                    scope.SetResult(new List<Candidate> { new Candidate(point, owner, point.gameObject) },
                        value, tag, skipDisabled, false, null, iterator);
                    return point;
                }
                if (log) Debug.LogError(tag ? "GD point not found, object tag = " + value :
                    "GD point not found, object name) = " + value);
                RequirePort(port, tag ? "GD tag" : "Name");
                Move(ref iterator);
                scope.SetResult(new List<Candidate>(), value, tag, skipDisabled, false, null, iterator);
                return null;
            }
            finally { iterator.Dispose(); }
        }

        private static List<GameObject> FindAll(Frame scope, string value, bool tag, ValueInput<string> port)
        {
            var result = new List<GameObject>();
            var candidates = new List<Candidate>();
            var iterator = scope.Registry.GetEnumerator();
            try
            {
                while (Move(ref iterator))
                {
                    var point = iterator.Current;
                    if (!TryCandidate(scope, point, value, tag, true, out var owner)) continue;
                    var gameObject = point.gameObject;
                    result.Add(gameObject);
                    candidates.Add(new Candidate(point, owner, gameObject));
                }
                RequirePort(port, tag ? "GD tag" : "Name");
                foreach (var candidate in candidates)
                    if (!CandidateCurrent(candidate.Point, candidate.Owner, value, tag, true)) throw new ExpiredLookup();
                // A later candidate may have reparented an earlier one while
                // its native disabled state was inspected.
                foreach (var candidate in candidates)
                    if (!candidate.PassiveCurrent(value, tag)) throw new ExpiredLookup();
                scope.RequirePassive();
                Move(ref iterator);
                scope.SetResult(candidates, value, tag, true, true, result, iterator);
                return result; // Fresh empty list on a valid no-match query.
            }
            finally { iterator.Dispose(); }
        }

        private static bool TryCandidate(Frame scope, GDPoint point, string value, bool tag,
            bool skipDisabled, out OwnerTrace owner)
        {
            owner = null;
            if (point == null || (tag ? point.gd_tag : point.name) != value) return false;
            owner = new OwnerTrace(point.transform);
            if (owner.Malformed || !ReferenceEquals(owner.Floor, scope.Floor)) return false;
            // Preserve native IsDisabled semantics: it checks inactive ancestor
            // GDPoints, not the point's own activeSelf or activeInHierarchy.
            return (!skipDisabled || !point.IsDisabled()) && point != null && owner.IsCurrent();
        }

        private static bool CandidateCurrent(GDPoint point, OwnerTrace owner, string value, bool tag, bool skipDisabled) =>
            point != null && (tag ? point.gd_tag : point.name) == value && owner.IsCurrent() &&
            (!skipDisabled || !point.IsDisabled()) && point != null &&
            (tag ? point.gd_tag : point.name) == value && owner.ParentsCurrent();

        private static bool Move(ref List<GDPoint>.Enumerator iterator)
        {
            try { return iterator.MoveNext(); }
            catch (InvalidOperationException) { throw new ExpiredLookup(); }
        }

        // A Flow graph the game detached from its owner, while no registered GD
        // point lies on a dungeon floor. Destroying the owner stops and destroys
        // the owner's graph instance, yet its pending callbacks (Talk endings,
        // Wait timers) keep running its nodes, as they do natively. A live graph
        // counts only while it still runs under a destroyed owner.
        private static bool IsDetachedOutsideFloors(FlowNode node)
        {
            try
            {
                Graph graph = node?.graph;
                if (ReferenceEquals(graph, null)) return false;
                if (graph != null)
                {
                    Component graphOwner = graph.agent;
                    if (!graph.isRunning || graph.isPaused || ReferenceEquals(graphOwner, null) || graphOwner != null)
                        return false;
                }
                List<GDPoint> registry = WorldMap.gd_points;
                if (registry == null) return false;
                for (int i = 0; i < registry.Count; i++)
                {
                    GDPoint point = registry[i];
                    if (point == null) continue;
                    var owner = new OwnerTrace(point.transform);
                    if (owner.Malformed || !ReferenceEquals(owner.Floor, null)) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool Online => OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
        private static bool IsThread()
        {
            int current = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, current, 0);
            return expected == 0 || expected == current;
        }

        private sealed class ExpiredLookup : InvalidOperationException { }

        private sealed class Frame
        {
            internal readonly FlowNode Node;
            internal readonly int Depth;
            internal readonly TextureDrawer Floor;
            internal readonly List<GDPoint> Registry = WorldMap.gd_points;
            internal bool IsFloor => !ReferenceEquals(Floor, null);
            // The owner was found and its parents reach the world root with no
            // dungeon floor on the way.
            internal readonly bool TracedOverworld;
            private readonly int thread = Thread.CurrentThread.ManagedThreadId;
            private readonly Graph graph;
            private readonly Port namePort, tagPort, ignorePort;
            private readonly FlowScriptController controller;
            private readonly Transform sourceTransform;
            private readonly OwnerTrace source;
            private readonly object worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly object map, savedRegistry, objects;
            private readonly Transform worldRoot;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly object floorToken, savedFloor, dungeon, drawingToken;
            private readonly DungeonPreset preset;
            private ActorOperationSessionBinding session;
            private LookupProof resultProof;
            private bool expired;

            internal Frame(FlowNode node, Frame parent)
            {
                Node = node; Depth = (parent?.Depth ?? 0) + 1; session = parent?.session;
                save = game?.save; map = save?.map; savedRegistry = save?.dungeons;
                worldRoot = game?.world_root; objects = WorldMap.objs;
                graph = node?.graph;
                controller = node?.graphAgent as FlowScriptController;
                if (controller == null) return;
                sourceTransform = controller.transform;
                source = new OwnerTrace(sourceTransform);
                namePort = node.GetInputPort("Name");
                tagPort = node.GetInputPort("GD tag");
                if (node is Flow_FindGDPoint) ignorePort = node.GetInputPort("Not found is OK");
                Floor = source.Floor;
                TracedOverworld = !IsFloor && !source.Malformed;
                if (!IsFloor || Floor == null) return;
                floorToken = DungeonFloorCallbacks.GetFloorLifetimeToken(Floor);
                preset = Floor.cur_dungeon_preset; savedFloor = Floor.cur_saved_dungeon; dungeon = Floor.cur_dungeon;
                if (!Floor.dungeon_is_loaded_now) drawingToken = DungeonGenerationScope.CaptureDrawingFloor(Floor);
            }

            internal bool TryAdmit()
            {
                RequireCurrent();
                if (!IsFloor) return true;
                if (game == null || save == null || map == null || savedRegistry == null || objects == null ||
                    Registry == null || worldRoot == null || transport == null || !MainGame.game_started) return false;
                var expected = session;
                if (!transport.TryGetStateReceiverSession(out var current) || current == null ||
                    (expected != null && !ReferenceEquals(current, expected))) return false;
                session = current;
                RequireCurrent();
                return true;
            }

            internal void RequireCurrent()
            {
                RequirePassive();
                if (TracedOverworld) return;
                if (!source.IsCurrent()) Fail();
                if (!(namePort is ValueInput<string>) || !(tagPort is ValueInput<string>) ||
                    (Node is Flow_FindGDPoint && !(ignorePort is ValueInput<bool>)) ||
                    !ReferenceEquals(Node.GetInputPort("Name"), namePort) ||
                    !ReferenceEquals(Node.GetInputPort("GD tag"), tagPort) ||
                    (Node is Flow_FindGDPoint && !ReferenceEquals(Node.GetInputPort("Not found is OK"), ignorePort))) Fail();
                RequirePassive();
            }

            internal Port GetCapturedPort(string id) => id == "Name" ? namePort : tagPort;

            internal void SetResult(List<Candidate> candidates, string value, bool tag, bool skipDisabled,
                bool plural, List<GameObject> result, List<GDPoint>.Enumerator iterator) =>
                resultProof = new LookupProof(candidates, value, tag, skipDisabled, plural, result, iterator);

            internal void ValidateResult(object result)
            {
                if (!IsFloor) return;
                if (resultProof == null)
                {
                    if (result != null) Fail(); // Native no-input returns null without querying.
                    return;
                }
                resultProof.Validate(this, result);
            }

            internal void RequirePassive()
            {
                if (expired || thread != Thread.CurrentThread.ManagedThreadId || Node == null ||
                    namePort == null || tagPort == null || !ReferenceEquals(namePort.parent, Node) ||
                    !ReferenceEquals(tagPort.parent, Node) ||
                    (Node is Flow_FindGDPoint && (ignorePort == null || !ReferenceEquals(ignorePort.parent, Node)))) Fail();
                // A graph whose owner was traced to the overworld runs the
                // game's own world lookup whatever state that owner is in, as
                // it does offline: a story graph often looks up its next point
                // after its NPC was moved to the stock point and switched off
                // (Gerry's spawn point in the morgue). Refusing returned no
                // point. Only the owner's state is exempt: the world, the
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
                    !ReferenceEquals(WorldMap.objs, objects) || !ReferenceEquals(WorldMap.gd_points, Registry) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport)) Fail();
                if (IsFloor && (game == null || !MainGame.game_started || save == null || map == null || savedRegistry == null ||
                    worldRoot == null || objects == null || Registry == null || transport == null ||
                    Floor == null || preset == null || savedFloor == null ||
                    (drawingToken == null ? (!Floor.dungeon_is_loaded_now || dungeon == null) :
                        !DungeonGenerationScope.IsDrawingFloorCurrent(Floor, drawingToken)) ||
                    !ReferenceEquals(Floor.cur_dungeon_preset, preset) || !ReferenceEquals(Floor.cur_saved_dungeon, savedFloor) ||
                    !ReferenceEquals(Floor.cur_dungeon, dungeon) || !DungeonFloorCallbacks.IsFloorLifetimeCurrent(Floor, floorToken))) Fail();
                // A pass-through frame may carry an authenticated ancestor's
                // binding, so nesting cannot silently adopt a replacement epoch.
                if (session != null && (transport == null || session.Role !=
                    (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) ||
                    !transport.IsStateReceiverSessionBound(session))) Fail();
            }

            private void Fail() { expired = true; throw new ExpiredLookup(); }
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

        private sealed class Candidate
        {
            internal readonly GDPoint Point;
            internal readonly OwnerTrace Owner;
            internal readonly GameObject GameObject;
            internal Candidate(GDPoint point, OwnerTrace owner, GameObject gameObject)
            { Point = point; Owner = owner; GameObject = gameObject; }
            internal bool PassiveCurrent(string value, bool tag) => Point != null && GameObject != null &&
                (tag ? Point.gd_tag : Point.name) == value && Owner.ParentsCurrent();
        }

        // Retain the enumerator's version and selected identities until after
        // the original getter converts its native result to GameObject(s).
        // No full-world registry copy is needed, including singular lookups.
        private sealed class LookupProof
        {
            private readonly List<Candidate> candidates;
            private readonly string value;
            private readonly bool tag, skipDisabled, plural;
            private readonly List<GameObject> result;
            private List<GDPoint>.Enumerator iterator;
            internal LookupProof(List<Candidate> candidates, string value, bool tag, bool skipDisabled,
                bool plural, List<GameObject> result, List<GDPoint>.Enumerator iterator)
            {
                this.candidates = candidates; this.value = value; this.tag = tag;
                this.skipDisabled = skipDisabled; this.plural = plural; this.result = result; this.iterator = iterator;
            }

            internal void Validate(Frame frame, object returned)
            {
                Move(ref iterator);
                foreach (var candidate in candidates)
                    if (!CandidateCurrent(candidate.Point, candidate.Owner, value, tag, skipDisabled) ||
                        !ReferenceEquals(candidate.Point.gameObject, candidate.GameObject)) throw new ExpiredLookup();
                frame.RequireCurrent();
                // Check every earlier selection again after all native
                // hierarchy/disabled/property inspections have completed.
                foreach (var candidate in candidates)
                    if (!candidate.PassiveCurrent(value, tag)) throw new ExpiredLookup();
                if (plural)
                {
                    if (!ReferenceEquals(returned, result) || result.Count != candidates.Count) throw new ExpiredLookup();
                    for (int i = 0; i < candidates.Count; i++)
                        if (!ReferenceEquals(result[i], candidates[i].GameObject)) throw new ExpiredLookup();
                }
                else if (!ReferenceEquals(returned, candidates.Count == 0 ? null : candidates[0].GameObject))
                    throw new ExpiredLookup();
                frame.RequirePassive();
                Move(ref iterator);
            }
        }
    }
}
