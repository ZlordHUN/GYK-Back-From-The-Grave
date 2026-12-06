using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private const string PersonalInventoryTreeMarker =
            "_gk_personal_inventory_tree";
        private const string PersonalInventoryTreePrefix =
            "{\"_gk_personal_inventory_tree\":1,\"inventory_size\":";
        private const int MaxPersonalPrimaryItems = 1024;
        private const int MaxPersonalItemTreeDepth = 4;
        private const int MaxPersonalItemTreeNodes = 8192;
        private const int PersonalCheckpointItemBudgetBytes =
            InventoryOperationV3Codec.MaxFrameBytes;

        private static bool IsPersonalInventoryTreeEnvelope(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;
            string trimmed = json.TrimStart();
            return trimmed.StartsWith("{\"" + PersonalInventoryTreeMarker + "\"",
                StringComparison.Ordinal);
        }

        private static bool IsProfileItemTreeDocument(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;
            string trimmed = json.TrimStart();
            return trimmed.StartsWith("{\"_gk_item_tree\"", StringComparison.Ordinal);
        }

        private static bool TryPreflightPersonalCheckpointItems(
            Item inventoryRoot, List<Item> secondaryItems,
            Func<bool> isCurrent, out string error)
        {
            error = string.Empty;
            if (inventoryRoot == null || !IsCurrentOrUnscoped(isCurrent))
            {
                error = "personal checkpoint inventory root is unavailable";
                return false;
            }

            List<Item> primary = inventoryRoot.inventory;
            if (primary == null || primary.Count > MaxPersonalPrimaryItems ||
                secondaryItems == null || secondaryItems.Count > MaxPersonalSecondaryItems)
            {
                error = "personal checkpoint exceeds its item-slot bound";
                return false;
            }

            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            for (int i = 0; i < primary.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                {
                    error = "personal checkpoint owner changed during preflight";
                    return false;
                }
                if (primary[i] == null)
                {
                    error = "personal primary inventory cannot contain a null item slot";
                    return false;
                }
                if (!BoundedNestedSecondaryItemJson.TryPreflightForSerialization(
                        primary[i], ItemOwnershipContext.SteamIdCharacterState,
                        ref nodes, ref tokens, ref bytes, out error) ||
                    bytes > PersonalCheckpointItemBudgetBytes ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint item tree exceeds its aggregate bound";
                    return false;
                }
            }

            for (int i = 0; i < secondaryItems.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                {
                    error = "personal checkpoint owner changed during preflight";
                    return false;
                }
                Item item = secondaryItems[i];
                if (item == null) continue;
                if (!BoundedNestedSecondaryItemJson.TryPreflightForSerialization(
                        item, ItemOwnershipContext.SteamIdCharacterState,
                        ref nodes, ref tokens, ref bytes, out error) ||
                    bytes > PersonalCheckpointItemBudgetBytes ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint item tree exceeds its aggregate bound";
                    return false;
                }
            }

            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryHasPersonalSecondarySlots(
            IList<Item> roots, Func<bool> isCurrent, out bool hasSlots,
            out bool reachesMaxDepth, out string error)
        {
            hasSlots = false;
            reachesMaxDepth = false;
            error = string.Empty;
            if (!IsCurrentOrUnscoped(isCurrent) || roots == null)
            {
                error = "personal item roots are unavailable";
                return false;
            }

            var pending = new Stack<KeyValuePair<Item, int>>();
            var visited = new HashSet<Item>(PersonalItemReferenceComparer.Instance);
            for (int i = roots.Count - 1; i >= 0; i--)
            {
                if (roots[i] == null) continue;
                pending.Push(new KeyValuePair<Item, int>(roots[i], 0));
            }

            int nodes = 0;
            while (pending.Count > 0)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                {
                    error = "personal item owner changed during tree inspection";
                    return false;
                }
                KeyValuePair<Item, int> entry = pending.Pop();
                Item item = entry.Key;
                if (item == null || entry.Value > MaxPersonalItemTreeDepth ||
                    ++nodes > MaxPersonalItemTreeNodes)
                {
                    error = "personal item tree exceeds its depth or node bound";
                    return false;
                }
                if (!visited.Add(item)) continue;
                if (entry.Value == MaxPersonalItemTreeDepth)
                    reachesMaxDepth = true;

                List<Item> secondary = item.secondary_inventory;
                if (secondary != null)
                {
                    if (secondary.Count > MaxPersonalPrimaryItems)
                    {
                        error = "personal secondary slots exceed their bound";
                        return false;
                    }
                    if (secondary.Count > 0) hasSlots = true;
                    for (int i = secondary.Count - 1; i >= 0; i--)
                        if (secondary[i] != null)
                            pending.Push(new KeyValuePair<Item, int>(
                                secondary[i], entry.Value + 1));
                }

                List<Item> primary = item.inventory;
                if (primary == null) continue;
                if (primary.Count > MaxPersonalPrimaryItems)
                {
                    error = "personal primary slots exceed their bound";
                    return false;
                }
                for (int i = primary.Count - 1; i >= 0; i--)
                {
                    if (primary[i] == null) continue;
                    pending.Push(new KeyValuePair<Item, int>(
                        primary[i], entry.Value + 1));
                }
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryPersonalCheckpointNeedsNestedEncoding(
            IList<Item> primaryItems, List<Item> secondaryItems,
            Func<bool> isCurrent, out bool needed, out string error)
        {
            needed = false;
            error = string.Empty;
            if (!TryHasPersonalSecondarySlots(primaryItems, isCurrent,
                    out needed, out bool primaryReachesMaxDepth, out error))
                return false;
            needed |= primaryReachesMaxDepth;
            if (secondaryItems == null || secondaryItems.Count > MaxPersonalSecondaryItems)
            {
                error = "personal checkpoint exceeds its secondary-item limit";
                return false;
            }
            for (int i = 0; i < secondaryItems.Count; i++)
            {
                Item item = secondaryItems[i];
                if (item == null) continue;
                if (!TryHasPersonalSecondarySlots(new[] { item }, isCurrent,
                        out bool itemHasSlots, out _, out error))
                    return false;
                needed |= itemHasSlots;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TrySerializePersonalCheckpointItem(
            Item item, Func<bool> isCurrent, out string json, out string error)
        {
            json = string.Empty;
            error = string.Empty;
            if (item == null) return true;
            if (!IsCurrentOrUnscoped(isCurrent))
            {
                error = "personal item owner changed before serialization";
                return false;
            }
            try
            {
                return BoundedNestedSecondaryItemJson.TrySerialize(
                    item, ItemOwnershipContext.SteamIdCharacterState,
                    isCurrent, out json, out error);
            }
            catch (Exception exception)
            {
                json = string.Empty;
                error = string.IsNullOrEmpty(exception.Message)
                    ? "personal checkpoint item serialization failed"
                    : exception.Message;
                return false;
            }
        }

        private static bool TrySerializePersonalCheckpointItemList(
            List<Item> items, Func<bool> isCurrent,
            out List<string> jsonItems, out string error)
        {
            jsonItems = new List<string>();
            error = string.Empty;
            if (items == null) return true;
            if (items.Count > MaxPersonalSecondaryItems)
            {
                error = "personal checkpoint exceeds its secondary-item limit";
                return false;
            }
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    !TrySerializePersonalCheckpointItem(
                        items[i], isCurrent, out string json, out error) ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint owner changed during serialization";
                    jsonItems = null;
                    return false;
                }
                jsonItems.Add(json ?? string.Empty);
            }
            return true;
        }

        private static bool TrySerializePersonalCheckpointInventoryRoot(
            Item inventoryRoot, Func<bool> isCurrent,
            out string json, out string error)
        {
            json = string.Empty;
            error = string.Empty;
            if (inventoryRoot == null || !IsCurrentOrUnscoped(isCurrent))
            {
                error = "personal checkpoint inventory root is unavailable";
                return false;
            }

            List<Item> items = inventoryRoot.inventory;
            if (items == null || items.Count > MaxPersonalPrimaryItems)
            {
                error = "personal checkpoint primary slots exceed their bound";
                return false;
            }
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] != null) continue;
                error = "personal primary inventory cannot contain a null item slot";
                return false;
            }
            if (!TryHasPersonalSecondarySlots(items, isCurrent,
                    out bool hasSlots, out bool reachesMaxDepth, out error))
                return false;
            if (!hasSlots && !reachesMaxDepth)
            {
                try
                {
                    json = SerializeItem(inventoryRoot,
                        ItemOwnershipContext.SteamIdCharacterState, isCurrent);
                    return IsCurrentOrUnscoped(isCurrent);
                }
                catch (Exception exception)
                {
                    error = string.IsNullOrEmpty(exception.Message)
                        ? "personal checkpoint inventory serialization failed"
                        : exception.Message;
                    return false;
                }
            }

            int inventorySize = inventoryRoot.inventory_size;
            if (!IsCurrentOrUnscoped(isCurrent) || inventorySize < 0 ||
                inventorySize > MaxPersonalPrimaryItems)
            {
                error = "personal checkpoint inventory size is outside its bound";
                return false;
            }

            string sizeText = inventorySize.ToString(CultureInfo.InvariantCulture);
            var text = new StringBuilder(PersonalInventoryTreePrefix);
            text.Append(sizeText);
            text.Append(",\"items\":[");
            long encodedWireBytes = Encoding.UTF8.GetByteCount(
                PersonalInventoryTreePrefix) + Encoding.UTF8.GetByteCount(sizeText) +
                Encoding.UTF8.GetByteCount(",\"items\":[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(',');
                    encodedWireBytes++;
                }
                if (items[i] == null)
                {
                    text.Append("null");
                    encodedWireBytes += 4;
                    continue;
                }
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    !TrySerializePersonalCheckpointItem(
                        items[i], isCurrent, out string itemJson, out error) ||
                    string.IsNullOrEmpty(itemJson) ||
                    itemJson.TrimStart().Length == 0 ||
                    itemJson.TrimStart()[0] != '{' ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint item document is unavailable";
                    json = string.Empty;
                    return false;
                }
                text.Append(itemJson);
                encodedWireBytes += Encoding.UTF8.GetByteCount(itemJson);
                if (encodedWireBytes > PersonalCheckpointItemBudgetBytes)
                {
                    error = "personal checkpoint inventory envelope exceeds its frame budget";
                    return false;
                }
            }
            text.Append("]}");
            encodedWireBytes += 2;
            json = text.ToString();
            if (encodedWireBytes > PersonalCheckpointItemBudgetBytes ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                json = string.Empty;
                error = "personal checkpoint inventory envelope exceeds its frame budget";
                return false;
            }
            return true;
        }

        private static bool TryValidatePersonalCheckpointInventoryRoot(
            string json, ref int encodedNodes, ref int jsonTokens,
            ref int encodedBytes, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json) ||
                Encoding.UTF8.GetByteCount(json) > InventoryOperationV3Codec.MaxFrameBytes)
            {
                error = "personal checkpoint inventory document is empty or oversized";
                return false;
            }

            if (!IsPersonalInventoryTreeEnvelope(json))
                return TryValidatePersonalCheckpointItem(json,
                    ref encodedNodes, ref jsonTokens, ref encodedBytes,
                    out error);

            if (!TryReadPersonalInventoryTreeEnvelope(
                    json, out int inventorySize, out List<string> items, out error) ||
                inventorySize < 0 || inventorySize > MaxPersonalPrimaryItems ||
                items == null || items.Count > MaxPersonalPrimaryItems)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] == null)
                {
                    error = "personal primary inventory cannot contain a null item slot";
                    return false;
                }
                if (!TryValidatePersonalCheckpointItem(items[i],
                        ref encodedNodes, ref jsonTokens, ref encodedBytes,
                        out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint item trees exceed their aggregate bound";
                    return false;
                }
            }
            return true;
        }

        private static bool TryValidatePersonalCheckpointItem(
            string json, ref int encodedNodes, ref int jsonTokens,
            ref int encodedBytes, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json)) return true;
            if (IsProfileItemTreeDocument(json))
                return BoundedNestedSecondaryItemJson.TryValidateWithBudget(
                        json, ItemOwnershipContext.SteamIdCharacterState,
                        ref encodedNodes, ref jsonTokens, ref encodedBytes,
                        out ItemProducerClaim _, out error) &&
                    encodedBytes <= PersonalCheckpointItemBudgetBytes;
            if (!BoundedItemJson.TryValidateWithBudget(
                    json, ItemOwnershipContext.SteamIdCharacterState,
                    ref encodedNodes, ref jsonTokens, out int _,
                    out ItemProducerClaim _, out error))
                return false;
            encodedBytes += Encoding.UTF8.GetByteCount(json);
            return encodedBytes <= PersonalCheckpointItemBudgetBytes;
        }

        private static bool TryDeserializePersonalCheckpointInventoryRootGuarded(
            string json, ref int encodedNodes, ref int jsonTokens,
            ref int encodedBytes, Func<bool> isCurrent,
            out Item inventoryRoot, out string error)
        {
            inventoryRoot = null;
            error = string.Empty;
            if (!IsCurrentOrUnscoped(isCurrent))
            {
                error = "personal checkpoint receive lifetime is stale";
                return false;
            }
            if (!IsPersonalInventoryTreeEnvelope(json))
            {
                return BoundedItemJson.TryDeserializeGuarded(
                    json, false, ItemOwnershipContext.SteamIdCharacterState,
                    isCurrent, out inventoryRoot, out error);
            }

            if (!TryReadPersonalInventoryTreeEnvelope(
                    json, out int inventorySize, out List<string> itemJsons, out error) ||
                inventorySize < 0 || inventorySize > MaxPersonalPrimaryItems ||
                itemJsons == null || itemJsons.Count > MaxPersonalPrimaryItems)
                return false;

            var items = new List<Item>(itemJsons.Count);
            for (int i = 0; i < itemJsons.Count; i++)
            {
                if (itemJsons[i] == null)
                {
                    error = "personal primary inventory cannot contain a null item slot";
                    return false;
                }
                if (!TryDeserializePersonalCheckpointItemGuarded(
                        itemJsons[i], false, ref encodedNodes, ref jsonTokens,
                        ref encodedBytes, isCurrent, out Item item, out error) ||
                    item == null ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    inventoryRoot = null;
                    if (string.IsNullOrEmpty(error))
                        error = "personal checkpoint item could not be materialized";
                    return false;
                }
                items.Add(item);
            }

            if (!IsCurrentOrUnscoped(isCurrent))
            {
                error = "personal checkpoint receive lifetime changed during decode";
                return false;
            }
            inventoryRoot = new Item();
            inventoryRoot.inventory_size = inventorySize;
            inventoryRoot.inventory = items;
            if (!IsCurrentOrUnscoped(isCurrent))
            {
                inventoryRoot = null;
                error = "personal checkpoint receive lifetime changed before publication";
                return false;
            }
            return true;
        }

        private static bool TryDeserializePersonalCheckpointItemGuarded(
            string json, bool emptyCreatesDefaultItem,
            ref int encodedNodes, ref int jsonTokens, ref int encodedBytes,
            Func<bool> isCurrent, out Item item, out string error)
        {
            if (!IsProfileItemTreeDocument(json))
                return BoundedItemJson.TryDeserializeGuarded(
                    json, emptyCreatesDefaultItem,
                    ItemOwnershipContext.SteamIdCharacterState,
                    isCurrent, out item, out error);
            return BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(
                json, emptyCreatesDefaultItem,
                ItemOwnershipContext.SteamIdCharacterState,
                ref encodedNodes, ref jsonTokens, ref encodedBytes,
                isCurrent, out item, out ItemProducerClaim _, out error);
        }

        private static bool TryDeserializePersonalItemDocumentGuarded(
            string json, Func<bool> isCurrent,
            out Item item, out string error)
        {
            item = null;
            error = string.Empty;
            if (IsProfileItemTreeDocument(json))
            {
                int nodes = 0;
                int tokens = 0;
                int bytes = 0;
                if (!BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(
                        json, false,
                        ItemOwnershipContext.SteamIdCharacterState,
                        ref nodes, ref tokens, ref bytes, isCurrent,
                        out item, out ItemProducerClaim _, out error) ||
                    item == null ||
                    !IsPersonalCheckpointItemClaimCurrent(json, item))
                {
                    item = null;
                    if (string.IsNullOrEmpty(error))
                        error = "personal item document claim changed during restore";
                    return false;
                }
                return IsCurrentOrUnscoped(isCurrent);
            }
            return BoundedItemJson.TryDeserializeGuarded(
                json, false, ItemOwnershipContext.SteamIdCharacterState,
                isCurrent, out item, out error);
        }

        private static bool TryReadPersonalInventoryTreeEnvelope(
            string json, out int inventorySize, out List<string> itemJsons,
            out string error)
        {
            inventorySize = 0;
            itemJsons = null;
            error = string.Empty;
            if (string.IsNullOrEmpty(json) ||
                Encoding.UTF8.GetByteCount(json) > InventoryOperationV3Codec.MaxFrameBytes)
            {
                error = "personal checkpoint inventory envelope is empty or oversized";
                return false;
            }

            int offset = 0;
            SkipJsonWhitespace(json, ref offset);
            if (!ConsumeLiteral(json, ref offset, "{" + "\"" +
                    PersonalInventoryTreeMarker + "\":1,\"inventory_size\":"))
                return EnvelopeFailure(out error);
            if (!TryReadBoundedInteger(json, ref offset, out inventorySize) ||
                !ConsumeLiteral(json, ref offset, ",\"items\":["))
                return EnvelopeFailure(out error);

            var items = new List<string>();
            SkipJsonWhitespace(json, ref offset);
            if (offset < json.Length && json[offset] != ']')
            {
                while (true)
                {
                    if (items.Count >= MaxPersonalPrimaryItems ||
                        !TryScanJsonObject(json, ref offset, out string itemJson))
                        return EnvelopeFailure(out error);
                    items.Add(itemJson);
                    SkipJsonWhitespace(json, ref offset);
                    if (offset < json.Length && json[offset] == ',')
                    {
                        offset++;
                        SkipJsonWhitespace(json, ref offset);
                        continue;
                    }
                    break;
                }
            }

            if (!ConsumeLiteral(json, ref offset, "]}"))
                return EnvelopeFailure(out error);
            SkipJsonWhitespace(json, ref offset);
            if (offset != json.Length)
                return EnvelopeFailure(out error);
            itemJsons = items;
            return true;
        }

        private static bool TryScanJsonObject(
            string json, ref int offset, out string value)
        {
            value = null;
            SkipJsonWhitespace(json, ref offset);
            if (offset >= json.Length || json[offset] != '{') return false;
            int start = offset;
            var stack = new Stack<char>();
            bool inString = false;
            bool escaped = false;
            for (; offset < json.Length; offset++)
            {
                char current = json[offset];
                if (inString)
                {
                    if (escaped)
                        escaped = false;
                    else if (current == '\\')
                        escaped = true;
                    else if (current == '"')
                        inString = false;
                    continue;
                }
                if (current == '"')
                {
                    inString = true;
                    continue;
                }
                if (current == '{' || current == '[')
                {
                    stack.Push(current);
                    continue;
                }
                if (current == '}' || current == ']')
                {
                    if (stack.Count == 0) return false;
                    char open = stack.Pop();
                    if ((open == '{' && current != '}') ||
                        (open == '[' && current != ']'))
                        return false;
                    if (stack.Count == 0)
                    {
                        offset++;
                        value = json.Substring(start, offset - start);
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryReadBoundedInteger(
            string json, ref int offset, out int value)
        {
            value = 0;
            SkipJsonWhitespace(json, ref offset);
            int start = offset;
            if (offset < json.Length && json[offset] == '-') offset++;
            int digits = offset;
            while (offset < json.Length && json[offset] >= '0' && json[offset] <= '9')
                offset++;
            return offset > digits && int.TryParse(
                json.Substring(start, offset - start), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool ConsumeLiteral(string json, ref int offset, string literal)
        {
            SkipJsonWhitespace(json, ref offset);
            if (offset + literal.Length > json.Length ||
                string.CompareOrdinal(json, offset, literal, 0, literal.Length) != 0)
                return false;
            offset += literal.Length;
            return true;
        }

        private static void SkipJsonWhitespace(string json, ref int offset)
        {
            while (offset < json.Length &&
                (json[offset] == ' ' || json[offset] == '\t' ||
                 json[offset] == '\r' || json[offset] == '\n'))
                offset++;
        }

        private static bool EnvelopeFailure(out string error)
        {
            error = "personal checkpoint inventory envelope is malformed";
            return false;
        }

    }
}
