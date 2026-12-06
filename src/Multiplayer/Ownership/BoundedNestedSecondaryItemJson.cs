using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Opt-in profile representation for an Item tree whose secondary lists
    /// would otherwise be omitted by Item.ToJSON. Ordinary transfer and save
    /// callers continue to use BoundedItemJson and its explicit refusal.
    /// </summary>
    internal static class BoundedNestedSecondaryItemJson
    {
        private const int MaxProfileDocumentBytes = 8 * 1024 * 1024;
        internal const int MaxProfileEncodedItemBytes = 8 * 1024 * 1024;
        internal const int MaxCampaignChestItemBytes = BoundedItemJson.MaxEncodedItemUtf8Bytes;
        private const int MaxNodes = 8192;
        private const int MaxChildren = 1024;
        private const int MaxDepth = 4;
        private const int MaxTokens = 1000000;
        private const string ProfileMarker = "_gk_item_tree";
        private const string CampaignChestMarker = "_gk_campaign_chest_item_tree";
        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo ParameterTypesField =
            typeof(GameRes).GetField("_res_type", InstanceFields);
        private static readonly FieldInfo ParameterValuesField =
            typeof(GameRes).GetField("_res_v", InstanceFields);
        private static readonly FieldInfo ExpressionCacheField =
            typeof(SmartExpression).GetField("_simpified_float", InstanceFields);
        private static readonly FieldInfo ExpressionDefaultField =
            typeof(SmartExpression).GetField("default_value", InstanceFields);

        // A bounded summary of UTF-8 text, including the counts needed to
        // calculate its size when it is written as a JSON string. This avoids
        // building shadow JSON (which itself could be several megabytes) before
        // the preflight has admitted it.
        private struct TextSize
        {
            internal long Bytes;
            internal long Quotes;
            internal long Backslashes;
            internal long Controls;
            internal long JsonNetUnicodeEscapes;
            internal long JsonNetUnicodeExpansionBytes;

            internal static TextSize FromAscii(string text)
            {
                var size = new TextSize { Bytes = text.Length };
                for (int i = 0; i < text.Length; i++)
                {
                    char value = text[i];
                    if (value == '"') size.Quotes++;
                    else if (value == '\\') size.Backslashes++;
                    else if (value < 0x20) size.Controls++;
                    else if (value == '\u0085')
                    {
                        size.JsonNetUnicodeEscapes++;
                        size.JsonNetUnicodeExpansionBytes += 4;
                    }
                    else if (value == '\u2028' || value == '\u2029')
                    {
                        size.JsonNetUnicodeEscapes++;
                        size.JsonNetUnicodeExpansionBytes += 3;
                    }
                }
                return size;
            }

            internal static TextSize FromString(string text)
            {
                if (text == null) return default(TextSize);
                var size = new TextSize
                {
                    Bytes = Encoding.UTF8.GetByteCount(text)
                };
                for (int i = 0; i < text.Length; i++)
                {
                    char value = text[i];
                    if (value == '"') size.Quotes++;
                    else if (value == '\\') size.Backslashes++;
                    else if (value < 0x20) size.Controls++;
                    else if (value == '\u0085')
                    {
                        size.JsonNetUnicodeEscapes++;
                        size.JsonNetUnicodeExpansionBytes += 4;
                    }
                    else if (value == '\u2028' || value == '\u2029')
                    {
                        size.JsonNetUnicodeEscapes++;
                        size.JsonNetUnicodeExpansionBytes += 3;
                    }
                }
                return size;
            }

            public static TextSize operator +(TextSize left, TextSize right)
            {
                return new TextSize
                {
                    Bytes = left.Bytes + right.Bytes,
                    Quotes = left.Quotes + right.Quotes,
                    Backslashes = left.Backslashes + right.Backslashes,
                    Controls = left.Controls + right.Controls,
                    JsonNetUnicodeEscapes = left.JsonNetUnicodeEscapes +
                        right.JsonNetUnicodeEscapes,
                    JsonNetUnicodeExpansionBytes =
                        left.JsonNetUnicodeExpansionBytes +
                        right.JsonNetUnicodeExpansionBytes
                };
            }
        }

        private struct PrimarySizeNode
        {
            internal Item Item;
            internal int Depth;
        }

        private sealed class ItemIdentityComparer : IEqualityComparer<Item>
        {
            internal static readonly ItemIdentityComparer Instance =
                new ItemIdentityComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => RuntimeHelpers.GetHashCode(value);
        }

        private sealed class Wrapper
        {
            internal string Primary;
            // A null row means no secondary list. A non-null row retains every
            // slot, with null entries representing empty native slot positions.
            internal List<List<string>> SecondaryRows;
            internal int OuterTokens;
        }

        private sealed class LiveNode
        {
            internal Item Item;
            internal int[] PrimaryChildren;
            internal int SecondarySlotCount;
            internal bool HasSecondarySlots;
            internal bool IsSecondaryDocumentRoot;
            internal int PrimarySubtreeNodes;
            internal int PrimarySubtreeSecondaryLists;
            internal int PrimarySubtreeSecondarySlots;
            internal bool PrimarySubtreeHasSecondary;
        }

        private struct LiveWork
        {
            internal Item Item;
            internal int Parent;
            internal int ParentSlot;
            internal bool IsSecondaryDocumentRoot;
        }

        private enum ParseResult
        {
            Ordinary,
            Wrapped,
            Invalid
        }

        private struct CodecLane
        {
            internal ItemOwnershipContext Context;
            internal string Marker;
            internal int MaxDocumentBytes;
            internal int MaxEncodedBytes;
            internal string Name;
        }

        private static CodecLane ProfileLane => new CodecLane
        {
            Context = ItemOwnershipContext.SteamIdCharacterState,
            Marker = ProfileMarker,
            MaxDocumentBytes = MaxProfileDocumentBytes,
            MaxEncodedBytes = MaxProfileEncodedItemBytes,
            Name = "profile"
        };

        private static CodecLane CampaignChestLane => new CodecLane
        {
            Context = ItemOwnershipContext.CampaignWorldState,
            Marker = CampaignChestMarker,
            MaxDocumentBytes = MaxCampaignChestItemBytes,
            MaxEncodedBytes = MaxCampaignChestItemBytes,
            Name = "campaign chest"
        };

        /// <summary>
        /// Capture an Item for the current Steam-ID profile format. Trees without
        /// occupied secondary slots retain their exact native JSON spelling.
        /// Any tree with secondary slots uses an explicit bounded sidecar tree.
        /// </summary>
        internal static bool TrySerialize(Item item,
            ItemOwnershipContext context, Func<bool> isCurrent,
            out string json, out string error)
        {
            return TrySerialize(item, context, isCurrent, ProfileLane,
                rootSecondaryCarried: false, out json, out error);
        }

        /// <summary>
        /// Opt-in campaign chest encoding. Its marker and one-megabyte cap are
        /// separate from the Steam-ID profile representation; callers must
        /// additionally authenticate and classify the exact native chest.
        /// </summary>
        internal static bool TrySerializeCampaignChestItem(Item item,
            Func<bool> isCurrent, out string json, out string error)
        {
            return TrySerialize(item, ItemOwnershipContext.CampaignWorldState,
                isCurrent, CampaignChestLane, rootSecondaryCarried: false,
                out json, out error);
        }

        internal static bool TrySerializeCampaignChestRoot(Item item,
            Func<bool> isCurrent, out string json, out string error)
        {
            return TrySerialize(item, ItemOwnershipContext.CampaignWorldState,
                isCurrent, CampaignChestLane, rootSecondaryCarried: true,
                out json, out error);
        }

        private static bool TrySerialize(Item item,
            ItemOwnershipContext context, Func<bool> isCurrent, CodecLane lane,
            bool rootSecondaryCarried,
            out string json, out string error)
        {
            json = string.Empty;
            error = string.Empty;
            if (!EnsureLaneContext(context, lane, out error)) return false;
            if (item == null) return true;
            if (!IsCurrent(isCurrent))
            {
                error = "captured item owner changed before serialization";
                return false;
            }
            int encodedNodes = 0;
            int jsonTokens = 0;
            int encodedBytes = 0;
            if (!TryPreflightForSerialization(item, context, ref encodedNodes,
                    ref jsonTokens, ref encodedBytes, lane,
                    rootSecondaryCarried, out error) ||
                !ItemContentDigest.TryCompute(item, out byte[] beforeDigest,
                    out _))
            {
                if (string.IsNullOrEmpty(error))
                    error = "native item tree exceeds its bounded representation";
                return false;
            }
            if (!TryHasSecondarySlots(item, rootSecondaryCarried,
                    out bool hasSlots, out error))
                return false;

            string primary;
            if (hasSlots)
            {
                if (!NativeItemStateBoundary.TrySerializePrimaryForSecondaryTree(
                        item, context, isCurrent, out primary, out error))
                    return false;
                if (!TryBuildWrapper(item, primary, context, isCurrent, lane,
                        rootSecondaryCarried,
                        out json, out error))
                    return false;
            }
            else if (!NativeItemStateBoundary.TrySerializePrimaryForSecondaryTree(
                         item, context, isCurrent, out json, out error))
            {
                return false;
            }

            if (!IsCurrent(isCurrent) ||
                !ItemContentDigest.TryCompute(item, out byte[] afterDigest,
                    out _) || !SameBytes(beforeDigest, afterDigest))
            {
                json = string.Empty;
                error = "captured item tree changed during serialization";
                return false;
            }

            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            if (!TryValidateWithBudget(json, context, ref nodes, ref tokens,
                    ref bytes, lane, rootSecondaryCarried,
                    out _, out error))
            {
                json = string.Empty;
                return false;
            }
            return true;
        }

        internal static bool TryPreflightCampaignChestItemForSerialization(
            Item item, ref int encodedNodes, ref int jsonTokens,
            ref int encodedBytes, out string error)
        {
            return TryPreflightForSerialization(item,
                ItemOwnershipContext.CampaignWorldState, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, CampaignChestLane,
                rootSecondaryCarried: false, out error);
        }

        internal static bool TryPreflightCampaignChestRootForSerialization(
            Item item, ref int encodedNodes, ref int jsonTokens,
            ref int encodedBytes, out string error)
        {
            return TryPreflightForSerialization(item,
                ItemOwnershipContext.CampaignWorldState, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, CampaignChestLane,
                rootSecondaryCarried: true, out error);
        }

        /// <summary>
        /// Charges one live profile tree against the cumulative node and JSON
        /// token budgets before the native serializer can mutate its cache
        /// fields. This is also used across all inventory, toolbelt and overhead
        /// roots so a later root cannot discover a profile-wide overflow after
        /// earlier roots have already run Item.ToJSON.
        /// </summary>
        internal static bool TryPreflightForSerialization(Item item,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, out string error)
        {
            int encodedBytes = 0;
            return TryPreflightForSerialization(item, context, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, ProfileLane,
                rootSecondaryCarried: false, out error);
        }

        /// <summary>
        /// Charges one live profile tree against shared node, token and encoded
        /// byte budgets before native Item serialization can mutate its caches.
        /// The byte estimate includes the exact JSON escaping of text fields,
        /// native quoted primary children, nested sidecar wrappers and the
        /// BinaryWriter string prefix used by the profile body.
        /// </summary>
        internal static bool TryPreflightForSerialization(Item item,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, ref int encodedBytes, out string error)
        {
            return TryPreflightForSerialization(item, context, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, ProfileLane,
                rootSecondaryCarried: false, out error);
        }

        private static bool TryPreflightForSerialization(Item item,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, ref int encodedBytes, CodecLane lane,
            bool rootSecondaryCarried,
            out string error)
        {
            error = string.Empty;
            if (!EnsureLaneContext(context, lane, out error)) return false;
            int nextBytes = encodedBytes;
            if (nextBytes < 0 || nextBytes > lane.MaxEncodedBytes)
            {
                error = lane.Name + " item collection exceeds its cumulative byte budget";
                return false;
            }
            if (item == null)
            {
                int nextNodes = encodedNodes;
                if (nextNodes < 0 || nextNodes >= MaxNodes ||
                    jsonTokens < 0 || jsonTokens > MaxTokens)
                {
                    error = "profile item collection exceeds its cumulative node or token bound";
                    return false;
                }
                if (!TryChargeStringBytes(0, ref nextBytes, lane, out error))
                    return false;
                encodedNodes = nextNodes + 1;
                encodedBytes = nextBytes;
                return true;
            }
            if (encodedNodes < 0 || encodedNodes > MaxNodes || jsonTokens < 0 ||
                jsonTokens > MaxTokens ||
                !NativeItemStateBoundary.TryValidateForInstall(item, context,
                    out int nodeCount, out error) ||
                nodeCount > MaxNodes - encodedNodes ||
                !NativeItemStateBoundary.TryClaim(item, context, out _, out error) ||
                !ItemContentDigest.TryCompute(item, out _, out _))
            {
                if (string.IsNullOrEmpty(error))
                    error = "native item tree exceeds its bounded representation";
                return false;
            }

            try
            {
                if (!TryEstimateLiveTreeTokens(item, rootSecondaryCarried,
                        out int tokenEstimate,
                        out error) || tokenEstimate > MaxTokens - jsonTokens ||
                    !TryEstimateProfileDocument(item, 0, lane,
                        rootSecondaryCarried,
                        out TextSize documentSize, out error) ||
                    !TryChargeStringBytes(documentSize.Bytes,
                        ref nextBytes, lane, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = tokenEstimate > MaxTokens - jsonTokens
                        ? lane.Name + " item collection exceeds its cumulative token budget"
                            : "profile item document exceeds its byte bound";
                    return false;
                }
                encodedNodes += nodeCount;
                jsonTokens += tokenEstimate;
                encodedBytes = nextBytes;
                return true;
            }
            catch (Exception)
            {
                error = "native item tree budget could not be calculated safely";
                return false;
            }
        }

        private static bool TryEstimateLiveTreeTokens(Item root,
            bool rootSecondaryCarried,
            out int tokenEstimate, out string error)
        {
            tokenEstimate = 0;
            error = string.Empty;
            var nodes = new List<LiveNode>();
            var pending = new Stack<LiveWork>();
            pending.Push(new LiveWork
            {
                Item = root,
                Parent = -1,
                ParentSlot = -1
            });
            while (pending.Count > 0)
            {
                LiveWork entry = pending.Pop();
                Item item = entry.Item;
                if (item == null || nodes.Count >= MaxNodes)
                {
                    error = "native item tree exceeds its node bound";
                    return false;
                }
                int index = nodes.Count;
                var node = new LiveNode
                {
                    Item = item,
                    IsSecondaryDocumentRoot = entry.IsSecondaryDocumentRoot,
                    PrimaryChildren = new int[item.inventory == null
                        ? 0 : item.inventory.Count],
                    SecondarySlotCount = item.secondary_inventory == null ||
                        (rootSecondaryCarried && index == 0)
                        ? 0 : item.secondary_inventory.Count,
                    HasSecondarySlots = !(rootSecondaryCarried && index == 0) &&
                        item.secondary_inventory != null &&
                        item.secondary_inventory.Count > 0
                };
                nodes.Add(node);
                if (entry.Parent >= 0)
                    nodes[entry.Parent].PrimaryChildren[entry.ParentSlot] = index;

                // Push secondary roots before primary nodes so the primary
                // children can be stored as one ordered contiguous run.
                List<Item> secondary = rootSecondaryCarried && index == 0
                    ? null : item.secondary_inventory;
                if (secondary != null)
                    for (int slot = secondary.Count - 1; slot >= 0; slot--)
                        if (secondary[slot] != null)
                            pending.Push(new LiveWork
                            {
                                Item = secondary[slot],
                                Parent = -1,
                                ParentSlot = -1,
                                IsSecondaryDocumentRoot = true
                            });
                List<Item> primary = item.inventory;
                if (primary != null)
                    for (int slot = primary.Count - 1; slot >= 0; slot--)
                    {
                        if (primary[slot] == null)
                        {
                            error = "native primary inventory contains a null slot";
                            return false;
                        }
                        pending.Push(new LiveWork
                        {
                            Item = primary[slot],
                            Parent = index,
                            ParentSlot = slot
                        });
                    }
            }

            long tokens = 0;
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                LiveNode node = nodes[i];
                GameRes parameters = node.Item.GetParams();
                if (ParameterTypesField == null ||
                    ParameterTypesField.FieldType != typeof(List<string>) ||
                    parameters == null ||
                    !(ParameterTypesField.GetValue(parameters) is List<string> parameterTypes))
                {
                    error = "native item parameter list has an unsupported shape";
                    return false;
                }
                int parameterCount = parameterTypes.Count;
                int familyCount = node.Item.multiquality_items?.Count ?? 0;
                // Upper bound for all 17 admitted native Item fields, the four
                // maximum SmartExpression object shapes, GameRes's vectors and
                // scalars, and the multiquality array. The actual JSON often
                // omits null/default fields, so this remains safely conservative.
                tokens += 94L + (2L * parameterCount) + familyCount;
                node.PrimarySubtreeNodes = 1;
                node.PrimarySubtreeSecondaryLists = node.HasSecondarySlots ? 1 : 0;
                node.PrimarySubtreeSecondarySlots = node.SecondarySlotCount;
                node.PrimarySubtreeHasSecondary = node.HasSecondarySlots;
                for (int child = 0; child < node.PrimaryChildren.Length; child++)
                {
                    LiveNode primaryChild = nodes[node.PrimaryChildren[child]];
                    node.PrimarySubtreeNodes += primaryChild.PrimarySubtreeNodes;
                    node.PrimarySubtreeSecondaryLists +=
                        primaryChild.PrimarySubtreeSecondaryLists;
                    node.PrimarySubtreeSecondarySlots +=
                        primaryChild.PrimarySubtreeSecondarySlots;
                    node.PrimarySubtreeHasSecondary |=
                        primaryChild.PrimarySubtreeHasSecondary;
                }
                if (node.PrimarySubtreeHasSecondary &&
                    (i == 0 || node.IsSecondaryDocumentRoot))
                {
                    // Wrapper tokens: envelope + one row per primary node;
                    // non-empty rows add an array pair plus each preserved slot.
                    tokens += 10L + node.PrimarySubtreeNodes +
                        node.PrimarySubtreeSecondaryLists +
                        node.PrimarySubtreeSecondarySlots;
                }
                if (tokens > MaxTokens)
                {
                    error = "profile item tree exceeds its cumulative token budget";
                    return false;
                }
            }
            tokenEstimate = (int)tokens;
            return true;
        }

        private static bool TryEstimateProfileDocument(Item root, int baseDepth,
            CodecLane lane, bool rootSecondaryCarried,
            out TextSize documentSize, out string error)
        {
            documentSize = default(TextSize);
            error = string.Empty;
            if (root == null || baseDepth < 0 || baseDepth > MaxDepth)
            {
                error = "native item tree exceeds its depth bound";
                return false;
            }
            if (!TryEstimateNativeDocument(root, 0, out TextSize primary,
                    out error) ||
                primary.Bytes > BoundedItemJson.MaxEncodedItemUtf8Bytes)
            {
                if (string.IsNullOrEmpty(error))
                    error = "native primary item document exceeds its byte bound";
                return false;
            }

            if (!TryCollectPrimaryNodes(root, out List<PrimarySizeNode> primaryNodes,
                    out error))
                return false;
            bool hasSecondarySlots = false;
            for (int i = 0; i < primaryNodes.Count; i++)
            {
                List<Item> secondary = rootSecondaryCarried && i == 0
                    ? null : primaryNodes[i].Item.secondary_inventory;
                if (secondary != null && secondary.Count > 0)
                {
                    hasSecondarySlots = true;
                    break;
                }
            }
            if (!hasSecondarySlots)
            {
                documentSize = primary;
                return true;
            }

            TextSize wrapper = TextSize.FromAscii("{");
            bool first = true;
            AddJsonField(ref wrapper, ref first, lane.Marker,
                TextSize.FromAscii("1"));
            AddJsonField(ref wrapper, ref first, "primary",
                JsonNetStringSize(primary));

            TextSize secondaryRows = TextSize.FromAscii("[");
            for (int i = 0; i < primaryNodes.Count; i++)
            {
                if (i > 0) secondaryRows += TextSize.FromAscii(",");
                List<Item> slots = rootSecondaryCarried && i == 0
                    ? null : primaryNodes[i].Item.secondary_inventory;
                if (slots == null || slots.Count == 0)
                {
                    secondaryRows += TextSize.FromAscii("null");
                    continue;
                }
                if (slots.Count > MaxChildren)
                {
                    error = "native secondary inventory exceeds its slot bound";
                    return false;
                }
                secondaryRows += TextSize.FromAscii("[");
                for (int slot = 0; slot < slots.Count; slot++)
                {
                    if (slot > 0) secondaryRows += TextSize.FromAscii(",");
                    Item child = slots[slot];
                    if (child == null)
                    {
                        secondaryRows += TextSize.FromAscii("null");
                        continue;
                    }
                    int childDepth = baseDepth + primaryNodes[i].Depth + 1;
                    if (!TryEstimateProfileDocument(child, childDepth, lane,
                            rootSecondaryCarried: false,
                            out TextSize childDocument, out error))
                        return false;
                    secondaryRows += JsonNetStringSize(childDocument);
                    if (secondaryRows.Bytes > lane.MaxDocumentBytes)
                    {
                        error = "secondary item document exceeds its byte bound";
                        return false;
                    }
                }
                secondaryRows += TextSize.FromAscii("]");
                if (secondaryRows.Bytes > lane.MaxDocumentBytes)
                {
                    error = "secondary item document exceeds its byte bound";
                    return false;
                }
            }
            secondaryRows += TextSize.FromAscii("]");
            AddJsonField(ref wrapper, ref first, "secondary", secondaryRows);
            wrapper += TextSize.FromAscii("}");
            if (wrapper.Bytes > lane.MaxDocumentBytes)
            {
                error = "secondary item document exceeds its byte bound";
                return false;
            }
            documentSize = wrapper;
            return true;
        }

        private static bool TryCollectPrimaryNodes(Item root,
            out List<PrimarySizeNode> nodes, out string error)
        {
            nodes = null;
            error = string.Empty;
            var collected = new List<PrimarySizeNode>();
            var pending = new Stack<PrimarySizeNode>();
            pending.Push(new PrimarySizeNode { Item = root, Depth = 0 });
            while (pending.Count > 0)
            {
                PrimarySizeNode current = pending.Pop();
                if (current.Item == null || collected.Count >= MaxNodes ||
                    current.Depth > MaxDepth)
                {
                    error = "native primary item tree exceeds its bound";
                    return false;
                }
                collected.Add(current);
                List<Item> children = current.Item.inventory;
                if (children == null) continue;
                if (children.Count > MaxChildren)
                {
                    error = "native primary inventory exceeds its slot bound";
                    return false;
                }
                for (int child = children.Count - 1; child >= 0; child--)
                {
                    if (children[child] == null)
                    {
                        error = "native primary inventory contains a null slot";
                        return false;
                    }
                    pending.Push(new PrimarySizeNode
                    {
                        Item = children[child],
                        Depth = current.Depth + 1
                    });
                }
            }
            nodes = collected;
            return true;
        }

        private static bool TryEstimateNativeDocument(Item item, int depth,
            out TextSize document, out string error)
        {
            document = default(TextSize);
            error = string.Empty;
            if (item == null || depth < 0 || depth > MaxDepth)
            {
                error = "native primary item tree exceeds its depth bound";
                return false;
            }

            TextSize result = TextSize.FromAscii("{");
            bool first = true;
            AddJsonField(ref result, ref first, "id", JsonValueStringSize(item.id));
            AddJsonField(ref result, ref first, "value",
                TextSize.FromAscii(item.value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
            AddJsonField(ref result, ref first, "min_value",
                EstimateExpressionSize(item.min_value));
            AddJsonField(ref result, ref first, "max_value",
                EstimateExpressionSize(item.max_value));
            AddJsonField(ref result, ref first, "linked_id",
                TextSize.FromAscii(item.linked_id.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
            AddJsonField(ref result, ref first, "self_chance",
                EstimateExpressionSize(item.self_chance));
            AddJsonField(ref result, ref first, "common_chance",
                EstimateExpressionSize(item.common_chance));
            AddJsonField(ref result, ref first, "chance_group",
                TextSize.FromAscii(item.chance_group.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
            AddJsonField(ref result, ref first, "is_unique",
                TextSize.FromAscii(item.is_unique ? "true" : "false"));
            AddJsonField(ref result, ref first, "multiquality_items",
                EstimateStringListSize(item.multiquality_items));
            AddJsonField(ref result, ref first, "equipped_as",
                TextSize.FromAscii(Convert.ToInt32(item.equipped_as,
                    System.Globalization.CultureInfo.InvariantCulture).ToString(
                        System.Globalization.CultureInfo.InvariantCulture)));
            AddJsonField(ref result, ref first, "drop_zone_id",
                JsonValueStringSize(item.drop_zone_id));
            AddJsonField(ref result, ref first, "worker_unique_id",
                TextSize.FromAscii(item.worker_unique_id.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));

            if (!TryEstimateParametersSize(item.GetParams(),
                    out TextSize parameters, out error))
                return false;
            AddJsonField(ref result, ref first, "_params", parameters);
            AddJsonField(ref result, ref first, "_serialize_depth",
                TextSize.FromAscii(depth.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));

            TextSize serializedChildren = JsonStringSize(default(TextSize));
            List<Item> children = item.inventory;
            if (depth <= 3 && children != null && children.Count > 0)
            {
                if (children.Count > MaxChildren)
                {
                    error = "native primary inventory exceeds its slot bound";
                    return false;
                }
                TextSize rawArray = TextSize.FromAscii("[");
                for (int child = 0; child < children.Count; child++)
                {
                    if (child > 0) rawArray += TextSize.FromAscii(",");
                    if (children[child] == null ||
                        !TryEstimateNativeDocument(children[child], depth + 1,
                            out TextSize childDocument, out error))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "native primary inventory contains a null slot";
                        return false;
                    }
                    // JSONObject.Add(string) retains the native raw-quoted child
                    // format: it places each child's JSON text between quotes.
                    rawArray += TextSize.FromAscii("\"") + childDocument +
                        TextSize.FromAscii("\"");
                }
                rawArray += TextSize.FromAscii("]");
                serializedChildren = JsonStringSize(rawArray);
            }
            AddJsonField(ref result, ref first, "_serialized_data",
                serializedChildren);
            AddJsonField(ref result, ref first, "sub_name",
                JsonValueStringSize(item.sub_name));
            result += TextSize.FromAscii("}");

            // Float sizes use the native promoted-double round-trip spelling,
            // including the fixed/exponent form and the decimal suffix Unity
            // writes for integral values.
            if (result.Bytes > BoundedItemJson.MaxEncodedItemUtf8Bytes)
            {
                error = "native primary item document exceeds its byte bound";
                return false;
            }
            document = result;
            return true;
        }

        private static bool TryEstimateParametersSize(GameRes parameters,
            out TextSize size, out string error)
        {
            size = default(TextSize);
            error = string.Empty;
            if (parameters == null || ParameterTypesField == null ||
                ParameterValuesField == null ||
                !(ParameterTypesField.GetValue(parameters) is List<string> types) ||
                !(ParameterValuesField.GetValue(parameters) is List<float> values) ||
                types.Count != values.Count || types.Count >
                    ItemParameterAtomPolicy.MaxParameterAtoms)
            {
                error = "native item parameter list has an unsupported shape";
                return false;
            }
            TextSize result = TextSize.FromAscii("{");
            bool first = true;
            TextSize keys = TextSize.FromAscii("[");
            TextSize entries = TextSize.FromAscii("[");
            for (int i = 0; i < types.Count; i++)
            {
                if (i > 0)
                {
                    keys += TextSize.FromAscii(",");
                    entries += TextSize.FromAscii(",");
                }
                keys += JsonStringSize(TextSize.FromString(types[i] ?? string.Empty));
                entries += FloatJsonSize(values[i]);
            }
            keys += TextSize.FromAscii("]");
            entries += TextSize.FromAscii("]");
            AddJsonField(ref result, ref first, "_res_type", keys);
            AddJsonField(ref result, ref first, "_res_v", entries);
            AddJsonField(ref result, ref first, "_hp", FloatJsonSize(ReadResFloat(parameters, "_hp")));
            AddJsonField(ref result, ref first, "_progress", FloatJsonSize(ReadResFloat(parameters, "_progress")));
            AddJsonField(ref result, ref first, "_money", FloatJsonSize(ReadResFloat(parameters, "_money")));
            AddJsonField(ref result, ref first, "_durability", FloatJsonSize(ReadResFloat(parameters, "_durability")));
            result += TextSize.FromAscii("}");
            size = result;
            return true;
        }

        private static float ReadResFloat(GameRes parameters, string name)
        {
            FieldInfo field = typeof(GameRes).GetField(name, InstanceFields);
            if (field == null || field.FieldType != typeof(float))
                throw new InvalidDataException("native item parameter scalar has an unsupported shape");
            return (float)field.GetValue(parameters);
        }

        private static TextSize EstimateExpressionSize(SmartExpression expression)
        {
            // The native Unity serializer emits the default SmartExpression
            // field shape when an Item's min_value/max_value reference is
            // null. Preserve those native fields in the upper-bound estimate
            // before Item.ToJSON is allowed to run.
            TextSize result = TextSize.FromAscii("{");
            bool first = true;
            string raw = expression == null
                ? string.Empty
                : expression.GetRawExpressionString();
            AddJsonField(ref result, ref first, "_expression",
                JsonValueStringSize(raw));
            AddJsonField(ref result, ref first, "_simplified",
                TextSize.FromAscii("false"));
            AddJsonField(ref result, ref first, "_simpified_float",
                FloatJsonSize(expression == null
                    ? 0f
                    : ReadSmartFloat(expression, ExpressionCacheField)));
            AddJsonField(ref result, ref first, "default_value",
                FloatJsonSize(expression == null
                    ? 0f
                    : ReadSmartFloat(expression, ExpressionDefaultField)));
            result += TextSize.FromAscii("}");
            return result;
        }

        private static float ReadSmartFloat(SmartExpression expression,
            FieldInfo field)
        {
            if (expression == null || field == null ||
                field.FieldType != typeof(float))
                throw new InvalidDataException("native Item expression has an unsupported shape");
            return (float)field.GetValue(expression);
        }

        private static TextSize EstimateStringListSize(List<string> values)
        {
            if (values == null) return TextSize.FromAscii("null");
            TextSize result = TextSize.FromAscii("[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) result += TextSize.FromAscii(",");
                result += values[i] == null
                    ? TextSize.FromAscii("null")
                    : JsonStringSize(TextSize.FromString(values[i]));
            }
            result += TextSize.FromAscii("]");
            return result;
        }

        private static TextSize FloatJsonSize(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return new TextSize { Bytes = 16 };

            if (value == 0f)
            {
                // JSON writes both signed zero spellings explicitly. Avoid
                // allocating a byte array just to distinguish the sign bit.
                return TextSize.FromAscii(float.IsNegativeInfinity(1f / value)
                    ? "-0.0"
                    : "0.0");
            }

            // JsonUtility promotes native float fields to double before
            // formatting. Formatting the float directly loses significant
            // digits (for example, 0.1f becomes
            // 0.10000000149011612 in the native Item document).
            string roundTrip = ((double)value).ToString("R",
                System.Globalization.CultureInfo.InvariantCulture);
            int start = roundTrip[0] == '-' ? 1 : 0;
            int exponentMarker = roundTrip.IndexOf('E', start);
            int lowerExponentMarker = roundTrip.IndexOf('e', start);
            if (exponentMarker < 0 ||
                (lowerExponentMarker >= 0 && lowerExponentMarker < exponentMarker))
                exponentMarker = lowerExponentMarker;
            int mantissaEnd = exponentMarker >= 0
                ? exponentMarker
                : roundTrip.Length;
            int exponent = 0;
            if (exponentMarker >= 0)
            {
                int exponentStart = exponentMarker + 1;
                bool exponentNegative = exponentStart < roundTrip.Length &&
                    roundTrip[exponentStart] == '-';
                if (exponentStart < roundTrip.Length &&
                    (roundTrip[exponentStart] == '-' || roundTrip[exponentStart] == '+'))
                    exponentStart++;
                for (int i = exponentStart; i < roundTrip.Length; i++)
                {
                    char digit = roundTrip[i];
                    if (digit < '0' || digit > '9')
                        return new TextSize { Bytes = 32 };
                    exponent = exponent * 10 + digit - '0';
                }
                if (exponentNegative) exponent = -exponent;
            }

            int integerDigits = 0;
            int digitCount = 0;
            int leadingZeros = 0;
            int trailingZeros = 0;
            bool sawDecimal = false;
            bool sawNonZero = false;
            for (int i = start; i < mantissaEnd; i++)
            {
                char current = roundTrip[i];
                if (current == '.')
                {
                    sawDecimal = true;
                    continue;
                }
                if (current < '0' || current > '9') continue;
                if (!sawDecimal) integerDigits++;
                digitCount++;
                if (!sawNonZero)
                {
                    if (current == '0') leadingZeros++;
                    else sawNonZero = true;
                }
                if (sawNonZero)
                    trailingZeros = current == '0' ? trailingZeros + 1 : 0;
            }

            int significantDigits = digitCount - leadingZeros - trailingZeros;
            if (significantDigits <= 0)
                return new TextSize { Bytes = 32 };

            int decimalPoint = integerDigits + exponent - leadingZeros;
            int decimalExponent = decimalPoint - 1;
            int signBytes = start == 0 ? 0 : 1;
            long fixedBytes;
            if (decimalPoint <= 0)
                fixedBytes = signBytes + 2L - decimalPoint + significantDigits;
            else if (decimalPoint >= significantDigits)
                fixedBytes = signBytes + decimalPoint + 2L;
            else
                fixedBytes = signBytes + significantDigits + 1L;

            // Unity uses fixed notation for ordinary magnitudes. Keep the
            // -7 boundary fixed as a conservative edge case; native builds
            // seen in the installed serializer use exponent form by 1e-7.
            if (decimalExponent >= -7 && decimalExponent < 21)
                return new TextSize { Bytes = fixedBytes };

            int exponentMagnitude = decimalExponent < 0
                ? -decimalExponent
                : decimalExponent;
            int exponentDigits = exponentMagnitude < 10 ? 1 :
                exponentMagnitude < 100 ? 2 : 3;
            // Reserve an explicit sign for positive exponents as well. Native
            // JSON spellings commonly include '+', and the extra byte keeps
            // this bound conservative across supported Unity builds.
            long scientificBytes = signBytes + significantDigits +
                (significantDigits > 1 ? 1 : 0) + 2L + exponentDigits;
            return new TextSize { Bytes = scientificBytes };
        }

        private static TextSize JsonValueStringSize(string value)
        {
            // Unity's native JsonUtility writes null Item string fields as an
            // empty JSON string. Counting it as the token `null` reserves two
            // extra bytes locally but loses the two quote characters that are
            // escaped again when this Item is embedded in primary children or
            // a sidecar wrapper.
            return JsonStringSize(TextSize.FromString(value ?? string.Empty));
        }

        private static TextSize JsonStringSize(TextSize content)
        {
            long escapes = content.Quotes + content.Backslashes +
                content.Controls;
            return new TextSize
            {
                Bytes = content.Bytes + content.Quotes + content.Backslashes +
                    (5L * content.Controls) + 2,
                Quotes = content.Quotes + 2,
                Backslashes = content.Backslashes + escapes,
                Controls = 0,
                JsonNetUnicodeEscapes = content.JsonNetUnicodeEscapes,
                JsonNetUnicodeExpansionBytes =
                    content.JsonNetUnicodeExpansionBytes
            };
        }

        private static TextSize JsonNetStringSize(TextSize content)
        {
            long escapes = content.Quotes + content.Backslashes +
                content.Controls;
            return new TextSize
            {
                Bytes = content.Bytes + content.Quotes + content.Backslashes +
                    (5L * content.Controls) +
                    content.JsonNetUnicodeExpansionBytes + 2,
                Quotes = content.Quotes + 2,
                Backslashes = content.Backslashes + escapes +
                    content.JsonNetUnicodeEscapes,
                Controls = 0
            };
        }

        private static void AddJsonField(ref TextSize target, ref bool first,
            string key, TextSize value)
        {
            if (!first) target += TextSize.FromAscii(",");
            first = false;
            target += JsonStringSize(TextSize.FromString(key));
            target += TextSize.FromAscii(":");
            target += value;
        }

        private static bool TryChargeStringBytes(long documentBytes,
            ref int totalBytes, CodecLane lane, out string error)
        {
            error = string.Empty;
            if (documentBytes < 0 || documentBytes > lane.MaxDocumentBytes)
            {
                error = lane.Name + " item document exceeds its byte bound";
                return false;
            }
            int prefixBytes = BinaryStringLengthPrefixBytes(documentBytes);
            long charged = documentBytes + prefixBytes;
            if (charged > lane.MaxEncodedBytes - totalBytes)
            {
                error = lane.Name + " item collection exceeds its cumulative byte budget";
                return false;
            }
            totalBytes += (int)charged;
            return true;
        }

        private static int BinaryStringLengthPrefixBytes(long utf8Bytes)
        {
            int bytes = 1;
            long value = utf8Bytes;
            while (value >= 0x80)
            {
                bytes++;
                value >>= 7;
            }
            return bytes;
        }

        /// <summary>
        /// Purely validates one current-profile item document while charging
        /// every primary and secondary node against shared profile budgets.
        /// No Item constructor or Unity callback runs here.
        /// </summary>
        internal static bool TryValidateWithBudget(string json,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, out ItemProducerClaim claim, out string error)
        {
            int encodedBytes = 0;
            return TryValidateWithBudget(json, context, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, ProfileLane,
                rootSecondaryCarried: false, out claim, out error);
        }

        internal static bool TryValidateWithBudget(string json,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, ref int encodedBytes,
            out ItemProducerClaim claim, out string error)
        {
            return TryValidateWithBudget(json, context, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, ProfileLane,
                rootSecondaryCarried: false,
                out claim, out error);
        }

        internal static bool TryValidateCampaignChestItemWithBudget(string json,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            out ItemProducerClaim claim, out string error)
        {
            return TryValidateWithBudget(json,
                ItemOwnershipContext.CampaignWorldState, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, CampaignChestLane,
                rootSecondaryCarried: false,
                out claim, out error);
        }

        internal static bool TryValidateCampaignChestRootWithBudget(string json,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            out ItemProducerClaim claim, out string error)
        {
            return TryValidateWithBudget(json,
                ItemOwnershipContext.CampaignWorldState, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, CampaignChestLane,
                rootSecondaryCarried: true, out claim, out error);
        }

        internal static bool TryValidateCampaignChestItem(string json,
            out ItemProducerClaim claim, out string error)
        {
            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            return TryValidateCampaignChestItemWithBudget(json, ref nodes,
                ref tokens, ref bytes, out claim, out error);
        }

        internal static bool TryValidateCampaignChestRoot(string json,
            out ItemProducerClaim claim, out string error)
        {
            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            return TryValidateCampaignChestRootWithBudget(json, ref nodes,
                ref tokens, ref bytes, out claim, out error);
        }

        private static bool TryValidateWithBudget(string json,
            ItemOwnershipContext context, ref int encodedNodes,
            ref int jsonTokens, ref int encodedBytes, CodecLane lane,
            bool rootSecondaryCarried,
            out ItemProducerClaim claim, out string error)
        {
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (!EnsureLaneContext(context, lane, out error)) return false;
            int nextNodes = encodedNodes;
            int nextTokens = jsonTokens;
            int nextBytes = encodedBytes;
            var claims = new ItemProducerClaimBuilder();
            if (nextNodes < 0 || nextNodes > MaxNodes || nextTokens < 0 ||
                nextTokens > MaxTokens || nextBytes < 0 ||
                nextBytes > lane.MaxEncodedBytes ||
                !TryChargeStringBytes(
                    json == null ? 0 : Encoding.UTF8.GetByteCount(json),
                    ref nextBytes, lane, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "profile item collection exceeds its cumulative bound";
                return false;
            }
            if (!TryValidateDocument(json, context, 0, ref nextNodes,
                    ref nextTokens, claims, lane, rootSecondaryCarried,
                    out error))
                return false;
            if (!claims.TryBuild(out ItemProducerClaim candidate,
                    out ItemProducerFailure failure))
            {
                if (string.IsNullOrEmpty(error))
                    error = "profile item claim refused: " +
                        ItemProducerCustodyPolicy.Describe(failure);
                return false;
            }
            encodedNodes = nextNodes;
            jsonTokens = nextTokens;
            encodedBytes = nextBytes;
            claim = candidate;
            return true;
        }

        /// <summary>
        /// Performs the complete pure tree admission before constructing any
        /// Item, then materializes detached candidates and attaches the secondary
        /// lists only after every child has decoded under the same current actor.
        /// </summary>
        internal static bool TryDeserializeWithBudget(string json,
            bool emptyCreatesDefaultItem, ItemOwnershipContext context,
            ref int encodedNodes, ref int jsonTokens, Func<bool> isCurrent,
            out Item item, out ItemProducerClaim claim, out string error)
        {
            int encodedBytes = 0;
            return TryDeserializeWithBudget(json, emptyCreatesDefaultItem,
                context, ref encodedNodes, ref jsonTokens, ref encodedBytes,
                isCurrent, out item, out claim, out error);
        }

        internal static bool TryDeserializeWithBudget(string json,
            bool emptyCreatesDefaultItem, ItemOwnershipContext context,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            Func<bool> isCurrent, out Item item,
            out ItemProducerClaim claim, out string error)
        {
            return TryDeserializeWithBudget(json, emptyCreatesDefaultItem,
                context, ref encodedNodes, ref jsonTokens, ref encodedBytes,
                isCurrent, ProfileLane, out item, out claim, out error);
        }

        internal static bool TryDeserializeCampaignChestItemWithBudget(
            string json, bool emptyCreatesDefaultItem,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            Func<bool> isCurrent, out Item item,
            out ItemProducerClaim claim, out string error)
        {
            return TryDeserializeWithBudget(json, emptyCreatesDefaultItem,
                ItemOwnershipContext.CampaignWorldState, ref encodedNodes,
                ref jsonTokens, ref encodedBytes, isCurrent,
                CampaignChestLane, out item, out claim, out error);
        }

        internal static bool TryDeserializeCampaignChestItemGuarded(
            string json, bool emptyCreatesDefaultItem, Func<bool> isCurrent,
            out Item item, out ItemProducerClaim claim, out string error)
        {
            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            return TryDeserializeCampaignChestItemWithBudget(json,
                emptyCreatesDefaultItem, ref nodes, ref tokens, ref bytes,
                isCurrent, out item, out claim, out error);
        }

        internal static bool TryDeserializeCampaignChestRootGuarded(
            string json, bool emptyCreatesDefaultItem, Func<bool> isCurrent,
            out Item item, out ItemProducerClaim claim, out string error)
        {
            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            return TryDeserializeWithBudget(json, emptyCreatesDefaultItem,
                ItemOwnershipContext.CampaignWorldState, ref nodes,
                ref tokens, ref bytes, isCurrent, CampaignChestLane,
                rootSecondaryCarried: true, out item, out claim, out error);
        }

        private static bool TryDeserializeWithBudget(string json,
            bool emptyCreatesDefaultItem, ItemOwnershipContext context,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            Func<bool> isCurrent, CodecLane lane, out Item item,
            out ItemProducerClaim claim, out string error)
        {
            return TryDeserializeWithBudget(json, emptyCreatesDefaultItem,
                context, ref encodedNodes, ref jsonTokens, ref encodedBytes,
                isCurrent, lane, rootSecondaryCarried: false,
                out item, out claim, out error);
        }

        private static bool TryDeserializeWithBudget(string json,
            bool emptyCreatesDefaultItem, ItemOwnershipContext context,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            Func<bool> isCurrent, CodecLane lane, bool rootSecondaryCarried,
            out Item item, out ItemProducerClaim claim, out string error)
        {
            item = null;
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (!EnsureLaneContext(context, lane, out error)) return false;
            int nextNodes = encodedNodes;
            int nextTokens = jsonTokens;
            int nextBytes = encodedBytes;
            if (!TryValidateWithBudget(json, context, ref nextNodes,
                    ref nextTokens, ref nextBytes, lane, rootSecondaryCarried,
                    out ItemProducerClaim admittedClaim, out error))
                return false;
            if (string.IsNullOrEmpty(json))
            {
                if (!emptyCreatesDefaultItem)
                {
                    error = "item JSON is empty";
                    return false;
                }
                if (nextNodes >= MaxNodes)
                {
                    error = "profile item collection exceeds its cumulative node bound";
                    return false;
                }
                nextNodes++;
                if (!IsCurrent(isCurrent))
                {
                    error = "captured receive lifetime changed before empty Item construction";
                    return false;
                }
                int decodeNodes = 0;
                int decodeTokens = 0;
                if (!BoundedItemJson.TryDeserializeWithBudget(json, true,
                        context, ref decodeNodes, ref decodeTokens,
                        out item, out error) || !IsCurrent(isCurrent))
                {
                    item = null;
                    if (string.IsNullOrEmpty(error))
                        error = "captured receive lifetime changed during empty Item construction";
                    return false;
                }
                encodedNodes = nextNodes;
                jsonTokens = nextTokens;
                encodedBytes = nextBytes;
                claim = admittedClaim;
                return true;
            }

            ParseResult parsed = TryParseWrapper(json, lane, out Wrapper wrapper,
                out _, out error);
            if (parsed == ParseResult.Invalid) return false;
            if (parsed == ParseResult.Ordinary)
            {
                if (!BoundedItemJson.TryDeserializeGuarded(json, false,
                        context, () => IsCurrent(isCurrent), out item, out error))
                    return false;
                encodedNodes = nextNodes;
                jsonTokens = nextTokens;
                encodedBytes = nextBytes;
                claim = admittedClaim;
                return true;
            }

            if (!DecodeValidatedDocument(wrapper, context, 0, isCurrent, lane,
                    rootSecondaryCarried,
                    out item, out error))
                return false;
            if (item == null ||
                !NativeItemStateBoundary.TryValidateForInstall(item, context,
                    out error) ||
                !EnsureUniqueDecodedNodes(item, out error) ||
                !NativeItemStateBoundary.TryClaim(item, context,
                    out ItemProducerClaim materializedClaim, out error) ||
                !ClaimsMatch(admittedClaim, materializedClaim))
            {
                item = null;
                if (string.IsNullOrEmpty(error))
                    error = "decoded secondary item tree differs from its admitted document";
                return false;
            }
            if (!IsCurrent(isCurrent))
            {
                item = null;
                error = "captured receive lifetime changed after nested Item decoding";
                return false;
            }
            encodedNodes = nextNodes;
            jsonTokens = nextTokens;
            encodedBytes = nextBytes;
            claim = admittedClaim;
            return true;
        }

        private static bool TryBuildWrapper(Item root, string primary,
            ItemOwnershipContext context, Func<bool> isCurrent, CodecLane lane,
            bool rootSecondaryCarried,
            out string json, out string error)
        {
            json = string.Empty;
            if (!BoundedItemJson.TryGetSerializedTreeNodes(primary, context,
                    out _, out int[][] childIndexes, out error) ||
                !TryMapPrimaryItems(root, childIndexes, out Item[] primaryItems,
                    out error))
                return false;

            var secondaryRows = new List<List<string>>(primaryItems.Length);
            for (int i = 0; i < primaryItems.Length; i++)
            {
                if (!IsCurrent(isCurrent))
                {
                    error = "captured item owner changed during secondary serialization";
                    return false;
                }
                List<Item> secondary = rootSecondaryCarried && i == 0
                    ? null : primaryItems[i].secondary_inventory;
                if (secondary == null || secondary.Count == 0)
                {
                    secondaryRows.Add(null);
                    continue;
                }
                if (secondary.Count > MaxChildren)
                {
                    error = "nested secondary inventory exceeds its slot bound";
                    return false;
                }
                var row = new List<string>(secondary.Count);
                for (int slot = 0; slot < secondary.Count; slot++)
                {
                    Item child = secondary[slot];
                    if (child == null)
                    {
                        row.Add(null);
                        continue;
                    }
                    if (!TrySerialize(child, context, isCurrent, lane,
                            rootSecondaryCarried: false,
                            out string childJson, out error))
                        return false;
                    row.Add(childJson);
                }
                secondaryRows.Add(row);
            }

            try
            {
                using (var text = new StringWriter(
                           System.Globalization.CultureInfo.InvariantCulture))
                using (var writer = new JsonTextWriter(text))
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName(lane.Marker);
                    writer.WriteValue(1);
                    writer.WritePropertyName("primary");
                    writer.WriteValue(primary);
                    writer.WritePropertyName("secondary");
                    writer.WriteStartArray();
                    for (int i = 0; i < secondaryRows.Count; i++)
                    {
                        List<string> row = secondaryRows[i];
                        if (row == null)
                        {
                            writer.WriteNull();
                            continue;
                        }
                        writer.WriteStartArray();
                        for (int slot = 0; slot < row.Count; slot++)
                        {
                            if (row[slot] == null) writer.WriteNull();
                            else writer.WriteValue(row[slot]);
                        }
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    writer.Flush();
                    string candidate = text.ToString();
                    if (Encoding.UTF8.GetByteCount(candidate) > lane.MaxDocumentBytes)
                    {
                        error = "secondary item document exceeds its byte bound";
                        return false;
                    }
                    json = candidate;
                }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                json = string.Empty;
                error = "secondary item document could not be written safely";
                return false;
            }
        }

        private static bool TryValidateDocument(string json,
            ItemOwnershipContext context, int baseDepth, ref int encodedNodes,
            ref int jsonTokens, ItemProducerClaimBuilder claims, CodecLane lane,
            bool rootSecondaryCarried,
            out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json)) return true;
            ParseResult parsed = TryParseWrapper(json, lane, out Wrapper wrapper,
                out int wrapperTokens, out error);
            if (parsed == ParseResult.Invalid) return false;
            if (parsed == ParseResult.Ordinary)
            {
                ItemProducerFailure failure = ItemProducerFailure.None;
                if (!BoundedItemJson.TryValidateWithBudget(json, context,
                        ref encodedNodes, ref jsonTokens, out _,
                        out ItemProducerClaim ordinaryClaim, out error) ||
                    !claims.TryAdd(in ordinaryClaim, out failure))
                {
                    if (string.IsNullOrEmpty(error))
                        error = lane.Name + " item claim refused: " +
                            ItemProducerCustodyPolicy.Describe(failure);
                    return false;
                }
                if (!BoundedItemJson.TryGetSerializedTreeNodes(json, context,
                        out string[] documents, out int[][] edges, out error) ||
                    !TryGetNodeDepths(edges, documents.Length, baseDepth,
                        out _, out error))
                    return false;
                return true;
            }

            if (wrapperTokens > MaxTokens - jsonTokens)
            {
                error = "secondary item document has too many JSON tokens";
                return false;
            }
            jsonTokens += wrapperTokens;
            int primaryNodes = 0;
            ItemProducerFailure primaryFailure = ItemProducerFailure.None;
            if (!BoundedItemJson.TryValidateWithBudget(wrapper.Primary, context,
                    ref encodedNodes, ref jsonTokens, out primaryNodes,
                    out ItemProducerClaim primaryClaim, out error) ||
                !claims.TryAdd(in primaryClaim, out primaryFailure))
            {
                if (string.IsNullOrEmpty(error))
                    error = lane.Name + " item claim refused: " +
                        ItemProducerCustodyPolicy.Describe(primaryFailure);
                return false;
            }
            if (!BoundedItemJson.TryGetSerializedTreeNodes(wrapper.Primary,
                    context, out string[] primaryDocuments,
                    out int[][] primaryEdges, out error) ||
                primaryDocuments.Length != primaryNodes ||
                wrapper.SecondaryRows == null ||
                wrapper.SecondaryRows.Count != primaryNodes ||
                !TryGetNodeDepths(primaryEdges, primaryNodes, baseDepth,
                    out int[] depths, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "secondary rows do not match the primary Item tree";
                return false;
            }
            for (int node = 0; node < primaryNodes; node++)
            {
                List<string> row = wrapper.SecondaryRows[node];
                if (rootSecondaryCarried && node == 0 && row != null)
                {
                    error = "campaign chest root secondary slots must use the carried root list";
                    return false;
                }
                if (row == null) continue;
                if (row.Count > MaxChildren)
                {
                    error = "secondary item tree exceeds its depth or slot bound";
                    return false;
                }
                for (int slot = 0; slot < row.Count; slot++)
                {
                    string child = row[slot];
                    if (child != null && !TryValidateDocument(child, context,
                            depths[node] + 1, ref encodedNodes, ref jsonTokens,
                            claims, lane, rootSecondaryCarried: false,
                            out error))
                        return false;
                }
            }
            return true;
        }

        private static bool DecodeValidatedDocument(Wrapper wrapper,
            ItemOwnershipContext context, int baseDepth, Func<bool> isCurrent,
            CodecLane lane, bool rootSecondaryCarried,
            out Item root, out string error)
        {
            root = null;
            error = string.Empty;
            if (!IsCurrent(isCurrent) ||
                !BoundedItemJson.TryDeserializeGuarded(wrapper.Primary, false,
                    context, () => IsCurrent(isCurrent), out root, out error) ||
                root == null ||
                !BoundedItemJson.TryGetSerializedTreeNodes(wrapper.Primary,
                    context, out _, out int[][] childIndexes, out error) ||
                !TryMapPrimaryItems(root, childIndexes, out Item[] primaryItems,
                    out error) ||
                wrapper.SecondaryRows == null ||
                wrapper.SecondaryRows.Count != primaryItems.Length)
            {
                root = null;
                if (string.IsNullOrEmpty(error))
                    error = "secondary item primary tree could not be decoded";
                return false;
            }
            if (!TryGetNodeDepths(childIndexes, primaryItems.Length, baseDepth,
                    out int[] depths, out error))
            {
                root = null;
                return false;
            }

            var secondaryCandidates = new List<Item>[primaryItems.Length];
            for (int node = 0; node < primaryItems.Length; node++)
            {
                if (!IsCurrent(isCurrent))
                {
                    root = null;
                    error = "captured receive lifetime changed during secondary decoding";
                    return false;
                }
                List<string> row = wrapper.SecondaryRows[node];
                if (rootSecondaryCarried && node == 0 && row != null)
                {
                    root = null;
                    error = "campaign chest root secondary slots must use the carried root list";
                    return false;
                }
                if (row == null) continue;
                var decodedRow = new List<Item>(row.Count);
                for (int slot = 0; slot < row.Count; slot++)
                {
                    string childJson = row[slot];
                    if (childJson == null)
                    {
                        decodedRow.Add(null);
                        continue;
                    }
                    Item child;
                    ParseResult childKind = TryParseWrapper(childJson, lane,
                        out Wrapper childWrapper, out _, out error);
                    if (childKind == ParseResult.Invalid ||
                        (childKind == ParseResult.Wrapped
                            ? !DecodeValidatedDocument(childWrapper, context,
                                depths[node] + 1, isCurrent, lane,
                                rootSecondaryCarried: false,
                                out child, out error)
                            : !BoundedItemJson.TryDeserializeGuarded(childJson,
                                false, context, () => IsCurrent(isCurrent),
                                out child, out error)))
                    {
                        root = null;
                        return false;
                    }
                    decodedRow.Add(child);
                }
                secondaryCandidates[node] = decodedRow;
            }

            for (int node = 0; node < primaryItems.Length; node++)
            {
                if (secondaryCandidates[node] != null)
                    primaryItems[node].secondary_inventory = secondaryCandidates[node];
            }
            if (!IsCurrent(isCurrent))
            {
                root = null;
                error = "captured receive lifetime changed before secondary publication";
                return false;
            }
            return true;
        }

        private static bool TryMapPrimaryItems(Item root, int[][] childIndexes,
            out Item[] items, out string error)
        {
            items = null;
            error = string.Empty;
            if (root == null || childIndexes == null || childIndexes.Length == 0)
            {
                error = "primary Item tree has no root";
                return false;
            }
            var mapped = new Item[childIndexes.Length];
            mapped[0] = root;
            for (int node = 0; node < childIndexes.Length; node++)
            {
                Item current = mapped[node];
                int[] children = childIndexes[node];
                if (current == null || children == null)
                {
                    error = "primary Item tree has an unmapped node";
                    return false;
                }
                List<Item> nativeChildren = current.inventory;
                int childCount = nativeChildren == null ? 0 : nativeChildren.Count;
                if (childCount != children.Length)
                {
                    error = "decoded primary slots differ from their document";
                    return false;
                }
                for (int slot = 0; slot < children.Length; slot++)
                {
                    int childIndex = children[slot];
                    if (childIndex <= node || childIndex >= mapped.Length ||
                        mapped[childIndex] != null || nativeChildren[slot] == null)
                    {
                        error = "primary Item tree contains duplicate or invalid child indexes";
                        return false;
                    }
                    mapped[childIndex] = nativeChildren[slot];
                }
            }
            for (int i = 0; i < mapped.Length; i++)
            {
                if (mapped[i] == null)
                {
                    error = "primary Item tree has an orphan node";
                    return false;
                }
            }
            items = mapped;
            return true;
        }

        private static bool TryGetNodeDepths(int[][] edges, int count,
            int baseDepth, out int[] depths, out string error)
        {
            depths = null;
            error = string.Empty;
            if (edges == null || count <= 0 || count != edges.Length ||
                baseDepth < 0 || baseDepth > MaxDepth)
            {
                error = "primary Item node graph has invalid bounds";
                return false;
            }
            var nodeDepths = new int[count];
            var reached = new bool[count];
            var pending = new Stack<int>();
            nodeDepths[0] = baseDepth;
            pending.Push(0);
            reached[0] = true;
            while (pending.Count > 0)
            {
                int parent = pending.Pop();
                int depth = nodeDepths[parent];
                if (depth > MaxDepth || edges[parent] == null ||
                    edges[parent].Length > MaxChildren)
                {
                    error = "primary Item node graph exceeds its depth or child bound";
                    return false;
                }
                for (int i = 0; i < edges[parent].Length; i++)
                {
                    int child = edges[parent][i];
                    if (child <= parent || child >= count || reached[child])
                    {
                        error = "primary Item node graph contains duplicate or invalid indexes";
                        return false;
                    }
                    reached[child] = true;
                    nodeDepths[child] = depth + 1;
                    pending.Push(child);
                }
            }
            for (int i = 0; i < reached.Length; i++)
            {
                if (!reached[i])
                {
                    error = "primary Item node graph contains an orphan node";
                    return false;
                }
            }
            depths = nodeDepths;
            return true;
        }

        private static bool TryHasSecondarySlots(Item root,
            bool rootSecondaryCarried, out bool hasSlots, out string error)
        {
            hasSlots = false;
            error = string.Empty;
            var pending = new Stack<Item>();
            pending.Push(root);
            int nodes = 0;
            while (pending.Count > 0)
            {
                Item current = pending.Pop();
                if (current == null || ++nodes > MaxNodes)
                {
                    error = "native item tree exceeds its node bound";
                    return false;
                }
                List<Item> secondary = rootSecondaryCarried && nodes == 1
                    ? null : current.secondary_inventory;
                if (secondary != null)
                {
                    if (secondary.Count > MaxChildren)
                    {
                        error = "native secondary inventory exceeds its slot bound";
                        return false;
                    }
                    if (secondary.Count > 0) hasSlots = true;
                    for (int i = secondary.Count - 1; i >= 0; i--)
                        if (secondary[i] != null) pending.Push(secondary[i]);
                }
                List<Item> primary = current.inventory;
                if (primary != null)
                {
                    if (primary.Count > MaxChildren)
                    {
                        error = "native primary inventory exceeds its slot bound";
                        return false;
                    }
                    for (int i = primary.Count - 1; i >= 0; i--)
                        if (primary[i] != null) pending.Push(primary[i]);
                }
            }
            return true;
        }

        private static bool EnsureUniqueDecodedNodes(Item root, out string error)
        {
            error = string.Empty;
            var seen = new HashSet<Item>(ItemIdentityComparer.Instance);
            var pending = new Stack<Item>();
            pending.Push(root);
            int nodes = 0;
            while (pending.Count > 0)
            {
                Item current = pending.Pop();
                if (current == null || !seen.Add(current) || ++nodes > MaxNodes)
                {
                    error = "decoded secondary item tree contains duplicate or invalid nodes";
                    return false;
                }
                if (current.inventory != null)
                    for (int i = current.inventory.Count - 1; i >= 0; i--)
                        if (current.inventory[i] != null) pending.Push(current.inventory[i]);
                if (current.secondary_inventory != null)
                    for (int i = current.secondary_inventory.Count - 1; i >= 0; i--)
                        if (current.secondary_inventory[i] != null)
                            pending.Push(current.secondary_inventory[i]);
            }
            return true;
        }

        private static ParseResult TryParseWrapper(string json,
            CodecLane lane,
            out Wrapper wrapper, out int tokenCount, out string error)
        {
            wrapper = null;
            tokenCount = 0;
            error = string.Empty;
            if (string.IsNullOrEmpty(json) ||
                Encoding.UTF8.GetByteCount(json) > lane.MaxDocumentBytes)
                return ParseResult.Ordinary;
            if (!ItemJsonSyntaxValidation.IsValid(json, 32, out _))
                return ParseResult.Ordinary;

            try
            {
                using (var text = new StringReader(json))
                using (var reader = new JsonTextReader(text))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.MaxDepth = 8;
                    if (!ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.StartObject ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.PropertyName ||
                        !string.Equals((string)reader.Value, lane.Marker,
                            StringComparison.Ordinal))
                    {
                        tokenCount = 0;
                        return ParseResult.Ordinary;
                    }
                    if (!ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.Integer ||
                        Convert.ToInt32(reader.Value) != 1 ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.PropertyName ||
                        !string.Equals((string)reader.Value, "primary",
                            StringComparison.Ordinal) ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.String)
                    {
                        error = "secondary item envelope header is malformed";
                        return ParseResult.Invalid;
                    }
                    var candidate = new Wrapper
                    {
                        Primary = (string)reader.Value,
                        SecondaryRows = new List<List<string>>()
                    };
                    if (string.IsNullOrWhiteSpace(candidate.Primary) ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.PropertyName ||
                        !string.Equals((string)reader.Value, "secondary",
                            StringComparison.Ordinal) ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.StartArray)
                    {
                        error = "secondary item envelope is missing its slot table";
                        return ParseResult.Invalid;
                    }
                    while (ReadToken(reader, ref tokenCount) &&
                           reader.TokenType != JsonToken.EndArray)
                    {
                        if (reader.TokenType == JsonToken.Null)
                        {
                            candidate.SecondaryRows.Add(null);
                            continue;
                        }
                        if (reader.TokenType != JsonToken.StartArray)
                        {
                            error = "secondary item row is not an array or null";
                            return ParseResult.Invalid;
                        }
                        var row = new List<string>();
                        while (ReadToken(reader, ref tokenCount) &&
                               reader.TokenType != JsonToken.EndArray)
                        {
                            if (reader.TokenType == JsonToken.Null)
                            {
                                row.Add(null);
                                continue;
                            }
                            if (reader.TokenType != JsonToken.String ||
                                string.IsNullOrWhiteSpace((string)reader.Value))
                            {
                                error = "secondary item slot is neither null nor a document";
                                return ParseResult.Invalid;
                            }
                            row.Add((string)reader.Value);
                            if (row.Count > MaxChildren)
                            {
                                error = "secondary item row exceeds its slot bound";
                                return ParseResult.Invalid;
                            }
                        }
                        if (reader.TokenType != JsonToken.EndArray)
                        {
                            error = "secondary item row is incomplete";
                            return ParseResult.Invalid;
                        }
                        candidate.SecondaryRows.Add(row);
                        if (candidate.SecondaryRows.Count > MaxNodes)
                        {
                            error = "secondary item table exceeds its node bound";
                            return ParseResult.Invalid;
                        }
                    }
                    if (reader.TokenType != JsonToken.EndArray ||
                        !ReadToken(reader, ref tokenCount) ||
                        reader.TokenType != JsonToken.EndObject ||
                        reader.Read())
                    {
                        error = "secondary item envelope has trailing or incomplete data";
                        return ParseResult.Invalid;
                    }
                    if (tokenCount > MaxTokens)
                    {
                        error = "secondary item document has too many JSON tokens";
                        return ParseResult.Invalid;
                    }
                    candidate.OuterTokens = tokenCount;
                    wrapper = candidate;
                    return ParseResult.Wrapped;
                }
            }
            catch (Exception)
            {
                error = "secondary item envelope could not be parsed safely";
                return ParseResult.Invalid;
            }
        }

        private static bool ReadToken(JsonTextReader reader, ref int tokenCount)
        {
            if (!reader.Read()) return false;
            tokenCount++;
            return tokenCount <= MaxTokens;
        }

        private static bool ClaimsMatch(ItemProducerClaim left,
            ItemProducerClaim right)
        {
            if (left.Nodes != right.Nodes ||
                left.GenerationFields != right.GenerationFields ||
                left.DefinitionFields != right.DefinitionFields ||
                left.RollFields != right.RollFields ||
                left.ProducerTextFields != right.ProducerTextFields ||
                left.UnclassifiedAtoms != right.UnclassifiedAtoms ||
                left.WorkerReferences != right.WorkerReferences)
                return false;
            long[] leftWorkers = left.WorkerIds ?? Array.Empty<long>();
            long[] rightWorkers = right.WorkerIds ?? Array.Empty<long>();
            if (leftWorkers.Length != rightWorkers.Length) return false;
            for (int i = 0; i < leftWorkers.Length; i++)
                if (leftWorkers[i] != rightWorkers[i]) return false;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null) return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool EnsureLaneContext(ItemOwnershipContext context,
            CodecLane lane, out string error)
        {
            if (context == lane.Context)
            {
                error = string.Empty;
                return true;
            }
            error = "nested secondary items are not admitted in this ownership context";
            return false;
        }

    }
}
