using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>Guard the actual native drop capture/spawn and saved GD-point setters.
    /// Batch preflight prevents a bad later row from partially installing earlier rows.
    /// Native callbacks may already have effects; retirement stops subsequent writes,
    /// not rollback of a prefab or SetActive that already executed.</summary>
    [HarmonyPatch]
    public static class SavedWorldRecordPatches
    {
        [ThreadStatic] private static bool dropsBusy;
        [ThreadStatic] private static PointScope pointScope;

        private static InvalidDataException Refused(string error)
            => new InvalidDataException("Online saved-world record boundary refused: " + error);

        private sealed class SaveLifetime
        {
            private readonly GameSave save;
            private readonly SerializableGameMap map;
            private readonly CampaignMapManifestPatches.MapOperationScope lifetime;
            internal SaveLifetime(GameSave save)
            {
                this.save = save;
                map = save?.map;
                lifetime = new CampaignMapManifestPatches.MapOperationScope(map);
            }
            internal bool IsCurrent() => save != null && ReferenceEquals(save.map, map) && lifetime.IsCurrent();
        }

        [HarmonyPatch(typeof(DropsList), "ToGameSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool CaptureDrops_Prefix(DropsList __instance, GameSave save)
        {
            if (dropsBusy) throw Refused("reentrant drop capture/install");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            dropsBusy = true;
            try
            {
                if (save == null || __instance == null || __instance.drops == null ||
                    __instance.drops.Count > SavedWorldRecordBoundary.MaxRecords ||
                    !CampaignSaveFieldBoundary.EnsureCoverage(save)) throw Refused("drop capture source is unavailable");
                var lifetime = new SaveLifetime(save);
                var source = __instance.drops;
                var snapshot = source.ToArray();
                var original = save.drops;
                var staged = new List<GameSave.SavedDropItem>(snapshot.Length);
                foreach (var drop in snapshot)
                {
                    if (drop == null) throw Refused("drop capture source disappeared");
                    staged.Add(new GameSave.SavedDropItem
                    { pos = drop.transform.position, res = drop.res, zone_id = drop.zone_id });
                }
                if (!SavedWorldRecordBoundary.TryValidateDrops(staged, out string error)) throw Refused(error);
                if (!lifetime.IsCurrent() || !ReferenceEquals(save.drops, original) ||
                    !ReferenceEquals(__instance.drops, source) || source.Count != snapshot.Length)
                    throw Refused("drop capture was superseded");
                for (int i = 0; i < snapshot.Length; i++)
                    if (!ReferenceEquals(source[i], snapshot[i]) || snapshot[i] == null ||
                        !ReferenceEquals(snapshot[i].res, staged[i].res) || snapshot[i].zone_id != staged[i].zone_id ||
                        snapshot[i].transform.position != staged[i].pos)
                        throw Refused("drop source changed during capture");
                // No native callbacks between the final checks and this publication.
                save.drops = staged;
                return false;
            }
            finally { dropsBusy = false; }
        }

        [HarmonyPatch(typeof(DropsList), "FromGameSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool RestoreDrops_Prefix(GameSave save)
        {
            if (dropsBusy) throw Refused("reentrant drop capture/install");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return true;
            if (save == null) return false; // Native explicitly permits an absent legacy save/list.
            dropsBusy = true;
            try
            {
                if (!CampaignSaveFieldBoundary.EnsureCoverage(save) ||
                    !SavedWorldRecordBoundary.TryValidateDrops(save.drops, out string error))
                    throw Refused("drop install has unclassified or malformed records");
                var lifetime = new SaveLifetime(save);
                var source = save.drops;
                if (source == null) return false;
                var records = source.ToArray();
                // Every game in the session loads the same save, so each one restores the same saved drops. A
                // restored drop is not a new drop: announcing it gave each game its own name for the same corpse,
                // each game then spawned the other's copy (live test: a corpse on the ground was duplicated) and
                // the member's inventory baseline never matched the host's drop table (StaleLivelock kick). Left
                // unnamed, the host's inventory baseline adopts the member's copy or replaces it with its own.
                GraveyardKeeperCoop.Multiplayer.CombatSync.PushDropCreateSuppression();
                try
                {
                    for (int i = 0; i < records.Length; i++)
                    {
                        RequireCurrentDrops(save, source, records, lifetime, i);
                        var record = records[i];
                        var drop = DropResGameObject.Drop(record.pos, record.res, MainGame.me.world_root,
                            Direction.IgnoreDirection, 1f, -1, true, true);
                        RequireCurrentDrops(save, source, records, lifetime, i);
                        if (drop != null) drop.zone_id = record.zone_id;
                        else Debug.LogError("Couldn't restore a saved drop");
                    }
                }
                finally { GraveyardKeeperCoop.Multiplayer.CombatSync.PopDropCreateSuppression(); }
                RequireCurrentDrops(save, source, records, lifetime, -1);
                return false;
            }
            finally { dropsBusy = false; }
        }

        private static void RequireCurrentDrops(GameSave save, List<GameSave.SavedDropItem> source,
            GameSave.SavedDropItem[] records, SaveLifetime lifetime, int index)
        {
            if (!lifetime.IsCurrent() || !ReferenceEquals(save.drops, source) || source.Count != records.Length)
                throw Refused("drop installation lost its save/session");
            // The whole batch was checked before its first write. Re-admit the
            // current record at each callback boundary, not the entire batch N
            // times. A changed future row is refused before its own native sink.
            if (index >= 0)
            {
                if (!ReferenceEquals(source[index].res, records[index].res) || source[index].pos != records[index].pos ||
                    source[index].zone_id != records[index].zone_id) throw Refused("drop record changed during install");
                if (!SavedWorldRecordBoundary.TryValidateDrops(new[] { source[index] }, out string error)) throw Refused(error);
            }
            if (!lifetime.IsCurrent()) throw Refused("drop installation lost its continuation during validation");
        }

        public sealed class PointScope
        {
            private readonly SaveLifetime lifetime;
            internal readonly GameSave Save;
            private readonly List<GameSave.SavedGDPoint> source;
            private readonly GameSave.SavedGDPoint[] records;
            private readonly string[] tags;
            private readonly bool[] enabled;
            private readonly bool installing;
            internal PointScope(GameSave save, bool installing)
            {
                Save = save; this.installing = installing;
                lifetime = new SaveLifetime(save);
                source = save.gd_points;
                records = source?.ToArray();
                tags = records == null ? new string[0] : new string[records.Length];
                enabled = new bool[tags.Length];
                for (int i = 0; i < tags.Length; i++) { tags[i] = records[i].gd_tag; enabled[i] = records[i].enabled; }
            }
            internal void RequireCurrent()
            {
                if (!lifetime.IsCurrent()) throw Refused("GD-point operation lost its save/session");
                if (!SavedWorldRecordBoundary.TryValidatePoints(Save.gd_points, out string error)) throw Refused(error);
                if (installing)
                {
                    if (!ReferenceEquals(source, Save.gd_points) || (source?.Count ?? 0) != tags.Length)
                        throw Refused("GD-point install source was replaced");
                    for (int i = 0; i < tags.Length; i++)
                        if (!ReferenceEquals(source[i], records[i]) || source[i].gd_tag != tags[i] || source[i].enabled != enabled[i])
                            throw Refused("GD-point install record changed");
                }
                if (!lifetime.IsCurrent()) throw Refused("GD-point continuation retired during validation");
            }
        }

        private static void BeginPoints(GameSave save, bool installing, out PointScope state)
        {
            state = null;
            if (pointScope != null) throw Refused("reentrant native save preparation");
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (save == null || !CampaignSaveFieldBoundary.EnsureCoverage(save) ||
                !SavedWorldRecordBoundary.TryValidatePoints(save.gd_points, out _))
                throw Refused("GD-point source is absent or unclassified");
            state = new PointScope(save, installing);
            pointScope = state;
            state.RequireCurrent();
        }

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void PrepareForSave_Prefix(GameSave __instance, out PointScope __state)
            => BeginPoints(__instance, false, out __state);

        [HarmonyPatch(typeof(GameSave), "PrepareAfterLoad")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void PrepareAfterLoad_Prefix(GameSave __instance, out PointScope __state)
            => BeginPoints(__instance, true, out __state);

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyPostfix]
        public static void Preparation_Postfix(PointScope __state) => __state?.RequireCurrent();

        [HarmonyPatch(typeof(GameSave), "PrepareAfterLoad")]
        [HarmonyPostfix]
        public static void LoadedPreparation_Postfix(PointScope __state) => Preparation_Postfix(__state);

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyFinalizer]
        public static Exception Preparation_Finalizer(Exception __exception, PointScope __state)
        {
            if (ReferenceEquals(pointScope, __state)) pointScope = null;
            return __exception;
        }

        [HarmonyPatch(typeof(GameSave), "PrepareAfterLoad")]
        [HarmonyFinalizer]
        public static Exception LoadedPreparation_Finalizer(Exception __exception, PointScope __state)
            => Preparation_Finalizer(__exception, __state);

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> CaptureGDPoints_Transpiler(IEnumerable<CodeInstruction> instructions)
            => ReplaceCall(instructions, AccessTools.Method(typeof(WorldMap), "ToGameSave"),
                AccessTools.Method(typeof(SavedWorldRecordPatches), nameof(CaptureWorldSaveAndRecheck)), false);

        private static void CaptureWorldSaveAndRecheck(GameSave save)
        {
            // Fail closed before the native write: a stale point scope refuses before
            // WorldMap.ToGameSave touches the save. A current or absent scope is unchanged.
            pointScope?.RequireCurrent();
            WorldMap.ToGameSave(save);
            pointScope?.RequireCurrent();
            if (pointScope == null) return;
            // Vanilla next updates existing rows and then appends new rows.
            // Preflight that complete merged result before its first field write.
            var live = WorldMap.gd_points;
            if (live == null || live.Count > SavedWorldRecordBoundary.MaxRecords || save.gd_points == null)
                throw Refused("GD-point capture sources are absent or oversized");
            var staged = new List<GameSave.SavedGDPoint>(save.gd_points.Count);
            var firstByTag = new Dictionary<string, GameSave.SavedGDPoint>(StringComparer.Ordinal);
            GameSave.SavedGDPoint nullTag = null;
            foreach (var record in save.gd_points)
            {
                var copy = new GameSave.SavedGDPoint { gd_tag = record.gd_tag, enabled = record.enabled };
                staged.Add(copy);
                if (copy.gd_tag == null) { if (nullTag == null) nullTag = copy; }
                else if (!firstByTag.ContainsKey(copy.gd_tag)) firstByTag.Add(copy.gd_tag, copy);
            }
            foreach (var point in live)
            {
                if (point == null) throw Refused("live GD-point disappeared before capture");
                GameSave.SavedGDPoint target = null;
                if (point.gd_tag == null) target = nullTag;
                else firstByTag.TryGetValue(point.gd_tag, out target);
                if (target == null)
                {
                    if (staged.Count >= SavedWorldRecordBoundary.MaxRecords) throw Refused("merged GD-point list exceeds its bound");
                    target = new GameSave.SavedGDPoint { gd_tag = point.gd_tag };
                    staged.Add(target);
                    if (point.gd_tag == null) nullTag = target; else firstByTag.Add(point.gd_tag, target);
                }
                target.enabled = point.gameObject.activeSelf;
            }
            if (!SavedWorldRecordBoundary.TryValidatePoints(staged, out string error)) throw Refused(error);
            pointScope.RequireCurrent();
        }

        [HarmonyPatch(typeof(GameSave), "PrepareAfterLoad")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> InstallGDPoints_Transpiler(IEnumerable<CodeInstruction> instructions)
            => ReplaceCall(instructions, AccessTools.Method(typeof(GameObject), "SetActive", new[] { typeof(bool) }),
                AccessTools.Method(typeof(SavedWorldRecordPatches), nameof(InstallGDPoint)), true);

        private static void InstallGDPoint(GameObject target, bool enabled, GameSave save)
        {
            if (pointScope != null)
            {
                if (!ReferenceEquals(pointScope.Save, save)) throw Refused("GD-point install target changed");
                pointScope.RequireCurrent();
            }
            else if (CampaignSaveManifestPatches.IsOnlineBoundary()) throw Refused("GD-point install lacks its native preparation scope");
            target.SetActive(enabled);
            pointScope?.RequireCurrent();
        }

        private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions,
            MethodInfo original, MethodInfo replacement, bool addSave)
        {
            var code = new List<CodeInstruction>(instructions);
            int hits = 0;
            foreach (var instruction in code) if (instruction.Calls(original)) hits++;
            if (original == null || replacement == null || hits != 1)
                throw Refused("native GD-point capture/install IL changed; refusing an unguarded patch");
            foreach (var instruction in code)
            {
                if (!instruction.Calls(original)) { yield return instruction; continue; }
                if (addSave)
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels); instruction.labels.Clear();
                    load.blocks.AddRange(instruction.blocks); instruction.blocks.Clear();
                    yield return load;
                }
                instruction.opcode = OpCodes.Call; instruction.operand = replacement;
                yield return instruction;
            }
        }
    }
}
