using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Full native GameSave semantics that are absent from the stream-specific
    /// manifest. This is a passive detached-object walk: it never calls Item
    /// getters, native producers, balance lookups or achievement delivery APIs.
    /// </summary>
    internal static class NativeFullSaveGraphBoundary
    {
        private const int MaxRootIds = 16384;
        private const int MaxIdLength = 512;
        private const int MaxAchievementCounter = 1000000;
        private const int MaxTechBranchId = 1000000;
        private const int MaxPlayerInventoryDepth = 4;
        private const int NativePlayerRootWrapperDepth = 1;
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly FieldInfo PlayerInventoryField =
            typeof(GameSave).GetField("_inventory", InstanceFields);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params", InstanceFields);
        private static readonly FieldInfo ItemInventoryField =
            typeof(Item).GetField("inventory", InstanceFields);
        private static readonly FieldInfo ItemSecondaryInventoryField =
            typeof(Item).GetField("secondary_inventory", InstanceFields);
        private static readonly FieldInfo ResourceTypesField =
            typeof(GameRes).GetField("_res_type", InstanceFields);
        private static readonly FieldInfo ResourceValuesField =
            typeof(GameRes).GetField("_res_v", InstanceFields);
        private static readonly FieldInfo ResourceHpField =
            typeof(GameRes).GetField("_hp", InstanceFields);
        private static readonly FieldInfo ResourceProgressField =
            typeof(GameRes).GetField("_progress", InstanceFields);
        private static readonly FieldInfo ResourceMoneyField =
            typeof(GameRes).GetField("_money", InstanceFields);
        private static readonly FieldInfo ResourceDurabilityField =
            typeof(GameRes).GetField("_durability", InstanceFields);
        private static readonly FieldInfo CraftIdsField =
            typeof(CraftsInventory).GetField("_craft_ids", InstanceFields);
        private static readonly FieldInfo AdditionalCraftsField =
            typeof(CraftsInventory).GetField("additional_crafts", InstanceFields);
        private static readonly FieldInfo AchievementFullyField =
            typeof(AchievementsSystem).GetField("_completed_fully", InstanceFields);
        private static readonly FieldInfo AchievementIdsField =
            typeof(AchievementsSystem).GetField("_completed", InstanceFields);
        private static readonly FieldInfo AchievementCountsField =
            typeof(AchievementsSystem).GetField("_completed_n", InstanceFields);
        private static readonly FieldInfo MapWgosField =
            typeof(SerializableGameMap).GetField("_wgos", InstanceFields);
        private static readonly FieldInfo UnlockedTechBranchesField =
            typeof(GameSave).GetField("unlocked_tech_branches", InstanceFields);

        private static readonly string[] RootStringLists =
        {
            "unlocked_techs", "unlocked_crafts", "locked_crafts", "unlocked_works",
            "unlocked_phrases", "unlocked_perks", "black_list_of_phrases",
            "completed_one_time_crafts", "known_world_zones", "known_fishes",
            "known_fishes_clear", "last_bait_reservoirs", "last_bait_baits",
            "revealed_techs", "visible_techs"
        };

        private static readonly string[] PlayerGameResKeys =
        {
            "_res_type", "_res_v", "_hp", "_progress", "_money", "_durability"
        };

        internal static bool CanUseNativeTypes(out string error)
        {
            error = "native full-save root fields are not available";
            if (PlayerInventoryField == null || ItemParamsField == null ||
                ItemInventoryField == null || ItemSecondaryInventoryField == null ||
                ResourceTypesField == null || ResourceValuesField == null ||
                ResourceHpField == null || ResourceProgressField == null ||
                ResourceMoneyField == null || ResourceDurabilityField == null ||
                CraftIdsField == null || AdditionalCraftsField == null ||
                AchievementFullyField == null || AchievementIdsField == null ||
                AchievementCountsField == null || MapWgosField == null ||
                UnlockedTechBranchesField == null)
                return false;

            if (PlayerInventoryField.FieldType != typeof(Item) ||
                ItemParamsField.FieldType != typeof(GameRes) ||
                ItemInventoryField.FieldType != typeof(List<Item>) ||
                ItemSecondaryInventoryField.FieldType != typeof(List<Item>) ||
                ResourceTypesField.FieldType != typeof(List<string>) ||
                ResourceValuesField.FieldType != typeof(List<float>) ||
                ResourceHpField.FieldType != typeof(float) ||
                ResourceProgressField.FieldType != typeof(float) ||
                ResourceMoneyField.FieldType != typeof(float) ||
                ResourceDurabilityField.FieldType != typeof(float) ||
                CraftIdsField.FieldType != typeof(List<string>) ||
                AdditionalCraftsField.FieldType != typeof(List<ObjectCraftDefinition>) ||
                AchievementFullyField.FieldType != typeof(List<string>) ||
                AchievementIdsField.FieldType != typeof(List<string>) ||
                AchievementCountsField.FieldType != typeof(List<int>) ||
                MapWgosField.FieldType != typeof(List<SerializableWGO>) ||
                UnlockedTechBranchesField.FieldType != typeof(List<int>))
            {
                error = "native full-save graph field types changed";
                return false;
            }

            if (!CampaignSaveFieldBoundary.EnsureCoverage() ||
                !CampaignNestedStateBoundary.CanUseNativeTypes(out error) ||
                !NativeItemStateBoundary.EnsureCoverage(
                    ItemOwnershipContext.SteamIdCharacterState))
            {
                if (string.IsNullOrEmpty(error))
                    error = "native full-save child schema is unclassified";
                return false;
            }

            // Pin all six GameRes fields and the current exact Item shapes. These
            // guards audit metadata only and do not read or initialize objects.
            if (!StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, typeof(GameRes)) ||
                !StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.ItemCharacterPayloadId, typeof(Item)))
            {
                error = "native player resources or carried item fields are unclassified";
                return false;
            }

            error = string.Empty;
            return true;
        }

        internal static bool TryValidate(GameSave save, out string error)
        {
            // GameSave._inventory is a structural player container above the
            // four-edge personal Item tree. Count that wrapper separately here;
            // this does not change the bounds for map, craft, drop, or WGO roots.
            return TryValidate(save, includePlayerRootWrapper: true,
                out error);
        }

        private static bool TryValidate(GameSave save,
            bool includePlayerRootWrapper, out string error)
        {
            error = "native full-save object is absent or has an unsupported runtime type";
            if (save == null || save.GetType() != typeof(GameSave) ||
                !CanUseNativeTypes(out error))
                return false;

            try
            {
                foreach (string fieldName in RootStringLists)
                {
                    FieldInfo field = typeof(GameSave).GetField(fieldName, InstanceFields);
                    if (field == null || field.FieldType != typeof(List<string>) ||
                        !TryValidateIdentifiers(field.GetValue(save) as IList<string>, MaxRootIds))
                    {
                        error = "native campaign progression list is missing, malformed or over its bounds: " + fieldName;
                        return false;
                    }
                }

                if (save.last_bait_baits == null || save.last_bait_reservoirs == null ||
                    save.last_bait_baits.Count != save.last_bait_reservoirs.Count ||
                    save.equipped_items == null || save.equipped_items.Length != 4 ||
                    save.dungeon_seed < 0 || save.unique_id_iterator < -1 ||
                    save.max_hp < 0 || save.max_energy < 0 || save.max_sanity < 0 ||
                    !Finite(save.player_position.x) || !Finite(save.player_position.y) ||
                    !Finite(save.player_position.z) || !Finite(save.game_version) ||
                    !Finite(save.max_version) || save.game_version < 0f ||
                    save.max_version < save.game_version ||
                    !TryValidateTechBranches(
                        UnlockedTechBranchesField.GetValue(save) as IList<int>))
                {
                    error = "native full-save scalar or parallel-vector shape is invalid";
                    return false;
                }
                for (int i = 0; i < save.equipped_items.Length; i++)
                    if (!IsBoundedNullableId(save.equipped_items[i]))
                    {
                        error = "native toolbar identifier exceeds its bound";
                        return false;
                    }

                if (!TryValidateCraftInventory(save.crafts, out error) ||
                    !TryValidateCraftInventory(save.obj_crafts, out error) ||
                    !TryValidateAchievements(save.achievements, out error) ||
                    !TryValidatePlayerInventory(save,
                        includePlayerRootWrapper, out error) ||
                    !TryValidateMovementPaths(save.map, out error))
                    return false;

                // StoryCatalog/DLC/BetterSaveSoul/PrideHealingAndVillageVisit
                // classifies this value as shared campaign, set-true-once state.
                // The native field is already pinned by CampaignSaveFieldBoundary;
                // false and true are both valid and must be preserved.
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native full-save graph could not be inspected safely";
                return false;
            }
        }

        private static bool TryValidateCraftInventory(CraftsInventory value, out string error)
        {
            error = "native craft inventory is absent or malformed";
            if (value == null || !Enum.IsDefined(typeof(CraftDefinition.CraftType), value.craft_type))
                return false;
            var ids = CraftIdsField.GetValue(value) as IList<string>;
            if (!TryValidateIdentifiers(ids, MaxRootIds))
            {
                error = "native craft identifiers are missing or over their bounds";
                return false;
            }

            // Full ObjectCraftDefinition expressions, rewards, prerequisites and
            // inherited balance records do not have a reviewed checkpoint schema
            // in this batch. Keep ordinary _craft_ids saves; fail closed only on
            // the unsupported persisted custom-definition extension.
            var custom = AdditionalCraftsField.GetValue(value) as IList;
            if (custom != null && custom.Count != 0)
            {
                error = "native custom craft definitions have no reviewed typed save schema";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryValidateAchievements(AchievementsSystem value, out string error)
        {
            error = "native shared campaign achievement progress is absent or malformed";
            if (value == null) return false;
            var fully = AchievementFullyField.GetValue(value) as IList<string>;
            var ids = AchievementIdsField.GetValue(value) as IList<string>;
            var counters = AchievementCountsField.GetValue(value) as IList<int>;
            if (!TryValidateIdentifiers(fully, MaxRootIds) ||
                !TryValidateIdentifiers(ids, MaxRootIds) || counters == null ||
                counters.Count != ids.Count || counters.Count > MaxRootIds)
                return false;

            var completedIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < ids.Count; i++)
                if (!completedIds.Add(ids[i]))
                {
                    error = "native shared campaign achievement IDs are duplicated";
                    return false;
                }
            var fullyCompletedIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < fully.Count; i++)
                if (!fullyCompletedIds.Add(fully[i]) || !completedIds.Contains(fully[i]))
                {
                    error = "native fully completed achievements do not match the progress vector";
                    return false;
                }

            for (int i = 0; i < counters.Count; i++)
                if (counters[i] < 0 || counters[i] > MaxAchievementCounter)
                    return false;

            // The three lists are campaign progress, not local Steam unlock
            // flags. Validate their exact parallel shape and retain every value;
            // no platform API is called during detached admission.
            error = string.Empty;
            return true;
        }

        private static bool TryValidateTechBranches(IList<int> branches)
        {
            if (branches == null || branches.Count > MaxRootIds) return false;
            for (int i = 0; i < branches.Count; i++)
                if (branches[i] < 0 || branches[i] > MaxTechBranchId)
                    return false;
            return true;
        }

        private static bool TryValidatePlayerInventory(GameSave save,
            bool includePlayerRootWrapper, out string error)
        {
            error = "native player-root resource record is absent";
            Item root = PlayerInventoryField.GetValue(save) as Item;
            if (root == null) return false;
            if (!StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.ItemCharacterPayloadId, root.GetType()))
            {
                error = "native player-root Item fields are unclassified";
                return false;
            }

            GameRes resources = ItemParamsField.GetValue(root) as GameRes;
            if (resources == null || !TryValidatePlayerGameRes(resources, out error))
                return false;

            // The player wrapper's GameRes was admitted separately above.
            // TryClaimPlayerRoot skips only that wrapper bag and still validates
            // every carried Item's atom and generation evidence without getters.
            // Its extra level corresponds only to GameSave._inventory itself.
            if (!NativeItemStateBoundary.TryClaimPlayerRoot(root,
                    ItemOwnershipContext.CampaignWorldState,
                    includePlayerRootWrapper, out _, out error))
                return false;

            int maxDepth = MaxPlayerInventoryDepth +
                (includePlayerRootWrapper
                    ? NativePlayerRootWrapperDepth : 0);

            var pending = new Stack<KeyValuePair<Item, int>>();
            var active = new HashSet<Item>(ReferenceIdentityComparer.Instance);
            pending.Push(new KeyValuePair<Item, int>(root, 0));
            int nodes = 0;
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                Item item = entry.Key;
                if (entry.Value < 0)
                {
                    active.Remove(item);
                    continue;
                }
                if (item == null || entry.Value > maxDepth || ++nodes > 8192 ||
                    !active.Add(item))
                {
                    error = "native player inventory is cyclic or exceeds its tree bounds";
                    return false;
                }

                if (!StateFieldRecordGuard.EnsureCoverage(
                        StateFieldManifest.ItemCharacterPayloadId, item.GetType()))
                {
                    error = "native carried item fields are unclassified";
                    return false;
                }
                if (!ReferenceEquals(item, root))
                {
                    GameRes parameters = ItemParamsField.GetValue(item) as GameRes;
                    if (parameters == null || !ValidateItemGameRes(parameters, out error))
                        return false;
                }

                pending.Push(new KeyValuePair<Item, int>(item, -1));
                if (!QueueItems(ItemInventoryField.GetValue(item) as IList<Item>,
                        entry.Value + 1, pending, false, out error) ||
                    !QueueItems(ItemSecondaryInventoryField.GetValue(item) as IList<Item>,
                        entry.Value + 1, pending, true, out error))
                    return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool QueueItems(IList<Item> children, int depth,
            Stack<KeyValuePair<Item, int>> pending, bool allowNull, out string error)
        {
            error = string.Empty;
            if (children == null) return true;
            if (children.Count > 1024)
            {
                error = "native carried-item collection exceeds its bound";
                return false;
            }
            for (int i = children.Count - 1; i >= 0; i--)
            {
                Item child = children[i];
                if (child == null)
                {
                    if (allowNull) continue;
                    error = "native primary carried-item collection contains a null entry";
                    return false;
                }
                pending.Push(new KeyValuePair<Item, int>(child, depth));
            }
            return true;
        }

        private static bool TryValidatePlayerGameRes(GameRes value, out string error)
        {
            error = "native player GameRes vectors are malformed";
            if (!StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, value.GetType()))
                return false;
            if (!TryReadGameRes(value, out List<string> keys, out List<float> values,
                    out float hp, out float progress, out float money, out float durability) ||
                keys.Count != values.Count || keys.Count > PlayerGameResJsonBoundary.MaxParameters ||
                !Finite(hp) || !Finite(progress) || !Finite(money) || !Finite(durability))
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                string raw = keys[i];
                if (string.IsNullOrEmpty(raw) || raw.Length > MaxIdLength ||
                    raw == "hp" || raw == "progress" || raw == "money" || raw == "durability" ||
                    !Finite(values[i]))
                    return false;
                string canonical = StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(raw);
                if (string.IsNullOrEmpty(canonical) || !seen.Add(canonical) ||
                    !StateOwnershipPolicy.TryClassifyPlayerGameResParameter(canonical, out _))
                {
                    error = "native player GameRes contains an unclassified or aliased resource key";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool ValidateItemGameRes(GameRes value, out string error)
        {
            error = "native carried-item GameRes is malformed";
            if (!StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, value.GetType()) ||
                !TryReadGameRes(value, out List<string> keys, out List<float> values,
                    out float hp, out float progress, out float money, out float durability) ||
                !Finite(hp) || !Finite(progress) || !Finite(money) || !Finite(durability) ||
                keys.Count != values.Count || keys.Count > ItemParameterAtomPolicy.MaxParameterAtoms)
                return false;

            return ItemParameterAtomPolicy.TryValidateAtoms(
                ItemOwnershipContext.SteamIdCharacterState, keys, values, out error);
        }

        private static bool TryReadGameRes(GameRes value, out List<string> keys,
            out List<float> values, out float hp, out float progress, out float money,
            out float durability)
        {
            keys = ResourceTypesField.GetValue(value) as List<string>;
            values = ResourceValuesField.GetValue(value) as List<float>;
            hp = (float)ResourceHpField.GetValue(value);
            progress = (float)ResourceProgressField.GetValue(value);
            money = (float)ResourceMoneyField.GetValue(value);
            durability = (float)ResourceDurabilityField.GetValue(value);
            return keys != null && values != null && keys.Count <= 2048 && values.Count <= 2048;
        }

        private static bool TryValidateMovementPaths(SerializableGameMap map, out string error)
        {
            error = "native map movement paths are unavailable";
            if (map == null || MapWgosField == null) return false;
            var wgos = MapWgosField.GetValue(map) as IList<SerializableWGO>;
            if (wgos == null || wgos.Count > CampaignMapStateBoundary.MaxWgos) return false;
            for (int i = 0; i < wgos.Count; i++)
            {
                SerializableWGO wgo = wgos[i];
                if (!NativeEmbeddedSaveJsonBoundary.TryValidateMovementPath(
                        wgo.movement_component.cur_astar_path, out error))
                {
                    error = "map WGO[" + i + "] movement path: " + error;
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool TryValidateIdentifiers(IList<string> values, int maximum)
        {
            if (values == null || values.Count > maximum) return false;
            for (int i = 0; i < values.Count; i++)
                if (!IsBoundedNullableId(values[i]) || string.IsNullOrEmpty(values[i])) return false;
            return true;
        }

        private static bool IsBoundedNullableId(string value) =>
            value == null || value.Length <= MaxIdLength;

        private static bool Finite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class ReferenceIdentityComparer : IEqualityComparer<Item>
        {
            internal static readonly ReferenceIdentityComparer Instance = new ReferenceIdentityComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }

    /// <summary>
    /// Validates the exact bounded JSON profile emitted by the code-owned
    /// JsonUtilityHelper<Vector3> probe before MovementComponent later calls its
    /// native list decoder. No input is passed to FromJsonList during preflight.
    /// </summary>
    internal static class NativeEmbeddedSaveJsonBoundary
    {
        private const int MaxPathBytes = 4 * 1024 * 1024;
        private const int MaxPathItems = 65536;
        private const int MaxPathTokens = 262144;

        private sealed class PathProfile
        {
            internal string ArrayProperty;
            internal bool RootArray;
            internal bool PointArray;
        }

        private static readonly PathProfile profile = ProbePathProfile();

        internal static bool TryValidateMovementPath(string json, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json)) return true;
            if (json.Length > MaxPathBytes || EncodingBytes(json) > MaxPathBytes || profile == null ||
                !ItemJsonSyntaxValidation.IsValid(json, 4, out _))
            {
                error = "embedded movement JSON has no bounded admitted profile";
                return false;
            }

            try
            {
                if (!UniquePropertiesAndTokenBound(json))
                {
                    error = "embedded movement JSON contains duplicate fields or excess tokens";
                    return false;
                }
                JToken token = JToken.Parse(json);
                JArray points;
                if (profile.RootArray)
                    points = token as JArray;
                else if (token is JObject root && root.Count == 1 &&
                    root[profile.ArrayProperty] is JArray wrapped)
                    points = wrapped;
                else
                    points = null;
                if (points == null || points.Count > MaxPathItems)
                {
                    error = "embedded movement JSON is not the probed bounded Vector3 list shape";
                    return false;
                }
                foreach (JToken point in points)
                    if (!TryValidatePoint(point, profile.PointArray))
                    {
                        error = "embedded movement JSON contains an invalid Vector3";
                        return false;
                    }
                return true;
            }
            catch (Exception)
            {
                error = "embedded movement JSON could not be inspected safely";
                return false;
            }
        }

        private static PathProfile ProbePathProfile()
        {
            try
            {
                var sentinel = new Vector3(13.25f, -7.5f, 101.125f);
                string json = JsonUtilityHelper.ToJsonList<Vector3>(new List<Vector3> { sentinel });
                if (string.IsNullOrEmpty(json) || EncodingBytes(json) > MaxPathBytes ||
                    !ItemJsonSyntaxValidation.IsValid(json, 4, out _) ||
                    !UniquePropertiesAndTokenBound(json))
                    return null;
                JToken token = JToken.Parse(json);
                var result = new PathProfile();
                JArray points = token as JArray;
                if (points != null)
                    result.RootArray = true;
                else if (token is JObject wrapper && wrapper.Count == 1 &&
                    wrapper.Properties().FirstOrDefault()?.Value is JArray wrapped)
                {
                    result.ArrayProperty = wrapper.Properties().First().Name;
                    points = wrapped;
                }
                if (points == null || points.Count != 1) return null;
                JToken point = points[0];
                if (point is JArray array && array.Count == 3 &&
                    Matches(array[0], sentinel.x) && Matches(array[1], sentinel.y) &&
                    Matches(array[2], sentinel.z))
                    result.PointArray = true;
                else if (point is JObject obj && obj.Count == 3 &&
                    Matches(obj["x"], sentinel.x) && Matches(obj["y"], sentinel.y) &&
                    Matches(obj["z"], sentinel.z))
                    result.PointArray = false;
                else
                    return null;
                return result;
            }
            catch (Exception) { return null; }
        }

        private static bool TryValidatePoint(JToken token, bool pointArray)
        {
            if (pointArray)
            {
                var values = token as JArray;
                return values != null && values.Count == 3 &&
                    IsFiniteFloat(values[0]) && IsFiniteFloat(values[1]) && IsFiniteFloat(values[2]);
            }
            var obj = token as JObject;
            return obj != null && obj.Count == 3 &&
                obj["x"] != null && obj["y"] != null && obj["z"] != null &&
                IsFiniteFloat(obj["x"]) && IsFiniteFloat(obj["y"]) && IsFiniteFloat(obj["z"]);
        }

        private static bool IsFiniteFloat(JToken token)
        {
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
                return false;
            // JToken.ToString() follows the current UI culture for numeric
            // JValues on some Newtonsoft builds. Read the typed scalar directly
            // so a decimal-comma locale cannot make valid movement coordinates
            // fail preflight or alter their interpretation.
            if (!(token is JValue scalar))
                return false;
            double value;
            try
            {
                value = Convert.ToDouble(scalar.Value,
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception) { return false; }
            return !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) <= float.MaxValue;
        }

        private static bool Matches(JToken token, float expected) =>
            IsFiniteFloat(token) && (float)(double)token == expected;

        private static bool UniquePropertiesAndTokenBound(string json)
        {
            var objects = new Stack<HashSet<string>>();
            int count = 0;
            using (var text = new System.IO.StringReader(json))
            using (var reader = new JsonTextReader(text)
            {
                MaxDepth = 4,
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double
            })
            {
                while (reader.Read())
                {
                    if (++count > MaxPathTokens || reader.TokenType == JsonToken.Comment)
                        return false;
                    if (reader.TokenType == JsonToken.StartObject)
                        objects.Push(new HashSet<string>(StringComparer.Ordinal));
                    else if (reader.TokenType == JsonToken.EndObject)
                    {
                        if (objects.Count == 0) return false;
                        objects.Pop();
                    }
                    else if (reader.TokenType == JsonToken.PropertyName &&
                        (objects.Count == 0 || !objects.Peek().Add((string)reader.Value)))
                        return false;
                }
            }
            return objects.Count == 0;
        }

        private static int EncodingBytes(string value) => System.Text.Encoding.UTF8.GetByteCount(value);
    }
}
