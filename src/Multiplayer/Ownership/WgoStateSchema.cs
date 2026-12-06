using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Exact native/Wire vocabulary for the bounded SerializableWGO projection.
    // The declarations are independent of runtime reflection: new, missing or
    // retyped fields fail rather than becoming implicitly admitted properties.
    internal static class WgoStateSchema
    {
        internal const int MaxBytes = 4 * 1024 * 1024;
        private const int MaxCollection = 4096;
        private const int MaxTokens = 262144;
        private static readonly Dictionary<Type, Dictionary<string, Type>> Shapes = BuildShapes();
        private static readonly Dictionary<Type, FieldAccessor[]> ShapeFields = BuildShapeFields();
        private static readonly ConcurrentDictionary<Type, bool> CheckedTypes =
            new ConcurrentDictionary<Type, bool>();
        private static readonly ConcurrentDictionary<Type, Type> ListElementTypes =
            new ConcurrentDictionary<Type, Type>();
        private static readonly ConcurrentDictionary<Type, HashSet<long>> EnumValues =
            new ConcurrentDictionary<Type, HashSet<long>>();
        private static readonly bool NativeDefinitionsValid = ValidateNativeDefinitions();
        private static readonly bool OwnershipValid = ValidateOwnership(
            StateFieldManifest.GetRules(StateFieldManifest.SerializableWgoPayloadId), out _);

        private static Dictionary<Type, Dictionary<string, Type>> BuildShapes()
        {
            var shapes = new Dictionary<Type, Dictionary<string, Type>>();
            Add<SerializableWGO>(shapes,
                "position", typeof(Vector3), "obj_id", typeof(string), "rotation", typeof(Quaternion),
                "scale", typeof(Vector3), "custom_tag", typeof(string), "item_data", typeof(string),
                "item", typeof(Item), "variation", typeof(int), "variation_2", typeof(int),
                "auto_craft_time_spent", typeof(float), "craft", typeof(SerializableWGO.SerializableCraft),
                "movement_component", typeof(SerializableWGO.SerializebleMovementComponent),
                "wop_skin_id", typeof(string), "unique_id", typeof(long), "linked_worker_unique_id", typeof(long),
                "worker_unique_id", typeof(long), "chunk", typeof(SerializableWGO.SerializableChunk),
                "interaction_events", typeof(string), "events_json", typeof(string),
                "events_as_class", typeof(WorldGameObject.SerializableEvents),
                "cur_gd_point", typeof(string), "cur_zone", typeof(string), "floor_line", typeof(float),
                "fine_tune_z", typeof(int), "anim_state_json", typeof(string), "parent_gd_point", typeof(string),
                "last_opened_tab", typeof(string), "idle_serialized", typeof(bool),
                "idle", typeof(BaseCharacterIdle.SerializableCharacterIdle), "has_spawner", typeof(bool),
                "spawner_coords", typeof(Vector2), "porter_station", typeof(SerializableWGO.SerializeblePorterStation),
                "is_current_craft_gratitude", typeof(bool));
            Add<Vector2>(shapes, "x", typeof(float), "y", typeof(float));
            Add<Vector3>(shapes, "x", typeof(float), "y", typeof(float), "z", typeof(float));
            Add<Quaternion>(shapes, "x", typeof(float), "y", typeof(float), "z", typeof(float), "w", typeof(float));
            Add<SerializableWGO.SerializableChunk>(shapes,
                "always_active", typeof(bool), "active_now_because_of_movement", typeof(bool),
                "active_now_because_of_events", typeof(bool), "active_now_because_of_work", typeof(bool));
            Add<SerializableWGO.SerializableCraft>(shapes,
                "available", typeof(bool), "is_crafting", typeof(bool), "cur_craft_id", typeof(string),
                "cur_item_id", typeof(string), "cur_item_dur", typeof(float), "dur_item_id", typeof(string),
                "dur_item_dur", typeof(float), "multiquality_item_id", typeof(string),
                "multiquality_craft_result", typeof(CraftDefinition.MultiqualityCraftResult),
                "craft_amount", typeof(int), "last_craft_id", typeof(string), "last_craft_id_2", typeof(string),
                "cur_last_craft_slot", typeof(int), "queue", typeof(List<CraftComponent.CraftQueueItem>),
                "cur_craft_items_used", typeof(List<Item>), "is_gratitude_points_spent_for_craft", typeof(bool));
            Add<SerializableWGO.SerializebleMovementComponent>(shapes,
                "avaliable", typeof(bool), "cur_astar_path", typeof(string), "path_waypoint", typeof(int),
                "state", typeof(MovementComponent.MovementState), "event_on_complete", typeof(string),
                "anchor_gd_tag", typeof(string), "anchor_custom_tag", typeof(string), "anchor_is_wgo", typeof(bool),
                "using_gd_path", typeof(bool), "idle_animation", typeof(int), "target_gd_point_tag", typeof(string),
                "astar_dest", typeof(Vector2), "current_point_pos", typeof(Vector2), "current_pos", typeof(Vector3),
                "stored_speed", typeof(float), "in_stored_speed_mode", typeof(bool));
            Add<SerializableWGO.SerializeblePorterStation>(shapes,
                "state", typeof(PorterStation.PorterState), "items_black_list", typeof(List<string>));
            Add<WorldGameObject.SerializableEvents>(shapes,
                "event_delays", typeof(List<float>), "event_ids", typeof(List<string>));
            Add<BaseCharacterIdle.SerializableCharacterIdle>(shapes,
                "spawner_coords", typeof(Vector2), "start_pos", typeof(Vector2), "has_spawner", typeof(bool),
                "state", typeof(BaseCharacterIdle.IdleState), "delay", typeof(float));
            Add<CraftDefinition.MultiqualityCraftResult>(shapes,
                "value_items", typeof(float), "value_perks", typeof(float), "value_difficulty", typeof(float),
                "qp_1", typeof(float), "qp_2", typeof(float), "qp_3", typeof(float));
            Add<CraftComponent.CraftQueueItem>(shapes,
                "id", typeof(string), "n", typeof(int), "infinite", typeof(bool),
                "is_gratitude_points_craft", typeof(bool), "_craft", typeof(CraftDefinition));
            Add<SerializableAnimatorParameters>(shapes,
                "pars", typeof(List<SerializableAnimatorParameters.SerializableAnimatorParameter>));
            Add<SerializableAnimatorParameters.SerializableAnimatorParameter>(shapes,
                "int_v", typeof(int), "bool_v", typeof(bool), "float_v", typeof(float),
                "trigger_v", typeof(bool), "param_type", typeof(int), "param_name", typeof(string));
            return shapes;
        }

        private static void Add<T>(Dictionary<Type, Dictionary<string, Type>> shapes, params object[] values)
        {
            var fields = new Dictionary<string, Type>(StringComparer.Ordinal);
            for (int i = 0; i < values.Length; i += 2) fields.Add((string)values[i], (Type)values[i + 1]);
            shapes.Add(typeof(T), fields);
        }

        private sealed class FieldAccessor
        {
            internal string Name;
            internal Type DeclaredType;
            internal Func<object, object> Get;
        }

        private static Dictionary<Type, FieldAccessor[]> BuildShapeFields()
        {
            var result = new Dictionary<Type, FieldAccessor[]>();
            foreach (KeyValuePair<Type, Dictionary<string, Type>> shape in Shapes)
            {
                var accessors = new List<FieldAccessor>(shape.Value.Count);
                foreach (KeyValuePair<string, Type> field in shape.Value)
                {
                    // The lazy balance cache is never serialized and is never
                    // dereferenced; do not compile a private field accessor for it.
                    if (field.Key == "_craft") continue;
                    FieldInfo info = shape.Key.GetField(field.Key,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    accessors.Add(new FieldAccessor
                    {
                        Name = field.Key,
                        DeclaredType = field.Value,
                        Get = CompileGetter(info),
                    });
                }
                result.Add(shape.Key, accessors.ToArray());
            }
            return result;
        }

        private static Func<object, object> CompileGetter(FieldInfo field)
        {
            if (field == null) return null;
            ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
            Expression access = Expression.Field(
                Expression.Convert(instance, field.DeclaringType), field);
            return Expression.Lambda<Func<object, object>>(
                Expression.Convert(access, typeof(object)), instance).Compile();
        }

        private static Type ListElementType(Type type)
        {
            Type element;
            if (ListElementTypes.TryGetValue(type, out element)) return element;
            element = type.GetGenericArguments()[0];
            ListElementTypes.TryAdd(type, element);
            return element;
        }

        private static bool IsEnumDefined(Type type, object value)
        {
            HashSet<long> values;
            if (!EnumValues.TryGetValue(type, out values))
            {
                values = new HashSet<long>();
                foreach (object candidate in Enum.GetValues(type))
                    values.Add(Convert.ToInt64(candidate, CultureInfo.InvariantCulture));
                EnumValues.TryAdd(type, values);
            }
            try { return values.Contains(Convert.ToInt64(value, CultureInfo.InvariantCulture)); }
            catch (Exception) { return false; }
        }

        internal static bool EnsureCoverage(out string error)
        {
            error = string.Empty;
            if (!NativeDefinitionsValid || !OwnershipValid)
            { error = "WGO native schema or campaign ownership is unclassified"; return false; }
            if (!NativeItemStateBoundary.EnsureCoverage(ItemOwnershipContext.CampaignWorldState,
                    typeof(Item), typeof(GameRes), out error)) return false;
            if (StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.SerializableWgoPayloadId, typeof(SerializableWGO)))
                return true;
            error = "SerializableWGO manifest does not cover the installed record";
            return false;
        }

        private static bool ValidateNativeDefinitions()
        {
            foreach (Type type in Shapes.Keys)
                if (!ValidateNativeType(type, type, out _)) return false;
            return true;
        }

        internal static bool ValidateOwnership(IEnumerable<StateFieldRule> rules, out string error)
        {
            error = string.Empty;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (StateFieldRule rule in rules)
            {
                if (rule == null || !Shapes[typeof(SerializableWGO)].ContainsKey(rule.FieldName) ||
                    !seen.Add(rule.FieldName) || rule.Ownership != StateOwnershipKind.Campaign ||
                    rule.Lane != StateFieldLane.SharedCampaign || !rule.Serialized ||
                    rule.Disposition != (rule.FieldName == "events_json"
                        ? StateFieldDisposition.ReadOnlySource : StateFieldDisposition.InstallAuthoritative))
                { error = "WGO field ownership disagrees with its campaign-world schema"; return false; }
            }
            if (seen.Count == Shapes[typeof(SerializableWGO)].Count) return true;
            error = "WGO campaign-world schema has an unclassified field";
            return false;
        }

        internal static bool ValidateNativeType(Type declared, Type actual, out string error)
        {
            error = string.Empty;
            if (declared == null || actual == null || !Shapes.TryGetValue(declared, out var shape) ||
                !declared.IsAssignableFrom(actual))
            { error = "unclassified WGO native type"; return false; }
            bool valid;
            if (!CheckedTypes.TryGetValue(actual, out valid))
            {
                var fields = new Dictionary<string, Type>(StringComparer.Ordinal);
                valid = true;
                for (Type at = actual; at != null && at != typeof(object) && at != typeof(ValueType); at = at.BaseType)
                    foreach (var field in at.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                 BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (fields.ContainsKey(field.Name)) { valid = false; continue; }
                        fields.Add(field.Name, field.FieldType);
                    }
                if (fields.Count != shape.Count) valid = false;
                foreach (var field in shape)
                    if (!fields.TryGetValue(field.Key, out var type) || type != field.Value) valid = false;
                CheckedTypes.TryAdd(actual, valid);
            }
            if (!valid) error = "WGO native fields are new, missing, shadowed or wrongly typed: " + actual.FullName;
            return valid;
        }

        internal static bool TryRead(string json, out JObject root, out string error)
        {
            root = null;
            error = string.Empty;
            try
            {
                if (!TryReadObject(json, out root, out error) ||
                    !ValidateToken(root, typeof(SerializableWGO), out error)) return false;
                if (string.IsNullOrEmpty((string)root["obj_id"]) || (string)root["obj_id"] == "0" ||
                    root["unique_id"] == null || root["position"] == null || root["rotation"] == null || root["scale"] == null)
                { error = "WGO identity or transform is missing"; return false; }
                string legacyItem = (string)root["item_data"];
                if (!string.IsNullOrEmpty(legacyItem) && !BoundedItemJson.TryValidate(
                        legacyItem, ItemOwnershipContext.CampaignWorldState, out error)) return false;
                string animation = (string)root["anim_state_json"];
                if (!ValidateAnimatorJson(animation, out error)) return false;
                if ((bool?)root["idle_serialized"] == true && !(root["idle"] is JObject))
                { error = "WGO serialized idle state is missing"; return false; }
                var events = root["events_as_class"] as JObject;
                if (events != null && (!(events["event_ids"] is JArray ids) ||
                    !(events["event_delays"] is JArray delays) || ids.Count != delays.Count))
                { error = "WGO event ids and delays are missing or differ in length"; return false; }
                return true;
            }
            catch (Exception) { root = null; error = "WGO JSON could not be validated safely"; return false; }
        }

        internal static bool ValidateAnimatorJson(string json, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json)) return true;
            try
            {
                if (!TryReadObject(json, out var root, out error) ||
                    !ValidateToken(root, typeof(SerializableAnimatorParameters), out error)) return false;
                if (root["pars"] is JArray) return true;
                error = "WGO animator parameters are missing";
                return false;
            }
            catch (Exception) { error = "WGO animator JSON could not be validated safely"; return false; }
        }

        private static bool TryReadObject(string json, out JObject root, out string error)
        {
            root = null;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxBytes ||
                !ItemJsonSyntaxValidation.IsValid(json, 32, out error))
            { if (string.IsNullOrEmpty(error)) error = "WGO JSON is empty or exceeds its bounds"; return false; }
            using (var text = new StringReader(json))
            using (var reader = new JsonTextReader(text) { MaxDepth = 32, DateParseHandling = DateParseHandling.None })
            {
                var objects = new Stack<HashSet<string>>();
                int count = 0;
                while (reader.Read())
                {
                    if (++count > MaxTokens || reader.TokenType == JsonToken.Comment)
                    { error = "WGO JSON token budget or syntax refused"; return false; }
                    if (reader.TokenType == JsonToken.StartObject) objects.Push(new HashSet<string>(StringComparer.Ordinal));
                    if (reader.TokenType == JsonToken.EndObject) objects.Pop();
                    if (reader.TokenType == JsonToken.PropertyName && !objects.Peek().Add((string)reader.Value))
                    { error = "duplicate WGO field"; return false; }
                }
            }
            using (var text = new StringReader(json))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None })
                root = JToken.ReadFrom(reader) as JObject;
            if (root == null) { error = "WGO JSON root is not an object"; return false; }
            return true;
        }

        private static bool ValidateToken(JToken token, Type type, out string error)
        {
            error = string.Empty;
            if (token.Type == JTokenType.Null)
            {
                if (!type.IsValueType) return true;
                error = "null WGO value type"; return false;
            }
            if (type == typeof(Item))
                return token is JObject && BoundedItemJson.TryValidate(token.ToString(Formatting.None),
                    ItemOwnershipContext.CampaignWorldState, out error);
            if (type == typeof(string)) return Scalar(token.Type == JTokenType.String, out error);
            if (type == typeof(bool)) return Scalar(token.Type == JTokenType.Boolean, out error);
            if (type == typeof(float))
            {
                double value;
                return Scalar((token.Type == JTokenType.Float || token.Type == JTokenType.Integer) &&
                    double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) <= float.MaxValue, out error);
            }
            if (type == typeof(int) || type == typeof(long) || type.IsEnum)
            {
                long value;
                return Scalar(token.Type == JTokenType.Integer &&
                    long.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                    (type == typeof(long) || (value >= int.MinValue && value <= int.MaxValue)) &&
                    (!type.IsEnum || Enum.IsDefined(type, (int)value)), out error);
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                var list = token as JArray;
                if (list == null || list.Count > MaxCollection) { error = "invalid WGO collection"; return false; }
                Type elementType = ListElementType(type);
                foreach (JToken child in list)
                    if (child.Type == JTokenType.Null || !ValidateToken(child, elementType, out error))
                    { if (string.IsNullOrEmpty(error)) error = "null WGO collection member"; return false; }
                return true;
            }
            var obj = token as JObject;
            if (obj == null || !Shapes.TryGetValue(type, out var shape))
            { error = "unclassified WGO object shape"; return false; }
            if ((type == typeof(Vector2) || type == typeof(Vector3) || type == typeof(Quaternion)) &&
                obj.Count != shape.Count)
            { error = "WGO vector or rotation is incomplete"; return false; }
            foreach (var property in obj.Properties())
            {
                // CraftQueueItem._craft is a private lazy balance cache, not a
                // serialized field. Its native existence/type is still pinned.
                if (property.Name == "_craft" || !shape.TryGetValue(property.Name, out var childType))
                { error = "unclassified WGO field: " + type.Name + "." + property.Name; return false; }
                if (!ValidateToken(property.Value, childType, out error)) return false;
            }
            return true;
        }

        private static bool Scalar(bool valid, out string error)
        { error = valid ? string.Empty : "wrongly typed or out-of-range WGO scalar"; return valid; }

        // Called after recursive admission. Count nested text too (craft queues,
        // movement paths, events and porter lists), never the lazy balance cache.
        internal static bool VisitNativeText(object value, Type declared, Func<string, bool> admit)
        {
            if (value == null || declared == typeof(Item)) return true;
            if (declared == typeof(string)) return admit((string)value);
            if (declared.IsPrimitive || declared.IsEnum) return true;
            if (declared.IsGenericType && declared.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type elementType = ListElementType(declared);
                foreach (object child in (IList)value)
                    if (!VisitNativeText(child, elementType, admit)) return false;
                return true;
            }
            FieldAccessor[] fields;
            if (!ShapeFields.TryGetValue(declared, out fields)) return false;
            for (int i = 0; i < fields.Length; i++)
            {
                FieldAccessor field = fields[i];
                if (field.Name == "_craft") continue;
                if (field.Get == null) return false;
                if (!VisitNativeText(field.Get(value), field.DeclaredType, admit)) return false;
            }
            return true;
        }

        internal static bool ValidateNativeValue(object value, Type declared, out string error)
        {
            error = string.Empty;
            if (value == null) return true;
            if (declared == typeof(Item)) return NativeItemStateBoundary.TryValidateForInstall(
                (Item)value, ItemOwnershipContext.CampaignWorldState, out error);
            if (declared == typeof(float)) return Scalar(!float.IsNaN((float)value) && !float.IsInfinity((float)value), out error);
            if (declared == typeof(string)) return Scalar(((string)value).Length <= MaxBytes, out error);
            if (declared.IsEnum) return Scalar(IsEnumDefined(declared, value), out error);
            if (declared == typeof(int) || declared == typeof(long) || declared == typeof(bool))
                return true;
            if (declared.IsGenericType && declared.GetGenericTypeDefinition() == typeof(List<>))
            {
                var list = (IList)value;
                if (list.Count > MaxCollection) { error = "native WGO collection exceeds its bounds"; return false; }
                Type elementType = ListElementType(declared);
                foreach (object child in list)
                    if (child == null || !ValidateNativeValue(child, elementType, out error))
                    { if (string.IsNullOrEmpty(error)) error = "null native WGO child"; return false; }
                return true;
            }
            if (!ValidateNativeType(declared, value.GetType(), out error)) return false;
            FieldAccessor[] fields;
            if (!ShapeFields.TryGetValue(declared, out fields))
            { error = "unclassified WGO object shape"; return false; }
            for (int i = 0; i < fields.Length; i++)
            {
                FieldAccessor field = fields[i];
                if (field.Name == "_craft") continue;
                if (field.Get == null) { error = "WGO native field is missing"; return false; }
                object child = field.Get(value);
                if (!ValidateNativeValue(child, field.DeclaredType, out error)) return false;
            }
            return true;
        }
    }
}
