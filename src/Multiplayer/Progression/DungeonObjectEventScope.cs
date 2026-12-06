using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Only the five audited ProjectileObject EventDefinition.Invoke callsites
    // enter this scope. It assigns effect parents, not damage/spawn authority.
    internal static class DungeonObjectEventScope
    {
        private static EventScope active;
        private static int threadId;

        internal static Action Invoke(EventDefinition definition, Vector2 pos, Animator animator,
            Action dlg, WorldGameObject target, out bool wait, ProjectileObject source)
        {
            if (active == null && !Online) return definition.Invoke(pos, animator, dlg, target, out wait);
            wait = false;
            if (!IsThread() || (active != null && !active.IsWorldCurrent())) return null;
            var parent = active;
            EventScope scope;
            try
            {
                // Freeze source hierarchy before SetTrigger, session queries or
                // the native completion delegate (which may destroy the source).
                scope = new EventScope(source, parent?.Session);
                if (!scope.HasOwnership || !scope.Refresh(true) || !ReferenceEquals(active, parent) ||
                    (parent != null && !parent.IsWorldCurrent())) return null;
            }
            catch (Exception) { return null; }

            active = scope;
            try
            {
                Action callback = definition.Invoke(pos, animator, () =>
                {
                    // This guard is supplied even for a null original dlg:
                    // native completion invokes it before spawn/drop/target work.
                    if (!ReferenceEquals(active, scope) ||
                        (!scope.Executing && !scope.TryBeginCompletion())) throw new ExpiredEvent();
                    if (dlg != null) dlg();
                    // DoDestroy is intentionally first in several native
                    // completions. Do not require a live source after it.
                    if (!scope.IsWorldCurrent()) throw new ExpiredEvent();
                }, target, out wait);
                if (callback == null) return null;
                return () =>
                {
                    if (!scope.TryBeginCompletion()) return;
                    var previous = active;
                    // Do not run an old callback through a torn-down enclosing
                    // event, even when a new world is otherwise available.
                    if (previous != null && !previous.IsWorldCurrent())
                    { scope.Executing = false; return; }
                    active = scope;
                    try { callback(); }
                    catch (ExpiredEvent) { }
                    finally { scope.Executing = false; active = previous; }
                };
            }
            catch (ExpiredEvent) { wait = false; return null; }
            finally { scope.Executing = false; active = parent; }
        }

        internal static Transform ResolveSpawnParent()
        {
            if (active == null)
            {
                if (Online) throw new InvalidOperationException("Projectile effect has no captured source owner.");
                return MainGame.me.dungeon_root.dungeon_is_loaded_now ?
                    MainGame.me.dungeon_root.transform : MainGame.me.world_root;
            }
            ValidateCompletion();
            return active.SpawnParent;
        }

        internal static void ValidateCompletion()
        {
            if (active == null)
            {
                if (Online) throw new InvalidOperationException("Projectile completion has no captured source owner.");
                return;
            }
            // Native spawning, logging and resource construction can reenter
            // the world. Each subsequent native effect rechecks this scope.
            if (!IsThread() || !active.Executing || !active.IsWorldCurrent()) throw new ExpiredEvent();
        }

        private static bool Online => OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;

        private static bool IsThread()
        {
            int current = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, current, 0);
            return expected == 0 || expected == current;
        }

        private sealed class ExpiredEvent : InvalidOperationException { }

        private sealed class EventScope
        {
            private const int MaximumParents = 256;
            private readonly int originatingThread = Thread.CurrentThread.ManagedThreadId;
            private readonly object worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly object map, savedRegistry, objects, points;
            private readonly Transform worldRoot;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly ProjectileObject source;
            private readonly Transform sourceTransform;
            private readonly List<Ancestor> ancestry = new List<Ancestor>();
            private readonly TextureDrawer floor;
            private readonly object floorToken, savedFloor, dungeon;
            private readonly DungeonPreset preset;
            private ActorOperationSessionBinding session;
            private bool expired;
            private int consumed;

            internal readonly Transform SpawnParent;
            internal readonly bool HasOwnership;
            internal bool Executing;
            internal ActorOperationSessionBinding Session => session;

            internal EventScope(ProjectileObject source, ActorOperationSessionBinding expectedSession)
            {
                this.source = source;
                session = expectedSession;
                save = game?.save; map = save?.map; savedRegistry = save?.dungeons;
                worldRoot = game?.world_root; objects = WorldMap.objs; points = WorldMap.gd_points;
                if (source == null || worldRoot == null) return;
                sourceTransform = source.transform;
                for (Transform cursor = sourceTransform; cursor != null && ancestry.Count < MaximumParents;)
                {
                    Transform parent = cursor.parent;
                    var candidate = cursor.GetComponent<TextureDrawer>();
                    ancestry.Add(new Ancestor(cursor, parent, candidate));
                    // A destroyed inner drawer is not permission to escape to
                    // an outer root or the overworld through Unity fake-null.
                    if (!ReferenceEquals(candidate, null))
                    {
                        if (candidate == null || !ReferenceEquals(candidate.transform, cursor)) return;
                        floor = candidate; SpawnParent = cursor;
                        floorToken = DungeonFloorCallbacks.GetFloorLifetimeToken(floor);
                        preset = floor.cur_dungeon_preset; savedFloor = floor.cur_saved_dungeon;
                        dungeon = floor.cur_dungeon;
                        HasOwnership = true;
                        return;
                    }
                    if (ReferenceEquals(cursor, worldRoot))
                    { SpawnParent = worldRoot; HasOwnership = true; return; }
                    cursor = parent;
                }
            }

            internal bool TryBeginCompletion()
            {
                // Consume before auth/native callbacks, including rejected or
                // throwing completions, so animation reentry cannot duplicate it.
                if (Interlocked.CompareExchange(ref consumed, 1, 0) != 0 ||
                    originatingThread != Thread.CurrentThread.ManagedThreadId || !Refresh(true)) return false;
                Executing = true;
                return true;
            }

            internal bool Refresh(bool requireSource)
            {
                try
                {
                    if (!NativeCurrent() || (requireSource && !SourceCurrent())) return Reject();
                    var expected = session;
                    if (!transport.TryGetStateReceiverSession(out var current) ||
                        (expected != null && !ReferenceEquals(current, expected))) return Reject();
                    session = current;
                    // Source ownership and native world were frozen before the
                    // query; recheck after callback-capable hierarchy traversal.
                    return (!requireSource || SourceCurrent()) && IsWorldCurrent() || Reject();
                }
                catch (Exception) { return Reject(); }
            }

            internal bool IsWorldCurrent()
            {
                try
                {
                    return NativeCurrent() && session != null &&
                        session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                        transport.IsStateReceiverSessionBound(session) || Reject();
                }
                catch (Exception) { return Reject(); }
            }

            private bool NativeCurrent()
            {
                return !expired && originatingThread == Thread.CurrentThread.ManagedThreadId && HasOwnership &&
                    game != null && save != null && map != null && savedRegistry != null && objects != null && points != null &&
                    worldRoot != null && SpawnParent != null && MainGame.game_started &&
                    ReferenceEquals(worldToken, DungeonFloorCallbacks.GetWorldLifetimeToken()) &&
                    ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                    ReferenceEquals(save.map, map) && ReferenceEquals(save.dungeons, savedRegistry) &&
                    ReferenceEquals(game.world_root, worldRoot) && ReferenceEquals(WorldMap.objs, objects) &&
                    ReferenceEquals(WorldMap.gd_points, points) && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    online != null && online.IsOnlineCoopEnabled && online.IsHost == host &&
                    transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    (ReferenceEquals(floor, null) || (floor != null && floor.dungeon_is_loaded_now &&
                        ReferenceEquals(floor.transform, SpawnParent) && preset != null && savedFloor != null && dungeon != null &&
                        ReferenceEquals(floor.cur_dungeon_preset, preset) && ReferenceEquals(floor.cur_saved_dungeon, savedFloor) &&
                        ReferenceEquals(floor.cur_dungeon, dungeon) && DungeonFloorCallbacks.IsFloorLifetimeCurrent(floor, floorToken)));
            }

            private bool SourceCurrent()
            {
                if (source == null || sourceTransform == null || !ReferenceEquals(source.transform, sourceTransform)) return false;
                foreach (var ancestor in ancestry)
                    if (ancestor.Transform == null || !ReferenceEquals(ancestor.Transform.parent, ancestor.Parent) ||
                        !ReferenceEquals(ancestor.Transform.GetComponent<TextureDrawer>(), ancestor.Floor)) return false;
                // Component inspection above is a native boundary. A callback
                // may have changed an earlier link after it was inspected.
                foreach (var ancestor in ancestry)
                    if (ancestor.Transform == null || !ReferenceEquals(ancestor.Transform.parent, ancestor.Parent)) return false;
                return true;
            }

            private bool Reject() { expired = true; return false; }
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
