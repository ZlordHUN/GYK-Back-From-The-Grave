using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Closed address parser and exact-node resolver for artifact custody v1.
    /// Locators address a node only inside the already admitted profile or
    /// native-save roots supplied by the caller; they do not establish identity.
    /// </summary>
    internal static class NativeArtifactItemLocator
    {
        internal const string ItemAdapterId = "native.item-json";
        internal const uint ItemAdapterVersion = 1U;
        internal const int MaximumPathSegments = 16;
        private const int MaximumProfileRootItems = 1024;
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags PrivateInstance = BindingFlags.Instance |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly FieldInfo PlayerInventoryField =
            typeof(GameSave).GetField("_inventory", PrivateInstance);
        private static readonly FieldInfo MapWgosField =
            typeof(SerializableGameMap).GetField("_wgos", PrivateInstance);
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type", InstanceFields);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v", InstanceFields);

        private const int MaximumItemTreeNodes = 8192;
        private const int MaximumItemTreeDepth = 4;
        private const int MaximumItemChildren = 1024;
        private const int MaximumAggregateSemanticNodes = 1048576;
        private const int MaximumSingleItemDataBytes = 4 * 1024 * 1024;
        private const int MaximumAggregateItemDataBytes = 16 * 1024 * 1024;
        private const int MaximumItemParameterAtoms = 512;
        private const int MaximumCraftQueueRowsPerWgo = 4096;
        private static readonly FieldInfo GameResHpField = FindGameResField("_hp", "hp");
        private static readonly FieldInfo GameResProgressField = FindGameResField("_progress", "progress");
        private static readonly FieldInfo GameResMoneyField = FindGameResField("_money", "money");
        private static readonly FieldInfo GameResDurabilityField = FindGameResField("_durability", "durability");

        private static FieldInfo FindGameResField(string nativeName, string fixtureName)
        {
            return typeof(GameRes).GetField(nativeName, InstanceFields) ??
                typeof(GameRes).GetField(fixtureName, InstanceFields);
        }

        /// <summary>
        /// Callback-free semantic pin for the exact lossless subtree emitted by
        /// native Item.ToJSON. Native JSON omits secondary_inventory, so this
        /// pin refuses any nonempty secondary collection at any serialized node.
        /// </summary>
        internal sealed class ItemContentPin
        {
            private readonly ItemNodePin[] nodes;
            private readonly bool containsNullSecondarySlots;

            private ItemContentPin(ItemNodePin[] exactNodes,
                bool exactContainsNullSecondarySlots)
            {
                nodes = exactNodes;
                containsNullSecondarySlots = exactContainsNullSecondarySlots;
            }
            internal int NodeCount => nodes == null ? 0 : nodes.Length;
            internal Item GetItem(int index) => nodes[index].ItemReference;
            internal bool ContainsNullSecondarySlots => containsNullSecondarySlots;

            internal static bool TryCapture(Item root, out ItemContentPin pin) =>
                TryCapture(root, true, out pin);

            internal static bool TryCapture(Item root, bool requireLosslessJson,
                out ItemContentPin pin)
            {
                return TryCapture(root, requireLosslessJson, false,
                    MaximumItemTreeDepth, out pin);
            }

            internal static bool TryCapture(Item root, bool requireLosslessJson,
                bool allowNullSecondarySlots, out ItemContentPin pin)
            {
                return TryCapture(root, requireLosslessJson,
                    allowNullSecondarySlots, MaximumItemTreeDepth, out pin);
            }

            internal static bool TryCapture(Item root, bool requireLosslessJson,
                bool allowNullSecondarySlots, int maximumDepth,
                out ItemContentPin pin)
            {
                pin = null;
                if (root == null || maximumDepth < 0 ||
                    maximumDepth > MaximumItemTreeDepth + 1 ||
                    requireLosslessJson && allowNullSecondarySlots) return false;
                try
                {
                    var candidate = new List<ItemNodePin>();
                    var active = new HashSet<Item>(ItemReferenceComparer.Instance);
                    var seen = new HashSet<Item>(ItemReferenceComparer.Instance);
                    var pending = new Stack<ItemVisit>();
                    bool containsNullSecondarySlots = false;
                    pending.Push(new ItemVisit(root, 0, false));
                    while (pending.Count != 0)
                    {
                        ItemVisit visit = pending.Pop();
                        if (visit.Exit)
                        {
                            active.Remove(visit.Item);
                            continue;
                        }
                        if (visit.Item == null || visit.Depth > maximumDepth ||
                            candidate.Count >= MaximumItemTreeNodes ||
                            !active.Add(visit.Item) || !seen.Add(visit.Item) ||
                            !ItemNodePin.TryCapture(visit.Item, requireLosslessJson,
                                out ItemNodePin node))
                            return false;
                        candidate.Add(node);
                        pending.Push(new ItemVisit(visit.Item, visit.Depth, true));
                        List<Item> children = visit.Item.inventory;
                        List<Item> secondary = visit.Item.secondary_inventory;
                        if (children != null && (children.Count > MaximumItemChildren ||
                            visit.Depth == maximumDepth && children.Count != 0))
                            return false;
                        if (secondary != null)
                        {
                            if (secondary.Count > MaximumItemChildren) return false;
                            if (visit.Depth == maximumDepth)
                                for (int i = 0; i < secondary.Count; i++)
                                    if (secondary[i] != null) return false;
                        }
                        if (!requireLosslessJson && secondary != null)
                            for (int i = secondary.Count - 1; i >= 0; i--)
                            {
                                Item child = secondary[i];
                                if (child == null)
                                {
                                    if (!allowNullSecondarySlots) return false;
                                    containsNullSecondarySlots = true;
                                    continue;
                                }
                                pending.Push(new ItemVisit(child, visit.Depth + 1, false));
                            }
                        if (children == null) continue;
                        for (int i = children.Count - 1; i >= 0; i--)
                        {
                            Item child = children[i];
                            if (child == null) return false;
                            pending.Push(new ItemVisit(child, visit.Depth + 1, false));
                        }
                    }
                    pin = new ItemContentPin(candidate.ToArray(),
                        containsNullSecondarySlots);
                    return pin.IsStillCurrent();
                }
                catch (Exception) { return false; }
            }

            internal bool IsStillCurrent()
            {
                if (nodes == null || nodes.Length == 0) return false;
                for (int i = 0; i < nodes.Length; i++)
                    if (nodes[i] == null || !nodes[i].IsStillCurrent()) return false;
                return true;
            }
        }

        internal sealed class ItemContentPinSet
        {
            private readonly List<ItemContentPin> pins = new List<ItemContentPin>();
            private readonly HashSet<Item> pinnedItems =
                new HashSet<Item>(ItemReferenceComparer.Instance);
            private long nodeCount;
            internal bool TryAdd(ItemContentPin pin)
            {
                if (pin == null || pin.NodeCount <= 0 || !pin.IsStillCurrent()) return false;
                bool hasNewItem = false;
                for (int i = 0; i < pin.NodeCount; i++)
                    if (!pinnedItems.Contains(pin.GetItem(i))) { hasNewItem = true; break; }
                if (!hasNewItem) return true;
                if (nodeCount > MaximumAggregateSemanticNodes - pin.NodeCount) return false;
                pins.Add(pin);
                nodeCount += pin.NodeCount;
                for (int i = 0; i < pin.NodeCount; i++) pinnedItems.Add(pin.GetItem(i));
                return true;
            }
            internal bool Overlaps(ItemContentPin pin)
            {
                if (pin == null) return false;
                for (int i = 0; i < pin.NodeCount; i++)
                    if (pinnedItems.Contains(pin.GetItem(i))) return true;
                return false;
            }
            internal bool IsStillCurrent()
            {
                for (int i = 0; i < pins.Count; i++)
                    if (pins[i] == null || !pins[i].IsStillCurrent()) return false;
                return true;
            }
        }

        private struct ItemVisit
        {
            internal ItemVisit(Item item, int depth, bool exit)
            { Item = item; Depth = depth; Exit = exit; }
            internal Item Item { get; }
            internal int Depth { get; }
            internal bool Exit { get; }
        }

        private sealed class ItemReferenceComparer : IEqualityComparer<Item>
        {
            internal static readonly ItemReferenceComparer Instance = new ItemReferenceComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private sealed class ItemNodePin
        {
            private readonly Item item;
            private readonly string id;
            private readonly string subName;
            private readonly string dropZone;
            private readonly int value;
            private readonly int linkedId;
            private readonly int chanceGroup;
            private readonly ItemDefinition.EquipmentType equippedAs;
            private readonly bool isUnique;
            private readonly long workerId;
            private readonly SmartExpression minValue;
            private readonly SmartExpression maxValue;
            private readonly SmartExpression selfChance;
            private readonly SmartExpression commonChance;
            private readonly ExpressionPin minValuePin;
            private readonly ExpressionPin maxValuePin;
            private readonly ExpressionPin selfChancePin;
            private readonly ExpressionPin commonChancePin;
            private readonly List<string> qualities;
            private readonly string[] qualityRows;
            private readonly List<Item> inventory;
            private readonly Item[] inventoryRows;
            private readonly List<Item> secondaryInventory;
            private readonly Item[] secondaryRows;
            private readonly GameRes parameters;
            private readonly List<string> parameterTypes;
            private readonly string[] parameterTypeRows;
            private readonly List<float> parameterValues;
            private readonly float[] parameterValueRows;
            private readonly float hp;
            private readonly float progress;
            private readonly float money;
            private readonly float durability;

            private ItemNodePin(Item source)
            {
                item = source;
                id = source.id;
                subName = source.sub_name;
                dropZone = source.drop_zone_id;
                value = source.value;
                linkedId = source.linked_id;
                chanceGroup = source.chance_group;
                equippedAs = source.equipped_as;
                isUnique = source.is_unique;
                workerId = source.worker_unique_id;
                minValue = source.min_value;
                maxValue = source.max_value;
                selfChance = source.self_chance;
                commonChance = source.common_chance;
                minValuePin = ExpressionPin.Capture(minValue);
                maxValuePin = ExpressionPin.Capture(maxValue);
                selfChancePin = ExpressionPin.Capture(selfChance);
                commonChancePin = ExpressionPin.Capture(commonChance);
                qualities = source.multiquality_items;
                qualityRows = qualities == null ? null : qualities.ToArray();
                inventory = source.inventory;
                inventoryRows = inventory == null ? null : inventory.ToArray();
                secondaryInventory = source.secondary_inventory;
                secondaryRows = secondaryInventory == null ? null : secondaryInventory.ToArray();
                parameters = source.GetParams();
                if (parameters == null || GameResTypesField == null || GameResValuesField == null)
                    throw new InvalidDataException("Item parameter schema is unavailable");
                parameterTypes = GameResTypesField.GetValue(parameters) as List<string>;
                parameterValues = GameResValuesField.GetValue(parameters) as List<float>;
                if (parameterTypes == null || parameterValues == null ||
                    parameterTypes.Count != parameterValues.Count ||
                    parameterTypes.Count > MaximumItemParameterAtoms ||
                    GameResHpField == null || GameResProgressField == null ||
                    GameResMoneyField == null || GameResDurabilityField == null)
                    throw new InvalidDataException("Item parameter vectors are invalid");
                parameterTypeRows = parameterTypes.ToArray();
                parameterValueRows = parameterValues.ToArray();
                hp = (float)GameResHpField.GetValue(parameters);
                progress = (float)GameResProgressField.GetValue(parameters);
                money = (float)GameResMoneyField.GetValue(parameters);
                durability = (float)GameResDurabilityField.GetValue(parameters);
            }

            internal static bool TryCapture(Item value, bool requireLosslessJson,
                out ItemNodePin pin)
            {
                pin = null;
                if (value == null || requireLosslessJson && value.secondary_inventory != null &&
                    value.secondary_inventory.Count != 0) return false;
                try
                {
                    pin = new ItemNodePin(value);
                    return pin.minValuePin != null && pin.maxValuePin != null &&
                        pin.selfChancePin != null && pin.commonChancePin != null &&
                        pin.IsStillCurrent();
                }
                catch (Exception) { pin = null; return false; }
            }

            internal Item ItemReference => item;

            internal bool IsStillCurrent()
            {
                if (item.id != id || item.sub_name != subName ||
                    item.drop_zone_id != dropZone || item.value != value ||
                    item.linked_id != linkedId || item.chance_group != chanceGroup ||
                    item.equipped_as != equippedAs || item.is_unique != isUnique ||
                    item.worker_unique_id != workerId ||
                    !ReferenceEquals(item.min_value, minValue) ||
                    !ReferenceEquals(item.max_value, maxValue) ||
                    !ReferenceEquals(item.self_chance, selfChance) ||
                    !ReferenceEquals(item.common_chance, commonChance) ||
                    !minValuePin.IsStillCurrent(minValue) || !maxValuePin.IsStillCurrent(maxValue) ||
                    !selfChancePin.IsStillCurrent(selfChance) ||
                    !commonChancePin.IsStillCurrent(commonChance) ||
                    !ReferenceEquals(item.multiquality_items, qualities) ||
                    !SameStrings(qualities, qualityRows) ||
                    !ReferenceEquals(item.inventory, inventory) ||
                    !SameItems(inventory, inventoryRows) ||
                    !ReferenceEquals(item.secondary_inventory, secondaryInventory) ||
                    !SameItems(secondaryInventory, secondaryRows) ||
                    !ReferenceEquals(item.GetParams(), parameters) ||
                    !ReferenceEquals(GameResTypesField.GetValue(parameters), parameterTypes) ||
                    !ReferenceEquals(GameResValuesField.GetValue(parameters), parameterValues) ||
                    !SameStrings(parameterTypes, parameterTypeRows) ||
                    !SameFloats(parameterValues, parameterValueRows) ||
                    ((float)GameResHpField.GetValue(parameters)) != hp ||
                    ((float)GameResProgressField.GetValue(parameters)) != progress ||
                    ((float)GameResMoneyField.GetValue(parameters)) != money ||
                    ((float)GameResDurabilityField.GetValue(parameters)) != durability)
                    return false;
                return true;
            }

            private static bool SameItems(List<Item> values, Item[] expected)
            {
                if (expected == null) return values == null;
                if (values == null || values.Count != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (!ReferenceEquals(values[i], expected[i])) return false;
                return true;
            }

            private static bool SameStrings(List<string> values, string[] expected)
            {
                if (expected == null) return values == null;
                if (values == null || values.Count != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (!string.Equals(values[i], expected[i], StringComparison.Ordinal)) return false;
                return true;
            }

            private static bool SameFloats(List<float> values, float[] expected)
            {
                if (values == null || expected == null || values.Count != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (!values[i].Equals(expected[i])) return false;
                return true;
            }
        }

        private sealed class ExpressionPin
        {
            private static readonly BindingFlags ExpressionFields = BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private static readonly FieldInfo TextField = typeof(SmartExpression).GetField(
                "_expression", ExpressionFields);
            private static readonly FieldInfo SimplifiedField = typeof(SmartExpression).GetField(
                "_simplified", ExpressionFields);
            private static readonly FieldInfo CachedField = typeof(SmartExpression).GetField(
                "_simpified_float", ExpressionFields);
            private static readonly FieldInfo DefaultField = typeof(SmartExpression).GetField(
                "default_value", ExpressionFields);
            private readonly string text;
            private readonly bool present;
            private readonly bool simplified;
            private readonly float cached;
            private readonly float defaultValue;
            private ExpressionPin(string expressionText, bool isSimplified, float cachedValue,
                float expressionDefault)
            { present = true; text = expressionText; simplified = isSimplified; cached = cachedValue; defaultValue = expressionDefault; }
            private ExpressionPin() { }
            internal static ExpressionPin Capture(SmartExpression expression)
            {
                if (expression == null) return new ExpressionPin();
                if (expression.GetType() != typeof(SmartExpression) ||
                    TextField == null || SimplifiedField == null || CachedField == null ||
                    DefaultField == null) return null;
                return new ExpressionPin((string)TextField.GetValue(expression),
                    (bool)SimplifiedField.GetValue(expression),
                    (float)CachedField.GetValue(expression),
                    (float)DefaultField.GetValue(expression));
            }
            internal bool IsStillCurrent(SmartExpression expression)
            {
                if (!present) return expression == null;
                return expression != null && expression.GetType() == typeof(SmartExpression) &&
                    string.Equals((string)TextField.GetValue(expression), text, StringComparison.Ordinal) &&
                    (bool)SimplifiedField.GetValue(expression) == simplified &&
                    ((float)CachedField.GetValue(expression)).Equals(cached) &&
                    ((float)DefaultField.GetValue(expression)).Equals(defaultValue);
            }
        }

        internal sealed class Location
        {
            private readonly ItemPathStep[] path;

            internal Location(string locator, Item item, List<Item> rootList,
                int rootIndex, List<Item> leafList, int leafIndex,
                bool overheadRoot, string persistentNativeId,
                ItemPathStep[] ownedPath)
            {
                Locator = locator;
                Item = item;
                RootList = rootList;
                RootIndex = rootIndex;
                LeafList = leafList;
                LeafIndex = leafIndex;
                IsOverheadRoot = overheadRoot;
                PersistentNativeId = persistentNativeId;
                path = ownedPath;
            }

            internal string Locator { get; }
            internal Item Item { get; }
            internal List<Item> RootList { get; }
            internal int RootIndex { get; }
            internal List<Item> LeafList { get; }
            internal int LeafIndex { get; }
            internal bool IsOverheadRoot { get; }
            internal string PersistentNativeId { get; }

            internal Item[] GetPathItems()
            {
                if (path == null || path.Length == 0) return Array.Empty<Item>();
                var result = new Item[path.Length];
                for (int i = 0; i < path.Length; i++) result[i] = path[i].Expected;
                return result;
            }

            internal bool IsStillCurrent()
            {
                if (Item == null || path == null || path.Length == 0) return false;
                for (int i = 0; i < path.Length; i++)
                    if (!path[i].IsStillCurrent()) return false;
                return ReferenceEquals(path[path.Length - 1].Expected, Item);
            }

            internal bool IsAncestorOf(Location other)
            {
                if (other == null || ReferenceEquals(this, other)) return false;
                for (int i = 0; i < other.path.Length - 1; i++)
                    if (ReferenceEquals(Item, other.path[i].Expected)) return true;
                return false;
            }
        }

        /// <summary>
        /// Callback-free snapshot of the serialized craft record and its mutable
        /// reference children. Boxing SerializableCraft only copies its list and
        /// result references, so queue entries and result scalars need their own
        /// bounded snapshots.
        /// </summary>
        private sealed class CraftRecordPin
        {
            private readonly SerializableWGO.SerializableCraft snapshot;
            private readonly List<CraftComponent.CraftQueueItem> queue;
            private readonly CraftComponent.CraftQueueItem[] queueRows;
            private readonly string[] queueIds;
            private readonly int[] queueAmounts;
            private readonly bool[] queueInfinite;
            private readonly bool[] queueGratitude;
            private readonly CraftDefinition.MultiqualityCraftResult result;
            private readonly float[] resultValues;

            private CraftRecordPin(SerializableWGO.SerializableCraft exact,
                CraftComponent.CraftQueueItem[] exactQueueRows,
                string[] exactQueueIds, int[] exactQueueAmounts,
                bool[] exactQueueInfinite, bool[] exactQueueGratitude,
                CraftDefinition.MultiqualityCraftResult exactResult,
                float[] exactResultValues)
            {
                snapshot = exact;
                queue = exact.queue;
                queueRows = exactQueueRows;
                queueIds = exactQueueIds;
                queueAmounts = exactQueueAmounts;
                queueInfinite = exactQueueInfinite;
                queueGratitude = exactQueueGratitude;
                result = exactResult;
                resultValues = exactResultValues;
            }

            internal static bool TryCapture(SerializableWGO.SerializableCraft value,
                ref long aggregateQueueRows, out CraftRecordPin pin)
            {
                pin = null;
                try
                {
                    List<CraftComponent.CraftQueueItem> queue = value.queue;
                    CraftComponent.CraftQueueItem[] rows = null;
                    string[] ids = null;
                    int[] amounts = null;
                    bool[] infinite = null;
                    bool[] gratitude = null;
                    if (queue != null)
                    {
                        int count = queue.Count;
                        if (count > MaximumCraftQueueRowsPerWgo ||
                            aggregateQueueRows > CampaignMapStateBoundary.MaxTotalItemNodes - count)
                            return false;
                        rows = queue.ToArray();
                        ids = new string[count];
                        amounts = new int[count];
                        infinite = new bool[count];
                        gratitude = new bool[count];
                        for (int i = 0; i < count; i++)
                        {
                            CraftComponent.CraftQueueItem row = rows[i];
                            if (row == null) return false;
                            ids[i] = row.id;
                            amounts[i] = row.n;
                            infinite[i] = row.infinite;
                            gratitude[i] = row.is_gratitude_points_craft;
                        }
                        aggregateQueueRows += count;
                    }

                    CraftDefinition.MultiqualityCraftResult result =
                        value.multiquality_craft_result;
                    float[] resultValues = null;
                    if (result != null)
                    {
                        resultValues = new[] { result.value_items, result.value_perks,
                            result.value_difficulty, result.qp_1, result.qp_2, result.qp_3 };
                    }
                    pin = new CraftRecordPin(value, rows, ids, amounts, infinite,
                        gratitude, result, resultValues);
                    return pin.IsStillCurrent(value);
                }
                catch (Exception) { pin = null; return false; }
            }

            internal bool IsStillCurrent(SerializableWGO.SerializableCraft current)
            {
                if (current.available != snapshot.available ||
                    current.is_crafting != snapshot.is_crafting ||
                    !string.Equals(current.cur_craft_id, snapshot.cur_craft_id,
                        StringComparison.Ordinal) ||
                    !string.Equals(current.cur_item_id, snapshot.cur_item_id,
                        StringComparison.Ordinal) ||
                    !SameFloat(current.cur_item_dur, snapshot.cur_item_dur) ||
                    !string.Equals(current.dur_item_id, snapshot.dur_item_id,
                        StringComparison.Ordinal) ||
                    !SameFloat(current.dur_item_dur, snapshot.dur_item_dur) ||
                    !string.Equals(current.multiquality_item_id,
                        snapshot.multiquality_item_id, StringComparison.Ordinal) ||
                    !ReferenceEquals(current.multiquality_craft_result, result) ||
                    current.craft_amount != snapshot.craft_amount ||
                    !string.Equals(current.last_craft_id, snapshot.last_craft_id,
                        StringComparison.Ordinal) ||
                    !string.Equals(current.last_craft_id_2, snapshot.last_craft_id_2,
                        StringComparison.Ordinal) ||
                    current.cur_last_craft_slot != snapshot.cur_last_craft_slot ||
                    !ReferenceEquals(current.queue, queue) ||
                    !ReferenceEquals(current.cur_craft_items_used,
                        snapshot.cur_craft_items_used) ||
                    current.is_gratitude_points_spent_for_craft !=
                        snapshot.is_gratitude_points_spent_for_craft)
                    return false;

                if (queueRows == null)
                {
                    if (queue != null) return false;
                }
                else
                {
                    if (queue == null || queue.Count != queueRows.Length) return false;
                    for (int i = 0; i < queueRows.Length; i++)
                    {
                        CraftComponent.CraftQueueItem row = queue[i];
                        if (!ReferenceEquals(row, queueRows[i]) || row == null ||
                            !string.Equals(row.id, queueIds[i], StringComparison.Ordinal) ||
                            row.n != queueAmounts[i] || row.infinite != queueInfinite[i] ||
                            row.is_gratitude_points_craft != queueGratitude[i]) return false;
                    }
                }

                if (resultValues == null) return result == null;
                return result != null &&
                    SameFloat(result.value_items, resultValues[0]) &&
                    SameFloat(result.value_perks, resultValues[1]) &&
                    SameFloat(result.value_difficulty, resultValues[2]) &&
                    SameFloat(result.qp_1, resultValues[3]) &&
                    SameFloat(result.qp_2, resultValues[4]) &&
                    SameFloat(result.qp_3, resultValues[5]);
            }

            private static bool SameFloat(float left, float right) =>
                BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(right), 0);
        }

        internal sealed class NativeSaveRoots
        {
            private readonly GameSave save;
            private readonly Item playerRoot;
            private bool playerContainsNullSecondarySlots;
            private readonly List<Item> playerInventory;
            private readonly Item[] playerInventoryRows;
            private readonly List<Item> playerToolbelt;
            private readonly Item[] playerToolbeltRows;
            private readonly SerializableGameMap map;
            private readonly List<SerializableWGO> wgos;
            private readonly SerializableWGO[] wgoRows;
            private readonly GameBalance campaignBalance;
            private readonly ObjectDefinition[] campaignChestDefinitions;
            private readonly bool[] campaignChestRoots;
            private readonly HashSet<Item> campaignChestItems =
                new HashSet<Item>(ItemReferenceComparer.Instance);
            private readonly List<Item>[] wgoCraftItemLists;
            private readonly Item[][] wgoCraftItemRows;
            private readonly Item[] wgoItemDataRoots;
            private readonly bool[] wgoItemDataRootDecoded;
            private readonly CraftRecordPin[] wgoCraftPins;
            private readonly List<GameSave.SavedDropItem> drops;
            private readonly GameSave.SavedDropItem[] dropRows;
            private readonly ItemContentPinSet semanticPins = new ItemContentPinSet();

            private NativeSaveRoots(GameSave exactSave, Item ownedPlayerRoot,
                bool allowNullPlayerSecondarySlots,
                List<Item> ownedPlayerInventory, Item[] ownedPlayerInventoryRows,
                List<Item> ownedPlayerToolbelt, Item[] ownedPlayerToolbeltRows,
                SerializableGameMap ownedMap, List<SerializableWGO> ownedWgos,
                SerializableWGO[] ownedWgoRows, GameBalance ownedCampaignBalance,
                ObjectDefinition[] ownedCampaignChestDefinitions,
                bool[] ownedCampaignChestRoots,
                List<Item>[] ownedWgoCraftItemLists, Item[][] ownedWgoCraftItemRows,
                Item[] ownedWgoItemDataRoots, bool[] ownedWgoItemDataRootDecoded,
                CraftRecordPin[] ownedWgoCraftPins,
                List<GameSave.SavedDropItem> ownedDrops,
                GameSave.SavedDropItem[] ownedDropRows)
            {
                save = exactSave;
                playerRoot = ownedPlayerRoot;
                playerInventory = ownedPlayerInventory;
                playerInventoryRows = ownedPlayerInventoryRows;
                playerToolbelt = ownedPlayerToolbelt;
                playerToolbeltRows = ownedPlayerToolbeltRows;
                map = ownedMap;
                wgos = ownedWgos;
                wgoRows = ownedWgoRows;
                campaignBalance = ownedCampaignBalance;
                campaignChestDefinitions = ownedCampaignChestDefinitions;
                campaignChestRoots = ownedCampaignChestRoots;
                wgoCraftItemLists = ownedWgoCraftItemLists;
                wgoCraftItemRows = ownedWgoCraftItemRows;
                wgoItemDataRoots = ownedWgoItemDataRoots;
                wgoItemDataRootDecoded = ownedWgoItemDataRootDecoded;
                wgoCraftPins = ownedWgoCraftPins;
                drops = ownedDrops;
                dropRows = ownedDropRows;
            }

            internal Item PlayerRoot => playerRoot;
            internal bool PlayerContainsNullSecondarySlots =>
                playerContainsNullSecondarySlots;
            internal List<Item> PlayerInventory => playerInventory;
            internal List<Item> PlayerToolbelt => playerToolbelt;
            internal List<SerializableWGO> Wgos => wgos;
            internal List<GameSave.SavedDropItem> Drops => drops;
            internal ItemContentPinSet SemanticPins => semanticPins;

            private static bool[] FindCampaignChestRootsWithSecondarySlots(
                SerializableWGO[] rows, GameBalance balance,
                ObjectDefinition[] definitions)
            {
                var eligible = new bool[rows.Length];
                if (balance == null) return eligible;
                var uidCounts = new Dictionary<long, int>();
                for (int i = 0; i < rows.Length; i++)
                {
                    long uid = rows[i].unique_id;
                    if (uid <= 0L) continue;
                    uidCounts.TryGetValue(uid, out int count);
                    uidCounts[uid] = count + 1;
                }
                for (int i = 0; i < rows.Length; i++)
                {
                    SerializableWGO row = rows[i];
                    if (row.unique_id <= 0L ||
                        !uidCounts.TryGetValue(row.unique_id, out int count) || count != 1 ||
                        row.item == null || !string.IsNullOrEmpty(row.item_data) ||
                        string.IsNullOrEmpty(row.obj_id) || row.obj_id == "0") continue;
                    try
                    {
                        ObjectDefinition definition =
                            balance.GetDataOrNull<ObjectDefinition>(row.obj_id);
                        if (definition == null ||
                            definition.interaction_type !=
                                ObjectDefinition.InteractionType.Chest ||
                            !HasSecondaryInventorySlots(row.item)) continue;
                        definitions[i] = definition;
                        eligible[i] = true;
                    }
                    catch (Exception) { }
                }
                return eligible;
            }

            private static bool HasSecondaryInventorySlots(Item root)
            {
                var pending = new Stack<KeyValuePair<Item, int>>();
                var seen = new HashSet<Item>(ItemReferenceComparer.Instance);
                pending.Push(new KeyValuePair<Item, int>(root, 0));
                while (pending.Count != 0)
                {
                    KeyValuePair<Item, int> entry = pending.Pop();
                    Item item = entry.Key;
                    if (item == null || entry.Value < 0 ||
                        entry.Value > MaximumItemTreeDepth ||
                        seen.Count >= MaximumItemTreeNodes || !seen.Add(item))
                        return false;
                    if (item.secondary_inventory != null &&
                        item.secondary_inventory.Count != 0) return true;
                    List<Item> primary = item.inventory;
                    if (primary != null)
                    {
                        if (primary.Count > MaximumItemChildren) return false;
                        for (int i = primary.Count - 1; i >= 0; i--)
                            pending.Push(new KeyValuePair<Item, int>(primary[i],
                                entry.Value + 1));
                    }
                }
                return false;
            }

            internal static bool TryCapture(GameSave exactSave,
                out NativeSaveRoots roots)
            {
                return TryCapture(exactSave, false, out roots);
            }

            internal static bool TryCapture(GameSave exactSave,
                bool allowNullPlayerSecondarySlots, out NativeSaveRoots roots)
            {
                roots = null;
                if (exactSave == null || PlayerInventoryField == null ||
                    PlayerInventoryField.FieldType != typeof(Item) || MapWgosField == null ||
                    MapWgosField.FieldType != typeof(List<SerializableWGO>)) return false;
                try
                {
                    Item player = PlayerInventoryField.GetValue(exactSave) as Item;
                    SerializableGameMap map = exactSave.map;
                    if (player == null || map == null) return false;
                    List<Item> playerInventory = player.inventory;
                    List<Item> playerToolbelt = player.secondary_inventory;
                    var wgos = MapWgosField.GetValue(map) as List<SerializableWGO>;
                    var drops = exactSave.drops;
                    if (playerInventory == null || playerToolbelt == null ||
                        playerInventory.Count > MaximumProfileRootItems ||
                        playerToolbelt.Count > MaximumProfileRootItems ||
                        wgos == null || drops == null ||
                        wgos.Count > CampaignMapStateBoundary.MaxWgos ||
                        drops.Count > SavedWorldRecordBoundary.MaxRecords) return false;
                    var playerInventoryRows = playerInventory.ToArray();
                    var playerToolbeltRows = playerToolbelt.ToArray();
                    var wgoRows = wgos.ToArray();
                    GameBalance campaignBalance = GameBalance.me;
                    var campaignChestDefinitions =
                        new ObjectDefinition[wgoRows.Length];
                    bool[] campaignChestRoots = FindCampaignChestRootsWithSecondarySlots(
                        wgoRows, campaignBalance, campaignChestDefinitions);
                    var wgoCraftItemLists = new List<Item>[wgoRows.Length];
                    var wgoCraftItemRows = new Item[wgoRows.Length][];
                    var wgoItemDataRoots = new Item[wgoRows.Length];
                    var wgoItemDataRootDecoded = new bool[wgoRows.Length];
                    var wgoCraftPins = new CraftRecordPin[wgoRows.Length];
                    long totalCraftItems = 0L;
                    long totalCraftQueueRows = 0L;
                    int totalItemDataBytes = 0;
                    for (int i = 0; i < wgoRows.Length; i++)
                    {
                        string itemData = wgoRows[i].item_data;
                        if (!string.IsNullOrEmpty(itemData))
                        {
                            int itemDataBytes = Encoding.UTF8.GetByteCount(itemData);
                            if (itemDataBytes <= 0 || itemDataBytes > MaximumSingleItemDataBytes ||
                                totalItemDataBytes > MaximumAggregateItemDataBytes - itemDataBytes)
                                return false;
                            totalItemDataBytes += itemDataBytes;
                        }
                        if (!CraftRecordPin.TryCapture(wgoRows[i].craft,
                                ref totalCraftQueueRows, out wgoCraftPins[i])) return false;
                        List<Item> craftItems = wgoRows[i].craft.cur_craft_items_used;
                        wgoCraftItemLists[i] = craftItems;
                        if (craftItems == null) continue;
                        totalCraftItems += craftItems.Count;
                        if (totalCraftItems > CampaignMapStateBoundary.MaxTotalItemNodes)
                            return false;
                        wgoCraftItemRows[i] = craftItems.ToArray();
                    }
                    var dropRows = drops.ToArray();
                    roots = new NativeSaveRoots(exactSave, player,
                        allowNullPlayerSecondarySlots,
                        playerInventory, playerInventoryRows, playerToolbelt,
                        playerToolbeltRows, map, wgos, wgoRows, campaignBalance,
                        campaignChestDefinitions, campaignChestRoots,
                        wgoCraftItemLists, wgoCraftItemRows, wgoItemDataRoots,
                        wgoItemDataRootDecoded, wgoCraftPins,
                        drops, dropRows);

                    // Pin every already-materialized save root before the first
                    // callback-capable legacy item_data decode. WGO rows and
                    // craft records are value copies whose child references still
                    // alias the live save, so capture every craft/drop/item now.
                    if (!roots.TryPinItem(player,
                            allowNullPlayerSecondarySlots,
                            allowNullPlayerSecondarySlots
                                ? MaximumItemTreeDepth + 1
                                : MaximumItemTreeDepth)) return false;
                    for (int i = 0; i < wgoRows.Length; i++)
                    {
                        if (wgoRows[i].item != null)
                        {
                            bool pinned = campaignChestRoots[i]
                                ? roots.TryPinCampaignChestRoot(i, wgoRows[i].item)
                                : roots.TryPinItem(wgoRows[i].item);
                            if (!pinned) return false;
                        }
                        Item[] craftRows = wgoCraftItemRows[i];
                        if (craftRows != null)
                            for (int j = 0; j < craftRows.Length; j++)
                                if (craftRows[j] == null || !roots.TryPinItem(craftRows[j]))
                                    return false;
                    }
                    for (int i = 0; i < dropRows.Length; i++)
                        if (dropRows[i].res == null || !roots.TryPinItem(dropRows[i].res))
                            return false;
                    if (!roots.IsStillCurrent()) return false;

                    // Decode one legacy root at a time. The callback-free world
                    // snapshot already covers every live root; immediately pin
                    // each detached result and recheck it with all prior roots
                    // before another native decode can run.
                    for (int i = 0; i < wgoRows.Length; i++)
                    {
                        string itemData = wgoRows[i].item_data;
                        if (string.IsNullOrEmpty(itemData)) continue;
                        if (!roots.IsStillCurrent() ||
                            !BoundedItemJson.TryDeserialize(itemData, false,
                                ItemOwnershipContext.CampaignWorldState,
                                out Item decodedRoot, out _) || decodedRoot == null ||
                            !roots.TryAddDecodedItemDataRoot(i, decodedRoot)) return false;
                    }
                    return roots.AreAllItemDataRootsDecoded() && roots.IsStillCurrent();
                }
                catch (Exception) { return false; }
            }

            /// <summary>Callback-free root and addressed-record fence.</summary>
            internal bool IsStillCurrent()
            {
                try
                {
                    if (!IsRootShellCurrent()) return false;
                    for (int i = 0; i < playerInventoryRows.Length; i++)
                        if (!ReferenceEquals(playerInventory[i], playerInventoryRows[i])) return false;
                    for (int i = 0; i < playerToolbeltRows.Length; i++)
                        if (!ReferenceEquals(playerToolbelt[i], playerToolbeltRows[i])) return false;
                    for (int i = 0; i < wgoRows.Length; i++)
                    {
                        SerializableWGO current = wgos[i];
                        SerializableWGO expected = wgoRows[i];
                        List<Item> currentCraftItems = current.craft.cur_craft_items_used;
                        if (current.unique_id != expected.unique_id ||
                            !IsCampaignChestRowCurrent(i, current) ||
                            wgoCraftPins[i] == null ||
                            !wgoCraftPins[i].IsStillCurrent(current.craft) ||
                            !ReferenceEquals(current.item, expected.item) ||
                            !ReferenceEquals(currentCraftItems, wgoCraftItemLists[i]) ||
                            !string.Equals(current.item_data, expected.item_data,
                                StringComparison.Ordinal)) return false;
                        bool hasItemData = !string.IsNullOrEmpty(expected.item_data);
                        if (wgoItemDataRootDecoded[i])
                        {
                            if (!hasItemData || wgoItemDataRoots[i] == null) return false;
                        }
                        else if (wgoItemDataRoots[i] != null) return false;
                        Item[] expectedCraftRows = wgoCraftItemRows[i];
                        if (expectedCraftRows != null)
                        {
                            if (currentCraftItems == null ||
                                currentCraftItems.Count != expectedCraftRows.Length) return false;
                            for (int craftIndex = 0; craftIndex < expectedCraftRows.Length;
                                 craftIndex++)
                                if (!ReferenceEquals(currentCraftItems[craftIndex],
                                        expectedCraftRows[craftIndex])) return false;
                        }
                        else if (currentCraftItems != null && currentCraftItems.Count != 0)
                            return false;
                    }
                    for (int i = 0; i < dropRows.Length; i++)
                    {
                        GameSave.SavedDropItem current = drops[i];
                        GameSave.SavedDropItem expected = dropRows[i];
                        if (!ReferenceEquals(current.res, expected.res) ||
                            current.pos.x != expected.pos.x ||
                            current.pos.y != expected.pos.y ||
                            current.pos.z != expected.pos.z ||
                            !string.Equals(current.zone_id, expected.zone_id,
                                StringComparison.Ordinal)) return false;
                    }
                    return semanticPins.IsStillCurrent();
                }
                catch (Exception) { return false; }
            }

            private bool TryAddDecodedItemDataRoot(int index, Item decodedRoot)
            {
                if (decodedRoot == null || index < 0 || index >= wgoRows.Length ||
                    string.IsNullOrEmpty(wgoRows[index].item_data) ||
                    wgoItemDataRootDecoded[index] || wgoItemDataRoots[index] != null ||
                    !IsStillCurrent() || !TryPinItem(decodedRoot)) return false;
                wgoItemDataRoots[index] = decodedRoot;
                wgoItemDataRootDecoded[index] = true;
                return IsStillCurrent();
            }

            private bool AreAllItemDataRootsDecoded()
            {
                for (int i = 0; i < wgoRows.Length; i++)
                {
                    bool hasItemData = !string.IsNullOrEmpty(wgoRows[i].item_data);
                    if (hasItemData != wgoItemDataRootDecoded[i] ||
                        hasItemData != (wgoItemDataRoots[i] != null)) return false;
                }
                return true;
            }

            private bool IsCampaignChestRowCurrent(int index,
                SerializableWGO current)
            {
                if (index < 0 || index >= campaignChestRoots.Length) return false;
                if (!campaignChestRoots[index]) return true;
                SerializableWGO expected = wgoRows[index];
                if (campaignBalance == null ||
                    !ReferenceEquals(GameBalance.me, campaignBalance) ||
                    current.unique_id != expected.unique_id ||
                    !string.Equals(current.obj_id, expected.obj_id,
                        StringComparison.Ordinal) ||
                    !string.Equals(current.item_data, expected.item_data,
                        StringComparison.Ordinal) ||
                    !ReferenceEquals(current.item, expected.item) ||
                    !string.IsNullOrEmpty(expected.item_data) ||
                    campaignChestDefinitions[index] == null) return false;
                try
                {
                    ObjectDefinition definition =
                        campaignBalance.GetDataOrNull<ObjectDefinition>(expected.obj_id);
                    return ReferenceEquals(definition,
                            campaignChestDefinitions[index]) &&
                        definition.interaction_type ==
                            ObjectDefinition.InteractionType.Chest;
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// O(1) top-level reference/count fence for callback intervals. Full
            /// graph and retained semantic pins are checked once at terminal gates.
            /// </summary>
            internal bool IsRootShellCurrent()
            {
                try
                {
                    return ReferenceEquals(PlayerInventoryField.GetValue(save), playerRoot) &&
                        ReferenceEquals(save.map, map) && ReferenceEquals(save.drops, drops) &&
                        ReferenceEquals(playerRoot.inventory, playerInventory) &&
                        ReferenceEquals(playerRoot.secondary_inventory, playerToolbelt) &&
                        playerInventory.Count == playerInventoryRows.Length &&
                        playerToolbelt.Count == playerToolbeltRows.Length &&
                        ReferenceEquals(MapWgosField.GetValue(map), wgos) &&
                        wgos.Count == wgoRows.Length && drops.Count == dropRows.Length;
                }
                catch (Exception) { return false; }
            }

            internal bool TryAddSemanticPin(ItemContentPin pin)
            {
                return IsRootShellCurrent() && semanticPins.TryAdd(pin);
            }

            internal bool TryPinLocation(Location location) =>
                TryPinLocation(location, allowNestedPersonalItems: false);

            internal bool TryPinLocation(Location location,
                bool allowNestedPersonalItems)
            {
                if (location == null || !IsLocationCurrent(location)) return false;
                if (allowNestedPersonalItems &&
                    !ReferenceEquals(location.RootList, playerInventory) &&
                    !ReferenceEquals(location.RootList, playerToolbelt)) return false;
                Item[] path = location.GetPathItems();
                if (path == null || path.Length == 0) return false;
                for (int i = 0; i < path.Length; i++)
                {
                    bool pinned = allowNestedPersonalItems
                        ? TryPinItem(path[i], requireLosslessJson: false,
                            allowNullSecondarySlots: true,
                            maximumDepth: MaximumItemTreeDepth)
                        : TryPinItem(path[i]);
                    if (!pinned) return false;
                }
                return IsLocationCurrent(location);
            }

            internal bool TryPinItem(Item item) => TryPinItem(item,
                requireLosslessJson: true, allowNullSecondarySlots: false,
                maximumDepth: MaximumItemTreeDepth);

            internal bool TryPinItem(Item item, bool allowNestedPersonalItems)
            {
                if (!allowNestedPersonalItems) return TryPinItem(item);
                if (item == null || !IsRootShellCurrent() ||
                    !ContainsReference(playerInventoryRows, item) &&
                    !ContainsReference(playerToolbeltRows, item)) return false;
                return TryPinItem(item, requireLosslessJson: false,
                    allowNullSecondarySlots: true,
                    maximumDepth: MaximumItemTreeDepth);
            }

            private bool TryPinCampaignChestRoot(int index, Item item)
            {
                if (index < 0 || index >= campaignChestRoots.Length ||
                    !campaignChestRoots[index] || item == null ||
                    !ReferenceEquals(item, wgoRows[index].item) ||
                    !IsRootShellCurrent() ||
                    !IsCampaignChestRowCurrent(index, wgos[index]) ||
                    !ItemContentPin.TryCapture(item, requireLosslessJson: false,
                        allowNullSecondarySlots: true,
                        maximumDepth: MaximumItemTreeDepth,
                        out ItemContentPin pin) || semanticPins.Overlaps(pin))
                    return false;
                for (int i = 0; i < pin.NodeCount; i++)
                    if (!campaignChestItems.Add(pin.GetItem(i))) return false;
                return TryAddSemanticPin(pin) && IsRootShellCurrent();
            }

            internal bool IsCampaignChestItemLocation(Location location,
                out bool rootSecondaryCarried)
            {
                rootSecondaryCarried = false;
                if (location == null || !IsLocationCurrent(location) ||
                    !IsCanonical(location.Locator, out string[] parts) ||
                    parts.Length < 5 || parts[0] != "world" ||
                    parts[1] != "map" || parts[2] != "wgo" ||
                    !TryIndex(parts[3], out int wgoIndex) ||
                    wgoIndex >= campaignChestRoots.Length ||
                    !campaignChestRoots[wgoIndex] || parts[4] != "item")
                    return false;
                Item[] path = location.GetPathItems();
                if (path == null || path.Length == 0 ||
                    !ReferenceEquals(path[0], wgoRows[wgoIndex].item)) return false;
                for (int i = 0; i < path.Length; i++)
                    if (!campaignChestItems.Contains(path[i])) return false;
                rootSecondaryCarried = parts.Length == 5;
                return IsLocationCurrent(location);
            }

            internal bool TryPinCampaignChestLocation(Location location)
            {
                if (!IsCampaignChestItemLocation(location, out _)) return false;
                Item[] path = location.GetPathItems();
                if (path == null || path.Length == 0) return false;
                for (int i = 0; i < path.Length; i++)
                    if (!campaignChestItems.Contains(path[i])) return false;
                return IsLocationCurrent(location);
            }

            private bool TryPinItem(Item item, bool allowNullSecondarySlots,
                int maximumDepth)
            {
                return TryPinItem(item, requireLosslessJson: false,
                    allowNullSecondarySlots: allowNullSecondarySlots,
                    maximumDepth: maximumDepth);
            }

            private bool TryPinItem(Item item, bool requireLosslessJson,
                bool allowNullSecondarySlots, int maximumDepth)
            {
                if (item == null || !IsRootShellCurrent()) return false;
                if (!ItemContentPin.TryCapture(item, requireLosslessJson,
                        allowNullSecondarySlots, maximumDepth,
                        out ItemContentPin pin) ||
                    OverlapsCampaignChestItems(pin) ||
                    !TryAddSemanticPin(pin)) return false;
                if (ReferenceEquals(item, playerRoot))
                    playerContainsNullSecondarySlots =
                        pin.ContainsNullSecondarySlots;
                return true;
            }

            private bool OverlapsCampaignChestItems(ItemContentPin pin)
            {
                if (pin == null) return true;
                for (int i = 0; i < pin.NodeCount; i++)
                    if (campaignChestItems.Contains(pin.GetItem(i))) return true;
                return false;
            }

            private static bool ContainsReference(Item[] items, Item item)
            {
                if (items == null || item == null) return false;
                for (int i = 0; i < items.Length; i++)
                    if (ReferenceEquals(items[i], item)) return true;
                return false;
            }

            internal bool IsLocationCurrent(Location location)
            {
                if (location == null || !location.IsStillCurrent() || !IsRootShellCurrent())
                    return false;
                try
                {
                    if (ReferenceEquals(location.RootList, playerInventory) ||
                        ReferenceEquals(location.RootList, playerToolbelt))
                        return location.IsStillCurrent();
                    if (!IsCanonical(location.Locator, out string[] parts) ||
                        parts.Length < 2 || parts[0] != "world") return false;
                    if (parts[1] == "map" && parts.Length >= 5 && parts[2] == "wgo" &&
                        TryIndex(parts[3], out int wgoIndex) && wgoIndex < wgoRows.Length)
                    {
                        SerializableWGO actual = wgos[wgoIndex];
                        SerializableWGO expected = wgoRows[wgoIndex];
                        return actual.unique_id == expected.unique_id &&
                            IsCampaignChestRowCurrent(wgoIndex, actual) &&
                            ReferenceEquals(actual.item, expected.item) &&
                            string.Equals(actual.item_data, expected.item_data,
                                StringComparison.Ordinal) &&
                            ReferenceEquals(actual.craft.cur_craft_items_used,
                                wgoCraftItemLists[wgoIndex]) && location.IsStillCurrent();
                    }
                    if (parts[1] == "drops" && parts.Length >= 4 &&
                        TryIndex(parts[2], out int dropIndex) && dropIndex < dropRows.Length)
                    {
                        GameSave.SavedDropItem actual = drops[dropIndex];
                        GameSave.SavedDropItem expected = dropRows[dropIndex];
                        return ReferenceEquals(actual.res, expected.res) &&
                            actual.pos.x == expected.pos.x && actual.pos.y == expected.pos.y &&
                            actual.pos.z == expected.pos.z &&
                            string.Equals(actual.zone_id, expected.zone_id,
                                StringComparison.Ordinal) && location.IsStillCurrent();
                    }
                    return false;
                }
                catch (Exception) { return false; }
            }

            internal bool TryResolveWorld(string locator, out Location location,
                out string error)
            {
                location = null;
                error = "native artifact locator is not in the closed v1 grammar";
                if (!IsCanonical(locator, out string[] parts)) return false;
                if (parts.Length < 4 || parts[0] != "world") return false;

                if (parts[1] == "map")
                {
                    if (parts.Length < 5 || parts[2] != "wgo" ||
                        !TryIndex(parts[3], out int wgoIndex) || wgoIndex >= wgoRows.Length)
                        return false;
                    SerializableWGO wgo = wgoRows[wgoIndex];
                    Item rootItem;
                    string persistentId = null;
                    int nestedOffset;
                    if (parts[4] == "item" && parts.Length >= 5)
                    {
                        if (!string.IsNullOrEmpty(wgo.item_data))
                        {
                            error = "native WGO has an ambiguous binary and legacy Item root";
                            return false;
                        }
                        rootItem = wgo.item;
                        nestedOffset = 5;
                        persistentId = CanonicalPersistentId(wgo.unique_id);
                    }
                    else if (parts[4] == "item_data" && parts.Length >= 5)
                    {
                        if (string.IsNullOrEmpty(wgo.item_data) || wgo.unique_id <= 0L)
                        {
                            error = "legacy native WGO Item root is absent or has no exact identity";
                            return false;
                        }
                        rootItem = wgoItemDataRoots[wgoIndex];
                        if (rootItem == null) return false;
                        nestedOffset = 5;
                        persistentId = CanonicalPersistentId(wgo.unique_id);
                        if (rootItem == null) return false;
                        return TryResolveNested(locator, parts, nestedOffset,
                            rootItem, null, -1, false, persistentId,
                            out location, out error);
                    }
                    else if (parts[4] == "craft" && parts.Length >= 7 &&
                        parts[5] == "cur_craft_items_used" &&
                        TryIndex(parts[6], out int craftIndex))
                    {
                        List<Item> craftItems = wgo.craft.cur_craft_items_used;
                        if (craftItems == null || craftIndex >= craftItems.Count) return false;
                        return TryResolveListRoot(locator, parts, 7, craftItems,
                            craftIndex, CanonicalPersistentId(wgo.unique_id),
                            out location, out error);
                    }
                    else return false;

                    if (rootItem == null || parts.Length < nestedOffset) return false;
                    return TryResolveNested(locator, parts, nestedOffset, rootItem,
                        null, -1, false, persistentId, out location, out error);
                }

                if (parts[1] == "drops" && parts.Length >= 4 &&
                    TryIndex(parts[2], out int dropIndex) && dropIndex < dropRows.Length &&
                    parts[3] == "res")
                {
                    GameSave.SavedDropItem drop = dropRows[dropIndex];
                    if (drop.res == null) return false;
                    return TryResolveNested(locator, parts, 4, drop.res,
                        null, -1, false, null, out location, out error);
                }
                return false;
            }

            internal bool TryResolveSavedHostShadow(string profileLocator,
                ProfileRoots profileRoots, bool profileHasOverhead,
                out Location location, out string nativeLocator, out string error)
            {
                location = null;
                nativeLocator = null;
                error = "saved-host artifact locator has no native shadow Item root";
                if (profileRoots == null || !IsCanonical(profileLocator, out string[] parts) || parts.Length < 2 ||
                    parts[0] != "profile") return false;
                if (parts[1] == "inventory" && parts.Length >= 3 &&
                    TryIndex(parts[2], out int index))
                {
                    nativeLocator = "native/player/inventory/" + FormatIndex(index) +
                        JoinSuffix(parts, 3);
                    return TryResolveListRoot(nativeLocator, parts, 3, playerInventory,
                        index, null, out location, out error);
                }
                if (parts[1] == "toolbelt" && parts.Length >= 3 &&
                    TryIndex(parts[2], out index))
                {
                    nativeLocator = "native/player/toolbelt/" + FormatIndex(index) +
                        JoinSuffix(parts, 3);
                    return TryResolveListRoot(nativeLocator, parts, 3, playerToolbelt,
                        index, null, out location, out error);
                }
                if (parts[1] == "overhead" && profileHasOverhead &&
                    profileRoots.Overhead != null)
                {
                    int appendedIndex = profileRoots.Inventory.Count;
                    if (playerInventory.Count != appendedIndex + 1) return false;
                    nativeLocator = "native/player/inventory/" + FormatIndex(appendedIndex) +
                        JoinSuffix(parts, 2);
                    var nativeParts = new string[parts.Length + 2];
                    nativeParts[0] = "native";
                    nativeParts[1] = "player";
                    nativeParts[2] = "inventory";
                    nativeParts[3] = FormatIndex(appendedIndex);
                    Array.Copy(parts, 2, nativeParts, 4, parts.Length - 2);
                    return TryResolveListRoot(nativeLocator, nativeParts, 4,
                        playerInventory, appendedIndex, null, out location, out error,
                        overheadRoot: parts.Length == 2);
                }
                return false;
            }
        }

        internal sealed class ProfileRoots
        {
            internal ProfileRoots(List<Item> inventory, List<Item> toolbelt,
                Item overhead)
            {
                Inventory = inventory;
                Toolbelt = toolbelt;
                Overhead = overhead;
            }

            internal List<Item> Inventory { get; }
            internal List<Item> Toolbelt { get; }
            internal Item Overhead { get; }
        }

        internal sealed class ItemPathStep
        {
            internal ItemPathStep(List<Item> list, int index, Item expected,
                Item parent, bool secondary)
            {
                List = list;
                Index = index;
                Expected = expected;
                Parent = parent;
                Secondary = secondary;
            }

            internal List<Item> List { get; }
            internal int Index { get; }
            internal Item Expected { get; }
            internal Item Parent { get; }
            internal bool Secondary { get; }

            internal bool IsStillCurrent()
            {
                if (List == null) return Parent == null && Index == -1;
                if (List == null || Index < 0 || Index >= List.Count ||
                    !ReferenceEquals(List[Index], Expected)) return false;
                return Parent == null || ReferenceEquals(
                    Secondary ? Parent.secondary_inventory : Parent.inventory, List);
            }
        }

        internal static bool TryResolveProfile(string locator, ProfileRoots roots,
            out Location location, out string error)
        {
            location = null;
            error = "profile artifact locator is not in the closed v1 grammar";
            if (roots == null || !IsCanonical(locator, out string[] parts) ||
                parts.Length < 2 || parts[0] != "profile") return false;
            if (parts[1] == "overhead" && parts.Length >= 2)
            {
                if (roots.Overhead == null) return false;
                return TryResolveNested(locator, parts, 2, roots.Overhead,
                    null, -1, true, null, out location, out error);
            }
            if (parts.Length < 3 || !TryIndex(parts[2], out int index)) return false;
            List<Item> list = parts[1] == "inventory" ? roots.Inventory :
                parts[1] == "toolbelt" ? roots.Toolbelt : null;
            if (list == null) return false;
            return TryResolveListRoot(locator, parts, 3, list, index, null,
                out location, out error);
        }

        private static bool TryResolveListRoot(string locator, string[] parts,
            int nestedOffset, List<Item> rootList, int rootIndex,
            string persistentNativeId, out Location location, out string error,
            bool overheadRoot = false)
        {
            location = null;
            error = "artifact locator root is absent";
            if (rootList == null || rootIndex < 0 || rootIndex >= rootList.Count) return false;
            Item root = rootList[rootIndex];
            if (root == null) return false;
            var path = new List<ItemPathStep>();
            path.Add(new ItemPathStep(rootList, rootIndex, root, null, false));
            return TryResolveNested(locator, parts, nestedOffset, root,
                rootList, rootIndex, overheadRoot, persistentNativeId,
                out location, out error, path);
        }

        private static bool TryResolveNested(string locator, string[] parts,
            int nestedOffset, Item root, List<Item> rootList, int rootIndex,
            bool overheadRoot, string persistentNativeId,
            out Location location, out string error,
            List<ItemPathStep> path = null)
        {
            location = null;
            error = "nested artifact locator is malformed or absent";
            if (root == null || nestedOffset < 0 || nestedOffset > parts.Length) return false;
            path = path ?? new List<ItemPathStep>();
            if (rootList == null && path.Count == 0)
                path.Add(new ItemPathStep(null, -1, root, null, false));
            Item current = root;
            while (nestedOffset < parts.Length)
            {
                if (nestedOffset + 1 >= parts.Length) return false;
                bool secondary;
                if (parts[nestedOffset] == "inventory") secondary = false;
                else if (parts[nestedOffset] == "secondary_inventory") secondary = true;
                else return false;
                if (!TryIndex(parts[nestedOffset + 1], out int index)) return false;
                List<Item> children = secondary ? current.secondary_inventory : current.inventory;
                if (children == null || index >= children.Count || children[index] == null) return false;
                Item child = children[index];
                path.Add(new ItemPathStep(children, index, child, current, secondary));
                current = child;
                nestedOffset += 2;
                if (path.Count > MaximumPathSegments) return false;
            }
            ItemPathStep leaf = path[path.Count - 1];
            location = new Location(locator, current, rootList, rootIndex,
                leaf.List, leaf.Index, overheadRoot && path.Count == 1,
                persistentNativeId, path.ToArray());
            error = string.Empty;
            return true;
        }

        internal static bool IsCanonical(string locator, out string[] parts)
        {
            parts = null;
            if (string.IsNullOrEmpty(locator) ||
                locator.Length > ArtifactProjectionBinding.MaximumLocatorBytes ||
                locator[0] == '/' || locator[locator.Length - 1] == '/') return false;
            string[] split = locator.Split('/');
            if (split.Length < 2 || split.Length > MaximumPathSegments) return false;
            for (int i = 0; i < split.Length; i++)
            {
                string part = split[i];
                if (string.IsNullOrEmpty(part)) return false;
                for (int j = 0; j < part.Length; j++)
                    if (part[j] < '\u0021' || part[j] > '\u007e') return false;
            }
            parts = split;
            return true;
        }

        internal static bool TryIndex(string text, out int value)
        {
            value = -1;
            if (string.IsNullOrEmpty(text) ||
                (text.Length > 1 && text[0] == '0')) return false;
            for (int i = 0; i < text.Length; i++)
                if (text[i] < '0' || text[i] > '9') return false;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
                    out value) || value < 0) return false;
            return string.Equals(FormatIndex(value), text, StringComparison.Ordinal);
        }

        internal static string FormatIndex(int value) =>
            value.ToString(CultureInfo.InvariantCulture);

        internal static string CanonicalPersistentId(long value) => value > 0L
            ? value.ToString(CultureInfo.InvariantCulture) : null;

        private static string JoinSuffix(string[] parts, int start)
        {
            if (parts == null || start >= parts.Length) return string.Empty;
            var value = new System.Text.StringBuilder();
            for (int i = start; i < parts.Length; i++)
                value.Append('/').Append(parts[i]);
            return value.ToString();
        }
    }
}
