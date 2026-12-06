using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Passive native backing-record admission. It does not call lazy WGO or
    /// definition properties, initialize actors, or infer sender authority.
    /// Each exact native field type is pinned independently of reflection.
    /// </summary>
    internal static class DlcWorkerRecordStateBoundary
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const int MaximumEntries = 65536;
        private const int MaximumText = 16384;
        private static readonly Dictionary<string, string[]> Shapes = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["PlayersTavernEngine"] = new[] { "native-tavern-engine", "TAVERN_VISITORS", "System.String[]", "ITEMS_SELLING_IN_TAVERN", "System.String[]", "available_idle_points", "List<System.Int32>", "visitors_unique_ids", "List<System.Int64>", "visitors", "List<WorldGameObject>", "locks", "List<PlayersTavernEngine+GDPointLock>", "visitors_temporarily_removed", "System.Boolean" },
            ["PlayersTavernEngine+GDPointLock"] = new[] { "native-tavern-lock", "num", "System.Int32", "locker_unique_id", "System.Int64", "_locker", "WorldGameObject" },
            ["DLCRefugees.RefugeeCampData"] = new[] { "native-refugee-camp", "is_camp_living", "System.Boolean", "camp_was_started_at_once", "System.Boolean", "active_refugee_list", "List<DLCRefugees.Refugee>", "camp_music", "DLCRefugees.RefugeeCampMusic", "camp_music_alarich", "DLCRefugees.RefugeeCampMusicAlarich", "refugee_already_spawned_list", "List<DLCRefugees.RefugeeInfo>", "refugee_to_spawn_ordered_list", "List<DLCRefugees.RefugeeInfo>" },
            ["DLCRefugees.Refugee"] = new[] { "native-refugee", "_world_game_object", "WorldGameObject", "_unique_id", "System.Int64", "_home_gd_point_tag", "System.String" },
            ["DLCRefugees.RefugeeInfo"] = new[] { "native-refugee-info", "obj_id", "System.String", "custom_tag", "System.String" },
            ["SavedWorkersList"] = new[] { "native-worker-registry", "_workers", "List<Worker>", "last_unique_id", "System.Int64" },
            ["Worker"] = new[] { "native-worker", "id", "System.String", "worker_unique_id", "System.Int64", "_force_worker_k", "System.Boolean", "_forced_worker_k", "System.Single", "_definition", "WorkerDefinition", "_wgo_unique_id", "System.Int64", "_worker_wgo", "WorldGameObject" }
        };
        private static readonly Dictionary<Type, bool> Checked = new Dictionary<Type, bool>();

        internal static bool CanUseNativeTypes(out string error)
        {
            foreach (string name in Shapes.Keys)
            {
                Type native = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                { native = assembly.GetType(name, false); if (native != null) break; }
                if (!ValidateNativeType(name, native, out error)) return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryValidate(object tavern, object refugee, object workers, out string error)
        {
            // Older saves can lack an entire DLC backing object. Its ordinary
            // vanilla initialization remains responsible for creating defaults.
            error = string.Empty;
            return (tavern == null || TryValidateTavern(tavern, out error)) &&
                (refugee == null || TryValidateRefugee(refugee, out error)) &&
                (workers == null || TryValidateWorkers(workers, out error));
        }

        internal static bool TryValidateTavern(object engine, out string error)
        {
            try
            {
                if (!Record("PlayersTavernEngine", engine, out error)) return false;
                // Native Init explicitly repairs null historical lists. No
                // identity sign/range is invented: -1 is the unlocked sentinel.
                if (!List(engine, "available_idle_points", null, true, out error) ||
                    !List(engine, "visitors_unique_ids", null, true, out error) ||
                    !List(engine, "locks", "PlayersTavernEngine+GDPointLock", true, out error)) return false;
                return true;
            }
            catch (Exception) { error = "native tavern records could not be admitted"; return false; }
        }

        internal static bool TryValidateRefugee(object data, out string error)
        {
            try
            {
                if (!Record("DLCRefugees.RefugeeCampData", data, out error) ||
                    !EnumValue(data, "camp_music") || !EnumValue(data, "camp_music_alarich"))
                { if (string.IsNullOrEmpty(error)) error = "invalid native refugee music"; return false; }
                return List(data, "active_refugee_list", "DLCRefugees.Refugee", false, out error) &&
                    List(data, "refugee_already_spawned_list", "DLCRefugees.RefugeeInfo", false, out error) &&
                    List(data, "refugee_to_spawn_ordered_list", "DLCRefugees.RefugeeInfo", false, out error);
            }
            catch (Exception) { error = "native refugee records could not be admitted"; return false; }
        }

        internal static bool TryValidateWorkers(object registry, out string error)
        {
            try
            {
                return Record("SavedWorkersList", registry, out error) &&
                    List(registry, "_workers", "Worker", false, out error);
            }
            catch (Exception) { error = "native worker records could not be admitted"; return false; }
        }

        internal static bool ValidateNativeType(string nativeName, Type actual, out string error)
        {
            error = "native DLC/worker fields are absent, new, shadowed, retyped or wrongly owned: " + nativeName;
            if (actual == null || actual.FullName != nativeName || !Shapes.TryGetValue(nativeName, out var expected)) return false;
            bool valid;
            lock (Checked)
            {
                if (!Checked.TryGetValue(actual, out valid))
                {
                    var found = new Dictionary<string, Type>(StringComparer.Ordinal);
                    valid = true;
                    for (Type at = actual; at != null && at != typeof(object); at = at.BaseType)
                        foreach (var field in at.GetFields(Fields))
                        {
                            if (found.ContainsKey(field.Name)) { valid = false; continue; }
                            found.Add(field.Name, field.FieldType);
                            bool serialized = !field.IsDefined(typeof(NonSerializedAttribute), false) &&
                                (field.IsPublic || HasUnitySerializeField(field));
                            if (serialized != IsNativeSerialized(nativeName, field.Name)) valid = false;
                        }
                    if (found.Count != (expected.Length - 1) / 2) valid = false;
                    for (int i = 1; i < expected.Length; i += 2)
                        if (!found.TryGetValue(expected[i], out var fieldType) || TypeName(fieldType) != expected[i + 1]) valid = false;
                    Checked[actual] = valid;
                }
            }
            if (!valid || !StateFieldRecordGuard.EnsureCoverage(expected[0], actual)) return false;
            error = string.Empty;
            return true;
        }

        private static bool Record(string name, object record, out string error)
        {
            if (!ValidateNativeType(name, record?.GetType(), out error)) return false;
            // Validate serialized values passively. Runtime caches are explicit
            // manifest exclusions; never recurse into their live object graphs.
            foreach (var field in record.GetType().GetFields(Fields))
            {
                if (field.FieldType == typeof(string) && ((string)field.GetValue(record))?.Length > MaximumText)
                { error = "native DLC/worker string exceeds its bound"; return false; }
                if (field.FieldType == typeof(string[]))
                {
                    var values = (string[])field.GetValue(record);
                    if (values != null)
                    {
                        if (values.Length > MaximumEntries) { error = "native tavern definition array exceeds its bound"; return false; }
                        foreach (string value in values)
                            if ((value?.Length ?? 0) > MaximumText) { error = "native tavern definition string exceeds its bound"; return false; }
                    }
                }
                if (field.FieldType == typeof(float))
                {
                    float value = (float)field.GetValue(record);
                    if (float.IsNaN(value) || float.IsInfinity(value))
                    { error = "native worker scalar is not finite"; return false; }
                }
            }
            return true;
        }

        private static bool List(object parent, string name, string childType, bool nullable, out string error)
        {
            error = "native DLC/worker list is absent, oversized or contains an unclassified record: " + name;
            object value = parent.GetType().GetField(name, Fields).GetValue(parent);
            if (value == null) { if (nullable) { error = string.Empty; return true; } return false; }
            if (!(value is IList list) || value.GetType().GetGenericTypeDefinition() != typeof(List<>) || list.Count > MaximumEntries) return false;
            if (childType != null)
            {
                if (!ValidateNativeType(childType, value.GetType().GetGenericArguments()[0], out error)) return false;
                foreach (object row in list)
                    if (!Record(childType, row, out error)) return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool EnumValue(object record, string fieldName)
        {
            var field = record.GetType().GetField(fieldName, Fields);
            return field.FieldType.IsEnum && Enum.IsDefined(field.FieldType, field.GetValue(record));
        }

        private static string TypeName(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
            ? "List<" + type.GetGenericArguments()[0].FullName + ">" : type.FullName;

        private static bool HasUnitySerializeField(FieldInfo field)
        {
            foreach (var attribute in CustomAttributeData.GetCustomAttributes(field))
                if (attribute.AttributeType.FullName == "UnityEngine.SerializeField") return true;
            return false;
        }

        private static bool IsNativeSerialized(string type, string name)
        {
            // ForcingWorkerK's private pair is explicitly captured by the mod
            // worker codec, but vanilla Unity JSON does not serialize it. Its
            // campaign ownership does not permit native serialization drift.
            return !(type == "PlayersTavernEngine" && name == "visitors") &&
                !(type == "PlayersTavernEngine+GDPointLock" && name == "_locker") &&
                !(type == "DLCRefugees.Refugee" && name == "_world_game_object") &&
                !(type == "Worker" && (name == "_definition" || name == "_worker_wgo" ||
                    name == "_force_worker_k" || name == "_forced_worker_k"));
        }
    }
}
