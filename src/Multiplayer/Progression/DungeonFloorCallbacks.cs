using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Main-thread ownership only. These callbacks register existing points; they
    // do not prepare a floor, synchronize actors, or approve dungeon entry.
    internal static class DungeonFloorCallbacks
    {
        private static readonly MethodInfo NativeImport = typeof(TextureDrawer).GetMethod(
            "ImportGDPoints", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        private static ConditionalWeakTable<TextureDrawer, FloorState> floors =
            new ConditionalWeakTable<TextureDrawer, FloorState>();
        private static object worldGeneration = new object();

        internal static GJTimer ScheduleImport(float seconds, GJTimer.VoidDelegate callback)
        {
            if (!Online) return GJTimer.AddTimer(seconds, callback);
            FloorScope scope = null;
            try
            {
                // This is a redirect of one audited native callsite, not a
                // general timer attribution hook or an arbitrary delegate runner.
                var root = callback?.Target as TextureDrawer;
                if (root != null && NativeImport != null && callback.GetInvocationList().Length == 1 &&
                    callback.Method.Equals(NativeImport) && TryCapture(root, out var candidate) &&
                    candidate.HasGeneratedFloor) scope = candidate;
            }
            catch (Exception) { scope = null; }
            bool consumed = false;
            // Keep exactly one native timer: its initialization consumes Unity
            // RNG and its scaled-time/first-frame behavior belongs to vanilla.
            return GJTimer.AddTimer(seconds, () =>
            {
                if (consumed) return;
                consumed = true;
                if (scope != null && scope.TryResumeImport()) ChangePoints(scope, true);
            });
        }

        internal static void InvalidateFloor(TextureDrawer root)
        {
            if (ReferenceEquals(root, null)) return;
            if (floors.TryGetValue(root, out var state)) state.Generation = new object();
            else if (Online) floors.GetValue(root, ignored => new FloorState()).Generation = new object();
            // DestroyTiles calls this before Unity destruction. Remember points
            // auto-registered by native WGO spawning even if the delayed import
            // has not fired yet; their transforms may be unavailable at export.
            if (Online && TryCapture(root, out var scope)) RememberPoints(scope);
        }

        internal static void InvalidateWorld()
        {
            worldGeneration = new object();
            floors = new ConditionalWeakTable<TextureDrawer, FloorState>();
        }

        // Passive lifetime identities shared by other root-owned callbacks.
        // Capturing one is not authentication or permission to load a floor.
        internal static object GetWorldLifetimeToken() => worldGeneration;

        internal static object GetFloorLifetimeToken(TextureDrawer root) => root == null ? null :
            floors.GetValue(root, ignored => new FloorState()).Generation;

        internal static bool IsFloorLifetimeCurrent(TextureDrawer root, object token) =>
            root != null && token != null && floors.TryGetValue(root, out var state) &&
            ReferenceEquals(state.Generation, token);

        internal static bool ImportPoints(TextureDrawer root)
        {
            if (!Online) return true;
            if (TryCapture(root, out var scope) && scope.HasGeneratedFloor && scope.IsCurrent(true))
                ChangePoints(scope, true);
            return false;
        }

        internal static bool ExportPoints(TextureDrawer root)
        {
            if (!Online) return true;
            if (TryCapture(root, out var scope)) ChangePoints(scope, false);
            return false;
        }

        internal static TextureDrawer ResolveRoomRoot(Transform parent)
        {
            if (!Online) return MainGame.me.dungeon_root;
            var root = parent == null ? null : parent.GetComponent<TextureDrawer>();
            if (root == null || !ReferenceEquals(root.transform, parent))
                throw new InvalidOperationException("Dungeon room parent is not its owning TextureDrawer root.");
            return root;
        }

        private static bool Online => OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;

        private static bool TryCapture(TextureDrawer root, out FloorScope scope)
        {
            scope = null;
            try
            {
                if (root == null) return false;
                var candidate = new FloorScope(root, floors.GetValue(root, ignored => new FloorState()));
                // Freeze native identities before this callback-capable session query.
                if (!candidate.HasWorld || !candidate.Transport.TryGetStateReceiverSession(out var session))
                    return false;
                candidate.Session = session;
                if (!candidate.IsCurrent(false)) return false;
                scope = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsOwnedBy(GDPoint point, TextureDrawer root)
        {
            if (point == null || root == null) return false;
            for (Transform cursor = point.transform; cursor != null; cursor = cursor.parent)
            {
                TextureDrawer owner = cursor.GetComponent<TextureDrawer>();
                if (!ReferenceEquals(owner, null)) return ReferenceEquals(owner, root);
            }
            return false;
        }

        private static void ChangePoints(FloorScope scope, bool importing)
        {
            try
            {
                if (!scope.IsCurrent(importing)) return;
                var owned = new HashSet<GDPoint>(PointIdentity.Instance);
                GDPoint[] points = scope.Root.GetComponentsInChildren<GDPoint>(true);
                if (points == null) return;
                foreach (var point in points)
                    if (IsOwnedBy(point, scope.Root)) owned.Add(point);
                // A previously imported point may already have Unity's destroyed
                // fake-null state; its retained managed identity still belongs to
                // this floor. Live points reparented into another floor are spared.
                if (!importing && ReferenceEquals(scope.State.Registry, scope.Registry))
                    foreach (var point in scope.State.Points)
                        if (!ReferenceEquals(point, null) && (point == null || IsOwnedBy(point, scope.Root)))
                            owned.Add(point);
                if (!scope.IsCurrent(importing)) return;

                if (importing)
                {
                    var existing = new HashSet<GDPoint>(scope.Registry, PointIdentity.Instance);
                    // Preserve native hierarchy order for first-match GD-tag
                    // lookups; the set supplies identity membership only.
                    foreach (var point in points)
                        if (owned.Contains(point) && existing.Add(point)) scope.Registry.Add(point);
                    if (!ReferenceEquals(scope.State.Registry, scope.Registry))
                    {
                        scope.State.Points.Clear();
                        scope.State.Registry = scope.Registry;
                    }
                    foreach (var point in owned) scope.State.Points.Add(point);
                }
                else
                {
                    // Vanilla removes only the first occurrence. Remove every
                    // owned reference without touching another floor's points.
                    for (int i = scope.Registry.Count - 1; i >= 0; i--)
                        if (owned.Contains(scope.Registry[i])) scope.Registry.RemoveAt(i);
                    if (ReferenceEquals(scope.State.Registry, scope.Registry))
                    {
                        scope.State.Points.Clear();
                        scope.State.Registry = null;
                    }
                }
            }
            catch (Exception)
            {
                // Never fall through to the singleton-based native path after an
                // online scope/Unity lifetime failure.
            }
        }

        private static void RememberPoints(FloorScope scope)
        {
            try
            {
                var owned = new HashSet<GDPoint>(PointIdentity.Instance);
                var points = scope.Root.GetComponentsInChildren<GDPoint>(true);
                if (points == null) return;
                foreach (var point in points)
                    if (IsOwnedBy(point, scope.Root)) owned.Add(point);
                if (!scope.IsCurrent(false)) return;
                if (!ReferenceEquals(scope.State.Registry, scope.Registry))
                {
                    scope.State.Points.Clear();
                    scope.State.Registry = scope.Registry;
                }
                foreach (var point in owned) scope.State.Points.Add(point);
            }
            catch (Exception) { }
        }

        private sealed class FloorState
        {
            internal object Generation = new object();
            internal List<GDPoint> Registry;
            internal readonly HashSet<GDPoint> Points = new HashSet<GDPoint>(PointIdentity.Instance);
        }

        private sealed class FloorScope
        {
            internal readonly TextureDrawer Root;
            internal readonly FloorState State;
            internal readonly List<GDPoint> Registry;
            internal readonly SteamP2PManager Transport = SteamP2PManager.Instance;
            internal ActorOperationSessionBinding Session;
            private readonly object generation, world = worldGeneration;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly Transform rootTransform, worldRoot;
            private readonly object map, objects, savedRegistry, preset, savedFloor, dungeon;

            internal FloorScope(TextureDrawer root, FloorState state)
            {
                Root = root; State = state; generation = state.Generation;
                save = game?.save; map = save?.map; savedRegistry = save?.dungeons;
                worldRoot = game?.world_root; objects = WorldMap.objs; Registry = WorldMap.gd_points;
                rootTransform = root.transform; preset = root.cur_dungeon_preset;
                savedFloor = root.cur_saved_dungeon; dungeon = root.cur_dungeon;
            }

            internal bool HasWorld => online != null && online.IsOnlineCoopEnabled &&
                game != null && save != null && map != null && objects != null &&
                savedRegistry != null && Registry != null && rootTransform != null &&
                worldRoot != null && Transport != null;

            internal bool HasGeneratedFloor => Root != null && Root.cur_dungeon_preset != null &&
                savedFloor != null && dungeon != null;

            internal bool TryResumeImport()
            {
                try
                {
                    // One fresh owner/account/lobby proof at delayed execution.
                    // Recheck frozen native identities after that callback;
                    // per-point publication checks remain passive.
                    return IsCurrent(true) && Transport.TryGetStateReceiverSession(out var current) &&
                        ReferenceEquals(current, Session) && IsCurrent(true);
                }
                catch (Exception) { return false; }
            }

            internal bool IsCurrent(bool requireLoaded)
            {
                try
                {
                    return HasWorld && Session != null && online.IsHost == host &&
                        Session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                        Root != null && game != null &&
                        rootTransform != null && worldRoot != null && MainGame.game_started &&
                        ReferenceEquals(world, worldGeneration) && ReferenceEquals(generation, State.Generation) &&
                        ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
                        ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                        ReferenceEquals(save.map, map) && ReferenceEquals(game.world_root, worldRoot) &&
                        ReferenceEquals(WorldMap.objs, objects) && ReferenceEquals(WorldMap.gd_points, Registry) &&
                        ReferenceEquals(save.dungeons, savedRegistry) && ReferenceEquals(Root.transform, rootTransform) &&
                        ReferenceEquals(Root.cur_dungeon_preset, preset) && ReferenceEquals(Root.cur_saved_dungeon, savedFloor) &&
                        ReferenceEquals(Root.cur_dungeon, dungeon) &&
                        (!requireLoaded || (Root.dungeon_is_loaded_now && HasGeneratedFloor)) &&
                        ReferenceEquals(SteamP2PManager.Instance, Transport) && Transport.IsStateReceiverSessionBound(Session);
                }
                catch (Exception) { return false; }
            }
        }

        private sealed class PointIdentity : IEqualityComparer<GDPoint>
        {
            internal static readonly PointIdentity Instance = new PointIdentity();
            public bool Equals(GDPoint a, GDPoint b) => ReferenceEquals(a, b);
            public int GetHashCode(GDPoint point) => ReferenceEquals(point, null) ? 0 : RuntimeHelpers.GetHashCode(point);
        }
    }
}
