using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Synchronous generator scratch ownership, not floor/actor authority. The
    // complete DrawTexture lifetime includes RNG-consuming room placement.
    internal static class DungeonGenerationScope
    {
        private const int MatrixLength = 256 * 256;
        private const int MaximumDepth = 32;
        private static Scope active;
        private static PrimaryPermit primary;
        private static object worldGeneration = new object();
        private static int threadId;
        // Keep weak tombstones across world changes: an old completed Dungeon
        // must not fall back to reading a different world's static matrix.
        private static readonly ConditionalWeakTable<Dungeon, MatrixSnapshot> matrices =
            new ConditionalWeakTable<Dungeon, MatrixSnapshot>();

        internal static Scope EnterDraw(TextureDrawer owner)
        {
            if (!NeedsScope) return null;
            CheckThread();
            RequireActive();
            if (owner == null) throw Failure("Dungeon draw has no live owner.");
            for (var cursor = active; cursor != null; cursor = cursor.Parent)
                if (ReferenceEquals(cursor.Owner, owner))
                    throw Failure("A dungeon root cannot be redrawn during its own generation.");
            return Enter(new Scope(active, owner, false, false, null, null));
        }

        internal static Dungeon GenerateForDraw(
            DungeonPreset preset, SavedDungeon saved, bool needLog, TextureDrawer owner)
        {
            if (!NeedsScope) return preset.GenerateDungeon(saved, needLog);
            CheckThread();
            RequireActive();
            if (active == null || active.IsGeneration || !ReferenceEquals(active.Owner, owner) ||
                owner == null || !ReferenceEquals(owner.cur_dungeon_preset, preset) ||
                !ReferenceEquals(owner.cur_saved_dungeon, saved) || primary != null)
                throw Failure("Dungeon generation is not the owning draw's primary call.");
            var permit = new PrimaryPermit(active, preset, saved);
            primary = permit;
            try
            {
                var generated = preset.GenerateDungeon(saved, needLog);
                RequireActive();
                var producer = permit.Generation;
                // Consuming the permit alone does not prove a native result:
                // another prefix may skip the original, or a later postfix may
                // substitute a different Dungeon after our cache capture.
                if (!ReferenceEquals(active, permit.Draw) || producer == null || !producer.Exited ||
                    generated == null || !ReferenceEquals(producer.CompletedResult, generated) ||
                    !matrices.TryGetValue(generated, out var snapshot) ||
                    !ReferenceEquals(snapshot.ProducerToken, producer.ResultToken) || !snapshot.World.IsCurrent())
                    throw Failure("Primary dungeon generation did not return its own completed native result.");
                return generated;
            }
            finally
            {
                // EnterGenerate consumes this before executing native code.
                if (ReferenceEquals(primary, permit)) primary = null;
            }
        }

        internal static Scope EnterGenerate(DungeonPreset preset, SavedDungeon saved)
        {
            if (!NeedsScope) return null;
            CheckThread();
            RequireActive();
            var permit = primary;
            bool isPrimary = permit != null && ReferenceEquals(permit.Draw, active) &&
                ReferenceEquals(permit.Preset, preset) && ReferenceEquals(permit.Saved, saved);
            if (isPrimary) primary = null;
            if (preset == null || saved == null) throw Failure("Dungeon generation has no preset or save row.");
            for (var cursor = active; cursor != null; cursor = cursor.Parent)
            {
                // Native GenerateDungeon writes the winning-attempt count into
                // its input row. Isolating globals cannot make row aliasing safe.
                if (isPrimary && ReferenceEquals(cursor, active)) continue;
                if (ReferenceEquals(cursor.SavedRow, saved))
                    throw Failure("Nested dungeon generation cannot reuse an active save row.");
            }
            var scope = new Scope(active, isPrimary ? active.Owner : null, true, isPrimary, preset, saved);
            if (isPrimary) permit.Generation = scope;
            return Enter(scope);
        }

        internal static void CompleteGenerate(Scope scope, Dungeon generated)
        {
            if (scope == null) return;
            CheckThread();
            RequireTop(scope);
            if (!scope.IsGeneration || scope.Completed)
                throw Failure("Dungeon generation completion was not a single native return.");
            scope.Completed = true;
            if (generated == null) return;
            // This method is called only for __runOriginal normal returns. A
            // capped native attempt still returns a Dungeon; retain that result
            // without claiming it succeeded or modifying its saved RNG count.
            if (!scope.World.Refresh() || !scope.IsCurrent())
                throw Failure("Dungeon generation changed world before completion.");
            if (matrices.TryGetValue(generated, out _))
                throw Failure("Dungeon generation returned an already-owned result.");
            int[] copy = (int[])scope.WorkingMatrix.Clone();
            if (!scope.IsCurrent()) throw Failure("Dungeon matrix ownership changed during capture.");
            matrices.Add(generated, new MatrixSnapshot(scope.World, copy, scope.ResultToken));
            scope.CompletedResult = generated;
        }

        internal static bool TryGetMatrix(Dungeon dungeon, out int[,] matrix)
        {
            matrix = null;
            if (!NeedsScope) return false;
            CheckThread();
            RequireActive();
            if (dungeon == null || !matrices.TryGetValue(dungeon, out var snapshot)) return false;
            if (!snapshot.World.IsCurrent()) throw Failure("Dungeon matrix belongs to an expired world.");
            var result = new int[256, 256];
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++) result[x, y] = snapshot.Values[x + (y << 8)];
            matrix = result;
            return true;
        }

        internal static DungeonStatistics ResolveStatistics()
        {
            if (!NeedsScope) return MainGame.me.dungeon_root.statistics;
            CheckThread();
            RequireActive();
            if (active == null) throw Failure("Dungeon statistics have no generation owner.");
            if (active.Owner == null) return active.DetachedStatistics;
            // DrawTexture legitimately allocates/resets this after entering its
            // scope, so do not freeze the statistics reference at draw entry.
            var statistics = active.Owner.statistics;
            if (statistics == null) throw Failure("Dungeon owner has no statistics instance.");
            return statistics;
        }

        internal static void Exit(Scope scope)
        {
            if (scope == null) return;
            CheckThread();
            if (scope.Exited) return;
            if (!ReferenceEquals(active, scope))
            {
                for (var cursor = active; cursor != null; cursor = cursor.Parent) cursor.Poisoned = true;
                throw Failure("Dungeon generation scopes must exit in reverse entry order.");
            }
            // Cleanup must pop even after scene/session loss, but old scratch
            // must never be installed into a replacement world.
            try
            {
                // The saved scratch belongs to the caller. A refused child
                // admission must not strand its isolated arrays when that
                // caller's exact world/session is still intact.
                if (scope.Previous != null && scope.Parent.World.IsCurrent()) scope.Previous.Restore();
            }
            finally
            {
                if (primary != null && ReferenceEquals(primary.Draw, scope)) primary = null;
                active = scope.Parent;
                scope.Exited = true;
            }
        }

        internal static void InvalidateWorld()
        {
            CheckThread();
            worldGeneration = new object();
            primary = null;
            // Do not clear active: native finally blocks must still unwind it.
        }

        // Room/object Flow can start synchronously during PlaceRooms, before
        // DrawTexture assigns cur_dungeon and its loaded flag. This proves only
        // the exact owning draw lifetime, not completed generation or occupancy.
        internal static object CaptureDrawingFloor(TextureDrawer owner)
        {
            if (owner == null || Thread.CurrentThread.ManagedThreadId != threadId) return null;
            for (var cursor = active; cursor != null; cursor = cursor.Parent)
                if (!cursor.IsGeneration && ReferenceEquals(cursor.Owner, owner))
                    return IsDrawingFloorCurrent(owner, cursor) ? cursor : null;
            return null;
        }

        internal static bool IsDrawingFloorCurrent(TextureDrawer owner, object token)
        {
            var scope = token as Scope;
            if (scope == null || scope.IsGeneration || !ReferenceEquals(scope.Owner, owner) ||
                Thread.CurrentThread.ManagedThreadId != threadId) return false;
            bool present = false;
            for (var cursor = active; cursor != null; cursor = cursor.Parent)
                if (ReferenceEquals(cursor, scope)) { present = true; break; }
            // A nested draw installs different scratch arrays. Its still-live
            // parent remains a valid owner; do not compare global matrices here.
            return present && scope.IsDrawingOwnerCurrent();
        }

        private static bool NeedsScope => active != null ||
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;

        private static Scope Enter(Scope scope)
        {
            if (scope.Depth > MaximumDepth) throw Failure("Dungeon generation nesting exceeded its safety bound.");
            if (!scope.World.HasWorld) throw Failure("Dungeon generation has no live online world.");
            NativeState state = NativeState.Capture();
            // Only nested, non-primary work replaces the scratch. Top-level
            // native poststate (including an exceptional return) is unchanged.
            if (scope.Parent != null && !scope.IsPrimary)
            {
                scope.Previous = state;
                state = NativeState.Empty();
            }
            scope.WorkingMatrix = state.Matrix;
            scope.WorkingClean = state.Clean;
            active = scope;
            try
            {
                if (scope.Previous != null) state.Restore();
                // Install isolated scratch before callback-capable admission,
                // so even pre-seed callbacks cannot consume the parent's RNG.
                if (!scope.World.Refresh() || !scope.IsCurrent())
                    throw Failure("Dungeon generation admission changed its captured world.");
                return scope;
            }
            catch
            {
                Exit(scope);
                throw;
            }
        }

        private static void CheckThread()
        {
            int current = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, current, 0);
            if (expected != 0 && expected != current)
                throw Failure("Dungeon generation scopes are restricted to their Unity thread.");
        }

        private static void RequireActive()
        {
            if (active != null && !active.IsCurrent())
                throw Failure("The active dungeon generation scope is no longer current.");
        }

        private static void RequireTop(Scope scope)
        {
            if (!ReferenceEquals(active, scope) || !scope.IsCurrent())
                throw Failure("Dungeon generation scope is not the live innermost scope.");
        }

        private static InvalidOperationException Failure(string message) => new InvalidOperationException(message);

        internal sealed class Scope
        {
            internal readonly Scope Parent;
            internal readonly TextureDrawer Owner;
            internal readonly bool IsGeneration, IsPrimary;
            internal readonly int Depth;
            internal readonly WorldContext World;
            internal readonly DungeonStatistics DetachedStatistics;
            internal readonly object ResultToken = new object();
            internal Dungeon CompletedResult;
            internal NativeState Previous;
            internal int[] WorkingMatrix, WorkingClean;
            internal bool Completed, Exited, Poisoned;
            private bool drawingExpired;
            private readonly Transform ownerTransform;
            private readonly DungeonPreset preset;
            private readonly SavedDungeon saved;

            internal SavedDungeon SavedRow => IsGeneration ? saved : Owner?.cur_saved_dungeon;

            internal Scope(Scope parent, TextureDrawer owner, bool generation,
                bool primaryGeneration, DungeonPreset preset, SavedDungeon saved)
            {
                Parent = parent; Owner = owner; IsGeneration = generation; IsPrimary = primaryGeneration;
                Depth = (parent?.Depth ?? 0) + 1;
                this.preset = preset; this.saved = saved;
                ownerTransform = owner == null ? null : owner.transform;
                World = new WorldContext(parent?.World.Session);
                if (owner == null) DetachedStatistics = new DungeonStatistics();
            }

            internal bool IsCurrent()
            {
                return !Exited && !Poisoned && World.IsCurrent() &&
                    NativeState.MatricesMatch(WorkingMatrix, WorkingClean) &&
                    (ReferenceEquals(Owner, null) || (Owner != null && ownerTransform != null &&
                        ReferenceEquals(Owner.transform, ownerTransform))) &&
                    (!IsGeneration || preset != null) &&
                    (!IsPrimary || (preset != null && ReferenceEquals(Owner.cur_dungeon_preset, preset) &&
                        ReferenceEquals(Owner.cur_saved_dungeon, saved)));
            }

            internal bool IsDrawingOwnerCurrent()
            {
                if (drawingExpired) return false;
                try
                {
                    if (!Exited && !Poisoned && !IsGeneration && World.IsCurrent() && Owner != null &&
                        ownerTransform != null && ReferenceEquals(Owner.transform, ownerTransform)) return true;
                }
                catch (Exception) { }
                drawingExpired = true;
                return false;
            }
        }

        internal sealed class WorldContext
        {
            internal ActorOperationSessionBinding Session;
            private readonly object generation = worldGeneration;
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save;
            private readonly object map, savedRegistry, objects, points;
            private readonly Transform worldRoot;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private bool expired;

            internal WorldContext(ActorOperationSessionBinding session)
            {
                Session = session;
                save = game?.save; map = save?.map; savedRegistry = save?.dungeons;
                worldRoot = game?.world_root; objects = WorldMap.objs; points = WorldMap.gd_points;
            }

            internal bool HasWorld => online != null && online.IsOnlineCoopEnabled &&
                game != null && MainGame.game_started && save != null && map != null && savedRegistry != null &&
                worldRoot != null && objects != null && points != null && transport != null;

            internal bool Refresh()
            {
                try
                {
                    var expected = Session;
                    if (HasWorld && transport.TryGetStateReceiverSession(out var current) &&
                        (expected == null || ReferenceEquals(expected, current)))
                    {
                        Session = current;
                        if (IsCurrent()) return true;
                    }
                }
                catch (Exception) { }
                expired = true;
                return false;
            }

            internal bool IsCurrent()
            {
                if (expired) return false;
                try
                {
                    if (HasWorld && ReferenceEquals(generation, worldGeneration) &&
                        ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                        ReferenceEquals(save.map, map) && ReferenceEquals(save.dungeons, savedRegistry) &&
                        ReferenceEquals(game.world_root, worldRoot) && ReferenceEquals(WorldMap.objs, objects) &&
                        ReferenceEquals(WorldMap.gd_points, points) && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                        online.IsHost == host && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                        Session != null && Session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                        transport.IsStateReceiverSessionBound(Session)) return true;
                }
                catch (Exception) { }
                expired = true;
                return false;
            }
        }

        internal sealed class NativeState
        {
            private static readonly FieldInfo MatrixField = Field(typeof(Dungeon), "_dunge_matrix", typeof(int[]));
            private static readonly FieldInfo CleanField = Field(typeof(Dungeon), "_clean_matrix", typeof(int[]));
            private static readonly FieldInfo RandomField = Field(typeof(Dungeon), "_rnd_float", typeof(System.Random));
            private static readonly FieldInfo CountField = Field(typeof(Dungeon), "_rnd_float_calls_count", typeof(int));
            private static readonly FieldInfo PatternsField = Field(typeof(DungeonPattern), "_patterns", typeof(List<DungeonPattern>));
            internal readonly int[] Matrix, Clean;
            private readonly System.Random random;
            private readonly int count;
            private readonly List<DungeonPattern> patterns;

            private NativeState(int[] matrix, int[] clean, System.Random random, int count, List<DungeonPattern> patterns)
            {
                Matrix = matrix; Clean = clean; this.random = random; this.count = count; this.patterns = patterns;
            }

            internal static NativeState Capture()
            {
                if (MatrixField == null || CleanField == null || RandomField == null || CountField == null || PatternsField == null)
                    throw Failure("Native dungeon generator fields do not match the audited layout.");
                var matrix = MatrixField.GetValue(null) as int[];
                var clean = CleanField.GetValue(null) as int[];
                if (matrix == null || clean == null || matrix.Length != MatrixLength || clean.Length != MatrixLength ||
                    ReferenceEquals(matrix, clean)) throw Failure("Native dungeon matrices have an unsupported layout.");
                return new NativeState(matrix, clean, (System.Random)RandomField.GetValue(null),
                    (int)CountField.GetValue(null), (List<DungeonPattern>)PatternsField.GetValue(null));
            }

            internal static NativeState Empty() => new NativeState(new int[MatrixLength], new int[MatrixLength], null, 0, null);

            internal static bool MatricesMatch(int[] matrix, int[] clean) => MatrixField != null && CleanField != null &&
                ReferenceEquals(MatrixField.GetValue(null), matrix) && ReferenceEquals(CleanField.GetValue(null), clean);

            internal void Restore()
            {
                MatrixField.SetValue(null, Matrix); CleanField.SetValue(null, Clean);
                RandomField.SetValue(null, random); CountField.SetValue(null, count); PatternsField.SetValue(null, patterns);
            }

            private static FieldInfo Field(Type type, string name, Type valueType)
            {
                var field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                return field != null && field.FieldType == valueType && !field.IsInitOnly ? field : null;
            }
        }

        private sealed class PrimaryPermit
        {
            internal readonly Scope Draw;
            internal readonly DungeonPreset Preset;
            internal readonly SavedDungeon Saved;
            internal Scope Generation;
            internal PrimaryPermit(Scope draw, DungeonPreset preset, SavedDungeon saved)
            { Draw = draw; Preset = preset; Saved = saved; }
        }

        private sealed class MatrixSnapshot
        {
            internal readonly WorldContext World;
            internal readonly int[] Values;
            internal readonly object ProducerToken;
            internal MatrixSnapshot(WorldContext world, int[] values, object producerToken)
            { World = world; Values = values; ProducerToken = producerToken; }
        }
    }
}
