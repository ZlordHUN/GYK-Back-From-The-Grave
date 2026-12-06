using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class CampaignChestItemReferenceComparer : IEqualityComparer<Item>
        {
            internal static readonly CampaignChestItemReferenceComparer Instance =
                new CampaignChestItemReferenceComparer();

            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item item) => RuntimeHelpers.GetHashCode(item);
        }

        private const string CampaignChestTreePrefix =
            "{\"_gk_campaign_chest_item_tree\":1,";

        // The WGO root carries its own secondary list as a separate snapshot
        // field. That list is not itself a nested item tree, but each item in
        // it is an independent root whose children must be inspected. For a
        // selected item, its own secondary list is part of that item's state.
        // Malformed, cyclic, repeated, or over-bound graphs are treated as
        // nested so callers route them into the bounded lane and refuse before
        // the game's copy constructor can flatten them.
        private static bool HasNestedSecondarySlotsOrInvalidTree(
            Item item, bool rootSecondaryCarried)
        {
            if (item == null) return false;
            try
            {
                var pending = new Stack<KeyValuePair<Item, int>>();
                var visited = new HashSet<Item>(
                    CampaignChestItemReferenceComparer.Instance);
                pending.Push(new KeyValuePair<Item, int>(item, 0));
                int nodes = 0;
                while (pending.Count > 0)
                {
                    KeyValuePair<Item, int> entry = pending.Pop();
                    Item current = entry.Key;
                    if (current == null || entry.Value < 0 || entry.Value > 4 ||
                        ++nodes > 8192 || !visited.Add(current))
                        return true;

                    bool isWorldRoot = rootSecondaryCarried &&
                        ReferenceEquals(current, item);
                    List<Item> secondary = current.secondary_inventory;
                    if (secondary != null)
                    {
                        if (secondary.Count > 1024 ||
                            (!isWorldRoot && secondary.Count > 0))
                            return true;
                        if (isWorldRoot)
                            for (int i = secondary.Count - 1; i >= 0; i--)
                                if (secondary[i] != null)
                                    pending.Push(new KeyValuePair<Item, int>(
                                        secondary[i], 0));
                    }

                    List<Item> primary = current.inventory;
                    if (primary == null) continue;
                    if (primary.Count > 1024) return true;
                    for (int i = primary.Count - 1; i >= 0; i--)
                    {
                        Item child = primary[i];
                        if (child == null) return true;
                        pending.Push(new KeyValuePair<Item, int>(
                            child, entry.Value + 1));
                    }
                }
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool IsCampaignChestItemTreeDocument(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;
            return json.TrimStart().StartsWith(
                CampaignChestTreePrefix, StringComparison.Ordinal);
        }

        private static bool IsNativeCampaignChestItemTreeTarget(
            WorldGameObject target, Func<bool> isCurrent = null)
        {
            bool Current() => IsCurrentOrUnscoped(isCurrent);
            if (!Current() || target == null || target.data == null ||
                target.is_removed || target.is_player || target.IsDisabled() ||
                target.GetComponent<PlayerComponent>() != null ||
                SpawnSync.IsTransientBuildingPreview(target))
                return false;

            Transform transform = target.transform;
            Item data = target.data;
            long uniqueId = target.unique_id;
            string objId = target.obj_id ?? string.Empty;
            string customTag = target.custom_tag ?? string.Empty;
            ObjectDefinition definition = target.obj_def;
            WGORegistry registry = WGORegistry.Instance;
            if (uniqueId <= 0L || definition == null ||
                definition.interaction_type != ObjectDefinition.InteractionType.Chest ||
                registry == null || !registry.TryGet(uniqueId,
                    out WorldGameObject registered) ||
                !ReferenceEquals(registered, target) || !Current())
                return false;

            string floorKey = DungeonFloorChestCopies.KeyOfChest(target);
            if (!Current() || !string.IsNullOrEmpty(floorKey) ||
                QuestSideEffectSync.IsHostOwnedStarterContainer(target) ||
                QuestSideEffectSync.IsUnclaimedPersonalRewardSource(target) ||
                !Current())
                return false;

            return ReferenceEquals(target.transform, transform) &&
                ReferenceEquals(target.data, data) && target.unique_id == uniqueId &&
                string.Equals(target.obj_id ?? string.Empty, objId,
                    StringComparison.Ordinal) &&
                string.Equals(target.custom_tag ?? string.Empty, customTag,
                    StringComparison.Ordinal) && ReferenceEquals(WGORegistry.Instance, registry) &&
                registry.TryGet(uniqueId, out registered) &&
                ReferenceEquals(registered, target) && Current();
        }

        private static bool HasUnsupportedNestedSecondaryForCampaignWgo(
            WorldGameObject target, Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || target?.data == null)
                return true;
            bool nested = NativeItemStateBoundary.HasNestedSecondary(
                target.data, true);
            if (!IsCurrentOrUnscoped(isCurrent))
                return true;
            return nested &&
                !IsNativeCampaignChestItemTreeTarget(target, isCurrent);
        }

        private static bool UsesCampaignChestItemTree(
            WorldGameObject target, Func<bool> isCurrent = null)
        {
            return IsCurrentOrUnscoped(isCurrent) && target?.data != null &&
                HasNestedSecondarySlotsOrInvalidTree(
                    target.data, rootSecondaryCarried: true) &&
                IsCurrentOrUnscoped(isCurrent) &&
                IsNativeCampaignChestItemTreeTarget(target, isCurrent);
        }

        private static string SerializeCampaignChestAwareWgoRoot(
            WorldGameObject target, Item data, bool isLocalPlayerInventory,
            Func<bool> isCurrent)
        {
            if (!isLocalPlayerInventory && UsesCampaignChestItemTree(target, isCurrent))
                return SerializeCampaignChestItemTree(
                    data, rootSecondaryCarried: true, isCurrent);
            return SerializeWgoInventoryData(data, isLocalPlayerInventory, isCurrent);
        }

        private static List<string> SerializeCampaignChestAwareWgoSecondary(
            WorldGameObject target, List<Item> secondary,
            bool isLocalPlayerInventory, Func<bool> isCurrent)
        {
            if (!isLocalPlayerInventory && UsesCampaignChestItemTree(target, isCurrent))
                return SerializeCampaignChestItemList(secondary, isCurrent);
            return SerializeItemList(secondary,
                isLocalPlayerInventory
                    ? ItemOwnershipContext.SteamIdCharacterState
                    : ItemOwnershipContext.CampaignWorldState,
                isCurrent);
        }

        private static string SerializeCampaignChestItemTree(
            Item item, bool rootSecondaryCarried, Func<bool> isCurrent)
        {
            bool serialized = rootSecondaryCarried
                ? BoundedNestedSecondaryItemJson.TrySerializeCampaignChestRoot(
                    item, isCurrent, out string json, out string error)
                : BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                    item, isCurrent, out json, out error);
            if (!serialized)
                throw new InvalidDataException(error);
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException(
                    "Campaign chest item scope changed during serialization.");
            return json;
        }

        private static List<string> SerializeCampaignChestItemList(
            List<Item> items, Func<bool> isCurrent)
        {
            var result = new List<string>();
            if (items == null)
                return result;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException(
                        "Campaign chest scope changed before secondary Item serialization.");
                result.Add(SerializeCampaignChestItemTree(
                    items[i], rootSecondaryCarried: false, isCurrent));
            }
            return result;
        }

        private static bool TryValidateCampaignChestItemTree(
            string json, bool rootSecondaryCarried,
            out ItemProducerClaim claim, out string error)
        {
            return rootSecondaryCarried
                ? BoundedNestedSecondaryItemJson.TryValidateCampaignChestRoot(
                    json, out claim, out error)
                : BoundedNestedSecondaryItemJson.TryValidateCampaignChestItem(
                    json, out claim, out error);
        }

        // V3 and snapshot envelopes predate this scoped format. Keep ordinary
        // strict campaign Item JSON valid, while a top-level chest marker is
        // always committed to the chest parser and can never fall back to the
        // ordinary representation after a malformed wrapper.
        private static bool TryValidateCampaignChestOrOrdinaryItemTree(
            string json, bool rootSecondaryCarried,
            out ItemProducerClaim claim, out string error)
        {
            if (IsCampaignChestItemTreeDocument(json))
                return TryValidateCampaignChestItemTree(
                    json, rootSecondaryCarried, out claim, out error);
            return BoundedItemJson.TryValidate(
                json, ItemOwnershipContext.CampaignWorldState,
                out claim, out error);
        }

        private static bool TryValidateCampaignChestOrOrdinaryItemTree(
            string json, bool rootSecondaryCarried, out string error)
        {
            if (IsCampaignChestItemTreeDocument(json))
                return TryValidateCampaignChestItemTree(
                    json, rootSecondaryCarried, out ItemProducerClaim _, out error);
            return BoundedItemJson.TryValidate(
                json, ItemOwnershipContext.CampaignWorldState, out error);
        }

        private static bool TryDeserializeCampaignChestItemTree(
            string json, bool rootSecondaryCarried, bool emptyCreatesDefaultItem,
            Func<bool> isCurrent, out Item item, out ItemProducerClaim claim,
            out string error)
        {
            return rootSecondaryCarried
                ? BoundedNestedSecondaryItemJson.TryDeserializeCampaignChestRootGuarded(
                    json, emptyCreatesDefaultItem, isCurrent,
                    out item, out claim, out error)
                : BoundedNestedSecondaryItemJson.TryDeserializeCampaignChestItemGuarded(
                    json, emptyCreatesDefaultItem, isCurrent,
                    out item, out claim, out error);
        }

        private static bool TryDeserializeCampaignItemForTarget(
            string json, WorldGameObject target, bool rootSecondaryCarried,
            bool emptyCreatesDefaultItem, Func<bool> isCurrent,
            out Item item, out string error)
        {
            if (IsNativeCampaignChestItemTreeTarget(target, isCurrent) &&
                IsCampaignChestItemTreeDocument(json))
            {
                return TryDeserializeCampaignChestItemTree(
                    json, rootSecondaryCarried, emptyCreatesDefaultItem,
                    isCurrent, out item, out ItemProducerClaim _, out error);
            }
            return BoundedItemJson.TryDeserializeGuarded(
                json, emptyCreatesDefaultItem,
                ItemOwnershipContext.CampaignWorldState, isCurrent,
                out item, out error);
        }
    }
}
