using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Resolves an inbound native WGO ID against the current complete WorldMap
    /// list. The ordinary WGORegistry intentionally remains a smaller active
    /// cache for unrelated callers. This index is invalidated at every native
    /// list mutation boundary and is rebuilt lazily on the next admitted lookup.
    /// </summary>
    internal static class NativeWgoIdResolver
    {
        internal sealed class IndexedTarget
        {
            internal WorldGameObject Target;
            internal string ObjId;
            internal string CustomTag;
            internal long TargetGeneration;
        }

        internal sealed class Index
        {
            internal MainGame Game;
            internal GameSave Save;
            internal World World;
            internal UnityEngine.Transform WorldRoot;
            internal List<WorldGameObject> Objects;
            internal int MutationVersion;
            internal long FullResetGeneration;
            internal long Generation;
            internal readonly Dictionary<long, IndexedTarget> ByUniqueId =
                new Dictionary<long, IndexedTarget>();
            internal readonly HashSet<long> AmbiguousUniqueIds =
                new HashSet<long>();
        }

        internal readonly struct Binding
        {
            internal readonly Index index;
            internal readonly long UniqueId;
            internal readonly WorldGameObject Target;
            internal readonly string ObjId;
            internal readonly string CustomTag;
            internal readonly long IndexGeneration;
            internal readonly long TargetGeneration;
            internal readonly long FullResetGeneration;

            internal Binding(Index exactIndex, IndexedTarget entry)
            {
                index = exactIndex;
                UniqueId = entry.Target.unique_id;
                Target = entry.Target;
                ObjId = entry.ObjId;
                CustomTag = entry.CustomTag;
                IndexGeneration = exactIndex.Generation;
                TargetGeneration = entry.TargetGeneration;
                FullResetGeneration = exactIndex.FullResetGeneration;
            }
        }

        internal readonly struct MutationObservation
        {
            internal readonly int Count;
            internal readonly long UniqueId;
            internal readonly WorldGameObject Target;
            internal readonly string ObjId;
            internal readonly string CustomTag;

            internal MutationObservation(int count, long uniqueId, WorldGameObject target,
                string objId, string customTag)
            {
                Count = count;
                UniqueId = uniqueId;
                Target = target;
                ObjId = objId;
                CustomTag = customTag;
            }
        }

        private sealed class TargetStamp
        {
            internal long Generation;
        }

        private static Index currentIndex;
        private static int mutationVersion;
        private static long nextIndexGeneration;
        private static long fullResetGeneration;
        private static readonly ConditionalWeakTable<WorldGameObject, TargetStamp> targetStamps =
            new ConditionalWeakTable<WorldGameObject, TargetStamp>();

        internal static bool TryResolveExact(
            long uniqueId,
            string objId,
            string customTag,
            out WorldGameObject target,
            out Binding binding) =>
            TryResolveExact(uniqueId, objId, customTag, requireCustomTag: true,
                out target, out binding);

        internal static bool TryResolveExactWithoutCustomTag(
            long uniqueId,
            string objId,
            out WorldGameObject target,
            out Binding binding) =>
            TryResolveExact(uniqueId, objId, null, requireCustomTag: false,
                out target, out binding);

        internal static bool TryResolveExact(
            long uniqueId,
            string objId,
            string customTag,
            bool requireCustomTag,
            out WorldGameObject target,
            out Binding binding)
        {
            target = null;
            binding = default(Binding);
            if (uniqueId <= 0L || !TryGetCurrentIndex(out Index index) ||
                index.AmbiguousUniqueIds.Contains(uniqueId) ||
                !index.ByUniqueId.TryGetValue(uniqueId, out IndexedTarget entry) ||
                !MatchesDeclaredIdentity(entry, uniqueId, objId, customTag,
                    requireCustomTag))
            {
                return false;
            }

            target = entry.Target;
            binding = new Binding(index, entry);
            return true;
        }

        /// <summary>
        /// Refreshes a previously bound target by exact native ID. A same-ID
        /// successor is never substituted for the previous object reference.
        /// A moved NPC remains the same target because position is not identity.
        /// </summary>
        internal static bool TryRefreshBinding(Binding previous, out Binding current)
        {
            current = default(Binding);
            if (previous.Target == null || previous.UniqueId <= 0L ||
                previous.index == null ||
                previous.FullResetGeneration != fullResetGeneration ||
                previous.TargetGeneration != GetTargetGeneration(previous.Target) ||
                !TryCaptureContext(out MainGame game, out GameSave save,
                    out World world, out UnityEngine.Transform worldRoot,
                    out List<WorldGameObject> objects) ||
                !ReferenceEquals(previous.index.Game, game) ||
                !ReferenceEquals(previous.index.Save, save) ||
                !ReferenceEquals(previous.index.World, world) ||
                !ReferenceEquals(previous.index.WorldRoot, worldRoot) ||
                !ReferenceEquals(previous.index.Objects, objects) ||
                !TryGetCurrentIndex(out Index index) ||
                index.AmbiguousUniqueIds.Contains(previous.UniqueId) ||
                !index.ByUniqueId.TryGetValue(previous.UniqueId, out IndexedTarget entry) ||
                entry.TargetGeneration != previous.TargetGeneration ||
                !ReferenceEquals(entry.Target, previous.Target) ||
                !string.Equals(entry.ObjId, previous.ObjId, StringComparison.Ordinal) ||
                !string.Equals(entry.CustomTag, previous.CustomTag, StringComparison.Ordinal) ||
                !MatchesLiveTarget(entry.Target, previous.UniqueId,
                    previous.ObjId, previous.CustomTag, requireCustomTag: true))
            {
                return false;
            }

            current = new Binding(index, entry);
            return true;
        }

        internal static bool TryBindCurrentTarget(
            WorldGameObject expectedTarget,
            out Binding binding)
        {
            binding = default(Binding);
            return expectedTarget != null && expectedTarget.unique_id > 0L &&
                TryResolveExact(expectedTarget.unique_id, expectedTarget.obj_id,
                    expectedTarget.custom_tag, out WorldGameObject target,
                    out binding) && ReferenceEquals(target, expectedTarget);
        }

        internal static bool IsCurrentTarget(Binding binding, WorldGameObject expectedTarget)
        {
            return expectedTarget != null && ReferenceEquals(binding.Target, expectedTarget) &&
                TryRefreshBinding(binding, out Binding refreshed) &&
                ReferenceEquals(refreshed.Target, expectedTarget);
        }

        internal static MutationObservation ObserveMutation(WorldGameObject target = null)
        {
            List<WorldGameObject> objects = WorldMap.objs;
            bool hasTarget = !ReferenceEquals(target, null);
            return new MutationObservation(objects?.Count ?? -1,
                hasTarget ? target.unique_id : 0L,
                hasTarget ? target : null,
                hasTarget ? target.obj_id ?? string.Empty : string.Empty,
                hasTarget ? target.custom_tag ?? string.Empty : string.Empty);
        }

        internal static void CompleteMutation(MutationObservation before,
            WorldGameObject target = null)
        {
            List<WorldGameObject> objects = WorldMap.objs;
            int afterCount = objects?.Count ?? -1;
            bool hasTarget = !ReferenceEquals(target, null);
            long afterUniqueId = hasTarget ? target.unique_id : 0L;
            string afterObjId = hasTarget ? target.obj_id ?? string.Empty : string.Empty;
            string afterCustomTag = hasTarget ? target.custom_tag ?? string.Empty : string.Empty;
            bool membershipChanged = afterCount != before.Count ||
                afterUniqueId != before.UniqueId;
            bool identityChanged =
                !string.Equals(afterObjId, before.ObjId, StringComparison.Ordinal) ||
                !string.Equals(afterCustomTag, before.CustomTag, StringComparison.Ordinal);
            if (membershipChanged)
            {
                AdvanceTargetGeneration(before.Target);
                if (!ReferenceEquals(before.Target, target))
                    AdvanceTargetGeneration(target);
                Invalidate();
            }
            else if (identityChanged)
            {
                RecordTargetIdentityTransition(target);
            }
        }

        /// <summary>
        /// Assigns the native WGO tag and retires only bindings to this exact
        /// object when its declared identity changes. When the live index already
        /// contains that object, update its identity row in place so unrelated
        /// targets and the complete-world index remain current.
        /// </summary>
        internal static void AssignCustomTag(WorldGameObject target, string customTag)
        {
            if (ReferenceEquals(target, null))
                return;

            string previous = target.custom_tag ?? string.Empty;
            target.custom_tag = customTag;
            string current = target.custom_tag ?? string.Empty;
            if (!string.Equals(previous, current, StringComparison.Ordinal))
                RecordTargetIdentityTransition(target);
        }

        private static void RecordTargetIdentityTransition(WorldGameObject target)
        {
            if (ReferenceEquals(target, null))
                return;

            AdvanceTargetGeneration(target);
            Index cached = currentIndex;
            if (cached == null || cached.MutationVersion != mutationVersion ||
                cached.FullResetGeneration != fullResetGeneration ||
                !ReferenceEquals(cached.Objects, WorldMap.objs) ||
                target.unique_id <= 0L ||
                !cached.ByUniqueId.TryGetValue(target.unique_id,
                    out IndexedTarget entry) ||
                !ReferenceEquals(entry.Target, target))
            {
                return;
            }

            entry.ObjId = target.obj_id ?? string.Empty;
            entry.CustomTag = target.custom_tag ?? string.Empty;
            entry.TargetGeneration = GetTargetGeneration(target);
        }

        internal static void CompleteTargetsMutation(MutationObservation before,
            List<WorldGameObject> affectedTargets)
        {
            List<WorldGameObject> objects = WorldMap.objs;
            if ((objects?.Count ?? -1) == before.Count)
                return;
            if (affectedTargets != null)
                for (int i = 0; i < affectedTargets.Count; i++)
                    AdvanceTargetGeneration(affectedTargets[i]);
            Invalidate();
        }

        internal static void Invalidate()
        {
            unchecked { mutationVersion++; }
            currentIndex = null;
        }

        internal static void InvalidateWorldReset()
        {
            unchecked { fullResetGeneration++; }
            Invalidate();
        }

        private static long GetTargetGeneration(WorldGameObject target)
        {
            if (ReferenceEquals(target, null)) return 0L;
            return targetStamps.TryGetValue(target, out TargetStamp stamp)
                ? stamp.Generation
                : 0L;
        }

        private static void AdvanceTargetGeneration(WorldGameObject target)
        {
            if (ReferenceEquals(target, null)) return;
            TargetStamp stamp = targetStamps.GetValue(target, _ => new TargetStamp());
            unchecked { stamp.Generation++; }
        }

        private static bool MatchesDeclaredIdentity(
            IndexedTarget entry,
            long uniqueId,
            string objId,
            string customTag,
            bool requireCustomTag)
        {
            return entry != null && entry.Target != null &&
                MatchesLiveTarget(entry.Target, uniqueId, objId, customTag,
                    requireCustomTag) &&
                string.Equals(entry.ObjId, objId ?? string.Empty, StringComparison.Ordinal) &&
                (!requireCustomTag || string.Equals(entry.CustomTag,
                    customTag ?? string.Empty, StringComparison.Ordinal));
        }

        private static bool MatchesLiveTarget(
            WorldGameObject target,
            long uniqueId,
            string objId,
            string customTag,
            bool requireCustomTag)
        {
            return target != null && !target.is_removed && target.unique_id == uniqueId &&
                target.transform != null &&
                string.Equals(target.obj_id ?? string.Empty, objId ?? string.Empty,
                    StringComparison.Ordinal) &&
                (!requireCustomTag || string.Equals(target.custom_tag ?? string.Empty,
                    customTag ?? string.Empty, StringComparison.Ordinal));
        }

        private static bool TryGetCurrentIndex(out Index index)
        {
            index = null;
            if (!TryCaptureContext(out MainGame game, out GameSave save,
                    out World world, out UnityEngine.Transform worldRoot,
                    out List<WorldGameObject> objects))
            {
                return false;
            }

            Index cached = currentIndex;
            if (cached != null && cached.MutationVersion == mutationVersion &&
                cached.FullResetGeneration == fullResetGeneration &&
                ReferenceEquals(cached.Game, game) && ReferenceEquals(cached.Save, save) &&
                ReferenceEquals(cached.World, world) &&
                ReferenceEquals(cached.WorldRoot, worldRoot) &&
                ReferenceEquals(cached.Objects, objects))
            {
                index = cached;
                return true;
            }

            int capturedMutationVersion = mutationVersion;
            var rebuilt = new Index
            {
                Game = game,
                Save = save,
                World = world,
                WorldRoot = worldRoot,
                Objects = objects,
                MutationVersion = capturedMutationVersion,
                FullResetGeneration = fullResetGeneration
            };
            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject candidate = objects[i];
                if (candidate == null || candidate.unique_id <= 0L)
                    continue;

                long id = candidate.unique_id;
                if (rebuilt.AmbiguousUniqueIds.Contains(id))
                    continue;
                if (rebuilt.ByUniqueId.ContainsKey(id))
                {
                    rebuilt.ByUniqueId.Remove(id);
                    rebuilt.AmbiguousUniqueIds.Add(id);
                    continue;
                }

                rebuilt.ByUniqueId.Add(id, new IndexedTarget
                {
                    Target = candidate,
                    ObjId = candidate.obj_id ?? string.Empty,
                    CustomTag = candidate.custom_tag ?? string.Empty,
                    TargetGeneration = GetTargetGeneration(candidate)
                });
            }

            if (capturedMutationVersion != mutationVersion ||
                !IsSameContext(game, save, world, worldRoot, objects))
            {
                return false;
            }

            unchecked
            {
                nextIndexGeneration++;
                if (nextIndexGeneration == 0L) nextIndexGeneration++;
            }
            rebuilt.Generation = nextIndexGeneration;
            currentIndex = rebuilt;
            index = rebuilt;
            return true;
        }

        private static bool TryCaptureContext(
            out MainGame game,
            out GameSave save,
            out World world,
            out UnityEngine.Transform worldRoot,
            out List<WorldGameObject> objects)
        {
            game = null;
            save = null;
            world = null;
            worldRoot = null;
            objects = null;
            if (!MainGame.game_started)
                return false;

            game = MainGame.me;
            if (game == null || game.save == null || game.world == null ||
                game.world_root == null)
            {
                return false;
            }

            save = game.save;
            world = game.world;
            worldRoot = game.world_root;
            objects = WorldMap.objs;
            return objects != null && IsSameContext(game, save, world, worldRoot, objects);
        }

        private static bool IsSameContext(
            MainGame game,
            GameSave save,
            World world,
            UnityEngine.Transform worldRoot,
            List<WorldGameObject> objects)
        {
            return MainGame.game_started && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game?.save, save) && ReferenceEquals(game?.world, world) &&
                ReferenceEquals(game?.world_root, worldRoot) &&
                ReferenceEquals(WorldMap.objs, objects);
        }
    }

    /// <summary>Invalidates exact-ID lookups when the native complete WGO list changes.</summary>
    [HarmonyPatch]
    internal static class NativeWgoIdResolverWorldMapPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), "SetObject", new[] { typeof(string) })]
        [HarmonyPrefix]
        private static void SetObject_Prefix(WorldGameObject __instance,
            out NativeWgoIdResolver.MutationObservation __state) =>
            __state = NativeWgoIdResolver.ObserveMutation(__instance);

        [HarmonyPatch(typeof(WorldGameObject), "SetObject", new[] { typeof(string) })]
        [HarmonyPostfix]
        private static void SetObject_Postfix(WorldGameObject __instance,
            NativeWgoIdResolver.MutationObservation __state) =>
            NativeWgoIdResolver.CompleteMutation(__state, __instance);

        [HarmonyPatch(typeof(WorldMap), "ClearWGOsList")]
        [HarmonyPrefix]
        private static void ClearWGOsList_Prefix() => NativeWgoIdResolver.InvalidateWorldReset();

        [HarmonyPatch(typeof(WorldMap), "RescanWGOsList")]
        [HarmonyPostfix]
        private static void RescanWGOsList_Postfix() => NativeWgoIdResolver.Invalidate();

        [HarmonyPatch(typeof(WorldMap), "OnAddNewWGO")]
        [HarmonyPrefix]
        private static void OnAddNewWGO_Prefix(WorldGameObject wgo,
            out NativeWgoIdResolver.MutationObservation __state) =>
            __state = NativeWgoIdResolver.ObserveMutation(wgo);

        [HarmonyPatch(typeof(WorldMap), "OnAddNewWGO")]
        [HarmonyPostfix]
        private static void OnAddNewWGO_Postfix(WorldGameObject wgo,
            NativeWgoIdResolver.MutationObservation __state) =>
            NativeWgoIdResolver.CompleteMutation(__state, wgo);

        [HarmonyPatch(typeof(WorldMap), "OnDestroyWGO")]
        [HarmonyPrefix]
        private static void OnDestroyWGO_Prefix(WorldGameObject wgo,
            out NativeWgoIdResolver.MutationObservation __state) =>
            __state = NativeWgoIdResolver.ObserveMutation(wgo);

        [HarmonyPatch(typeof(WorldMap), "OnDestroyWGO")]
        [HarmonyPostfix]
        private static void OnDestroyWGO_Postfix(WorldGameObject wgo,
            NativeWgoIdResolver.MutationObservation __state) =>
            NativeWgoIdResolver.CompleteMutation(__state, wgo);

        [HarmonyPatch(typeof(WorldMap), "ImportWGOsList")]
        [HarmonyPrefix]
        private static void ImportWGOsList_Prefix(List<WorldGameObject> wgo_list,
            out NativeWgoIdResolver.MutationObservation __state) =>
            __state = NativeWgoIdResolver.ObserveMutation();

        [HarmonyPatch(typeof(WorldMap), "ImportWGOsList")]
        [HarmonyPostfix]
        private static void ImportWGOsList_Postfix(List<WorldGameObject> wgo_list,
            NativeWgoIdResolver.MutationObservation __state) =>
            NativeWgoIdResolver.CompleteTargetsMutation(__state, wgo_list);

        [HarmonyPatch(typeof(WorldMap), "ExportWGOsList")]
        [HarmonyPrefix]
        private static void ExportWGOsList_Prefix(List<WorldGameObject> wgo_list,
            out NativeWgoIdResolver.MutationObservation __state) =>
            __state = NativeWgoIdResolver.ObserveMutation();

        [HarmonyPatch(typeof(WorldMap), "ExportWGOsList")]
        [HarmonyPostfix]
        private static void ExportWGOsList_Postfix(List<WorldGameObject> wgo_list,
            NativeWgoIdResolver.MutationObservation __state) =>
            NativeWgoIdResolver.CompleteTargetsMutation(__state, wgo_list);

        [HarmonyPatch(typeof(WorldMap), "GetWorldGameObjectByComparator")]
        [HarmonyPrefix]
        private static void GetWorldGameObjectByComparator_Prefix(out int __state) =>
            __state = WorldMap.objs?.Count ?? -1;

        [HarmonyPatch(typeof(WorldMap), "GetWorldGameObjectByComparator")]
        [HarmonyPostfix]
        private static void GetWorldGameObjectByComparator_Postfix(int __state)
        {
            if ((WorldMap.objs?.Count ?? -1) != __state)
                NativeWgoIdResolver.Invalidate();
        }
    }
}
