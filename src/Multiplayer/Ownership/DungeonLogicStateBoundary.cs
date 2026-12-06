using System;
using System.Collections.Generic;
using System.Reflection;
using DungeonGenerator;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Native backing-record admission only; caller still supplies session and mutation authority.</summary>
    internal static class DungeonLogicStateBoundary
    {
        internal const int MaxFloors = 4096;
        internal const int MaxObjects = 262144;
        internal const int MaxLogics = 65536;
        internal const int MaxText = 65536;
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly FieldInfo Floors = typeof(SavedDungeonsList).GetField("_saved_dungeons", Fields);
        private static readonly FieldInfo Logics = typeof(GameLogics).GetField("_logics", Fields);
        private static readonly FieldInfo Blacklist = typeof(GameLogics).GetField("_black_list", Fields);
        private static readonly Dictionary<Type, string> Payloads = new Dictionary<Type, string>
        {
            [typeof(SavedDungeonsList)] = StateFieldManifest.SavedDungeonsPayloadId,
            [typeof(SavedDungeon)] = StateFieldManifest.SavedDungeonPayloadId,
            [typeof(SavedDungeonObject)] = StateFieldManifest.SavedDungeonObjectPayloadId,
            [typeof(GameLogics)] = StateFieldManifest.GameLogicsPayloadId,
            [typeof(LogicData)] = StateFieldManifest.LogicDataPayloadId
        };
        // Typed vocabulary is independent of reflection and the manifest. A field
        // moved to a subtype, shadowed, retyped or newly serialized is not admitted.
        private static readonly Dictionary<Type, Dictionary<string, Type>> Shapes = new Dictionary<Type, Dictionary<string, Type>>
        {
            [typeof(SavedDungeonsList)] = new Dictionary<string, Type>
            { ["_saved_dungeons"] = typeof(List<SavedDungeon>), ["_global_seed"] = typeof(int) },
            [typeof(SavedDungeon)] = new Dictionary<string, Type>
            { ["is_empty"] = typeof(bool), ["dungeon_preset_name"] = typeof(string), ["seed"] = typeof(int),
              ["random_calls_count"] = typeof(int), ["objects"] = typeof(List<SavedDungeonObject>), ["is_completed"] = typeof(bool) },
            [typeof(SavedDungeonObject)] = new Dictionary<string, Type>
            { ["name"] = typeof(string), ["local_position"] = typeof(Vector2), ["type"] = typeof(SavedDungeonObject.SavedDungeonObjectType), ["_mob_is_alive"] = typeof(bool) },
            [typeof(GameLogics)] = new Dictionary<string, Type>
            { ["_logics"] = typeof(List<LogicData>), ["_black_list"] = typeof(List<string>), ["_initialized"] = typeof(bool) },
            [typeof(LogicData)] = new Dictionary<string, Type>
            { ["id"] = typeof(string), ["_next_execution_time"] = typeof(float), ["_started"] = typeof(bool),
              ["_executing"] = typeof(bool), ["_running_scripts"] = typeof(List<string>),
              ["_waiting_finish_scripts"] = typeof(List<string>), ["_definition"] = typeof(LogicDefinition) }
        };
        private static readonly Dictionary<Type, bool> Checked = new Dictionary<Type, bool>();

        internal static bool EnsureCoverage(out string error)
        {
            foreach (Type type in Shapes.Keys)
                if (!ValidateNativeType(type, type, out error)) return false;
            error = string.Empty;
            return true;
        }

        internal static bool ValidateNativeType(Type declared, Type actual, out string error)
        {
            error = "native dungeon/logic record type is unclassified";
            if (declared == null || actual != declared || !Shapes.TryGetValue(declared, out var expected)) return false;
            bool valid;
            lock (Checked)
            {
                if (!Checked.TryGetValue(actual, out valid))
                {
                    var members = actual.GetFields(Fields);
                    valid = members.Length == expected.Count;
                    foreach (FieldInfo field in members)
                    {
                        bool ignored = declared == typeof(LogicData) &&
                            (field.Name == "_executing" || field.Name == "_running_scripts" ||
                             field.Name == "_waiting_finish_scripts" || field.Name == "_definition");
                        bool serialized = !field.IsDefined(typeof(NonSerializedAttribute), false) &&
                            (field.IsPublic || field.IsDefined(typeof(SerializeField), false));
                        if (!expected.TryGetValue(field.Name, out var type) || type != field.FieldType ||
                            serialized == ignored || field.IsInitOnly) valid = false;
                    }
                    Checked[actual] = valid;
                }
            }
            if (!valid || !StateFieldRecordGuard.EnsureCoverage(Payloads[declared], actual))
            { error = "native dungeon/logic fields are new, missing, retyped or wrongly owned: " + actual.Name; return false; }
            error = string.Empty;
            return true;
        }

        internal static bool TryValidateDungeons(SavedDungeonsList registry, out string error)
        {
            error = "native dungeon registry is absent";
            try
            {
                if (registry == null || !ValidateNativeType(typeof(SavedDungeonsList), registry.GetType(), out error) ||
                    !ValidateNativeType(typeof(SavedDungeon), typeof(SavedDungeon), out error) ||
                    !ValidateNativeType(typeof(SavedDungeonObject), typeof(SavedDungeonObject), out error)) return false;
                var floors = Floors.GetValue(registry) as List<SavedDungeon>;
                if (floors == null || floors.Count > MaxFloors)
                { error = "native dungeon floor list is absent or exceeds its bound"; return false; }
                int objects = 0;
                foreach (SavedDungeon floor in floors)
                {
                    if (!TryValidateFloor(floor, out error)) return false;
                    objects += floor.objects.Count;
                    if (objects > MaxObjects)
                    { error = "native dungeon object total exceeds its bound"; return false; }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception) { error = "native dungeon registry could not be admitted safely"; return false; }
        }

        internal static bool TryValidateFloor(SavedDungeon floor, out string error)
        {
            error = "native dungeon floor is absent";
            if (floor == null || !ValidateNativeType(typeof(SavedDungeon), floor.GetType(), out error) ||
                !ValidateNativeType(typeof(SavedDungeonObject), typeof(SavedDungeonObject), out error)) return false;
            if ((floor.dungeon_preset_name?.Length ?? 0) > MaxText || floor.objects == null || floor.objects.Count > MaxObjects)
            { error = "native dungeon floor has missing or oversized state"; return false; }
            foreach (SavedDungeonObject item in floor.objects)
            {
                if (item == null || !ValidateNativeType(typeof(SavedDungeonObject), item.GetType(), out error))
                { if (string.IsNullOrEmpty(error)) error = "native dungeon object is absent"; return false; }
                if ((item.name?.Length ?? 0) > MaxText || !Finite(item.local_position.x) || !Finite(item.local_position.y) ||
                    (item.type != SavedDungeonObject.SavedDungeonObjectType.Unknown &&
                     item.type != SavedDungeonObject.SavedDungeonObjectType.Mob && item.type != SavedDungeonObject.SavedDungeonObjectType.WGO))
                { error = "native dungeon object has invalid state"; return false; }
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryValidateLogics(GameLogics value, out string error)
        {
            error = "native game logics are absent";
            try
            {
                if (value == null || !ValidateNativeType(typeof(GameLogics), value.GetType(), out error) ||
                    !ValidateNativeType(typeof(LogicData), typeof(LogicData), out error)) return false;
                var logics = Logics.GetValue(value) as List<LogicData>;
                var blacklist = Blacklist.GetValue(value) as List<string>;
                if (logics == null || blacklist == null || logics.Count > MaxLogics || blacklist.Count > MaxLogics)
                { error = "native logic lists are absent or exceed their bounds"; return false; }
                long totalText = 0;
                foreach (string id in blacklist)
                    if (!TextWithinBudget(id, ref totalText))
                    { error = "native logic blacklist exceeds its text bound"; return false; }
                foreach (LogicData row in logics)
                {
                    if (row == null || !ValidateNativeType(typeof(LogicData), row.GetType(), out error))
                    { if (string.IsNullOrEmpty(error)) error = "native logic row is absent"; return false; }
                    // Native GetNextExecutionTime divides by period_time even
                    // for one-shot definitions with a zero period, producing a
                    // non-finite schedule. It is native state, not an unknown
                    // field; do not reject or normalize this valid sentinel.
                    if (!TextWithinBudget(row.id, ref totalText))
                    { error = "native logic row has oversized state"; return false; }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception) { error = "native game logics could not be admitted safely"; return false; }
        }

        private static bool TextWithinBudget(string text, ref long total)
        {
            total += text?.Length ?? 0;
            return (text?.Length ?? 0) <= MaxText && total <= 64L * 1024 * 1024;
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
