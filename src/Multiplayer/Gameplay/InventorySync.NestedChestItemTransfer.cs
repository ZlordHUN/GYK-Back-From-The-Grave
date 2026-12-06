using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private enum LocalTypedNestedMoveAdmission : byte
        {
            Vanilla,
            Refused,
            Admitted
        }

        internal sealed class NestedChestItemMovePlan
        {
            internal Item SourceRoot;
            internal Item SourceOwner;
            internal Item FromBag;
            internal List<Item> SourceList;
            internal int SourceIndex;
            internal Item DestinationRoot;
            internal Item DestinationOwner;
            internal List<Item> DestinationList;
            internal Item Item;
            internal bool ToChest;
            internal int Count;
        }

        private sealed class LocalTypedNestedChestMoveProof
        {
            internal InventorySync Owner;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal MainGame Game;
            internal GameSave Save;
            internal SaveSlotData Slot;
            internal object WorldRoot;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal List<Item> PlayerPrimary;
            internal List<Item> PlayerSecondary;
            internal object Lifecycle;
            internal object ReceiverCycle;
            internal ActorOperationSessionBinding Session;
            internal SteamIdCharacterHandle Handle;
            internal CharacterHandleContinuation Continuation;
            internal CampaignOperationBinding Campaign;
            internal ulong CharacterGeneration;
            internal ulong SteamId;
        }

        private static bool IsNestedChestMoveItem(Item item)
        {
            return HasNestedSecondarySlotsOrInvalidTree(
                item, rootSecondaryCarried: false);
        }

        private static bool TrySerializeNestedChestMoveItem(
            Item item, Func<bool> isCurrent, out string json)
        {
            json = string.Empty;
            if (item == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            // Crossing from personal custody into a campaign chest (or back)
            // requires the same tree to satisfy both ownership lanes. The wire
            // document is the dedicated campaign chest item representation;
            // its marker is admitted only by the authenticated chest request.
            int personalNodes = 0;
            int personalTokens = 0;
            int personalBytes = 0;
            if (!BoundedNestedSecondaryItemJson.TryPreflightForSerialization(
                    item, ItemOwnershipContext.SteamIdCharacterState,
                    ref personalNodes, ref personalTokens, ref personalBytes,
                    out string _) || !IsCurrentOrUnscoped(isCurrent))
                return false;

            if (!BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                    item, isCurrent, out json, out string _) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !TryValidateCampaignChestItemTree(
                    json, rootSecondaryCarried: false,
                    out ItemProducerClaim _, out string _))
            {
                json = string.Empty;
                return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryDeserializeNestedChestMoveItem(
            string json, WorldGameObject chest, Func<bool> isCurrent,
            out Item item, out string error)
        {
            item = null;
            error = string.Empty;
            if (!IsCampaignChestItemTreeDocument(json) ||
                !IsNativeCampaignChestItemTreeTarget(chest, isCurrent) ||
                !TryDeserializeCampaignItemForTarget(
                    json, chest, rootSecondaryCarried: false,
                    emptyCreatesDefaultItem: false, isCurrent,
                    out item, out error) || item == null ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                item = null;
                if (string.IsNullOrEmpty(error))
                    error = "nested chest item does not match a current registered chest";
                return false;
            }

            // The incoming tree must be valid for both the campaign chest and
            // the character inventory it will enter. Re-encoding under the
            // same currentness fence also makes the decoded tree prove the
            // exact bytes that the host accepted.
            if (!TrySerializeNestedChestMoveItem(item, isCurrent,
                    out string roundTrip) ||
                !string.Equals(roundTrip, json, StringComparison.Ordinal) ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                item = null;
                error = "nested chest item failed exact dual-lane validation";
                return false;
            }
            return true;
        }

        private static bool TryCreateNestedChestItemMovePlan(
            Item sourceRoot,
            Item destinationRoot,
            Item item,
            Item fromBag,
            int count,
            bool toChest,
            Func<bool> isCurrent,
            out NestedChestItemMovePlan plan)
        {
            plan = null;
            if (!IsCurrentOrUnscoped(isCurrent) || sourceRoot == null ||
                destinationRoot == null || item == null || item.IsEmpty() ||
                count <= 0 || item.value != count ||
                ReferenceEquals(sourceRoot, destinationRoot))
                return false;

            ItemDefinition definition = item.definition;
            if (!IsCurrentOrUnscoped(isCurrent) || definition == null ||
                definition.stack_count <= 0 || item.value > definition.stack_count ||
                item.equipped_as != ItemDefinition.EquipmentType.None)
                return false;

            List<Item> sourceList;
            if (fromBag != null)
            {
                if (!fromBag.is_bag ||
                    !ContainsItemReferenceGuarded(
                        sourceRoot, fromBag, 0, isCurrent) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;
                sourceList = fromBag.inventory;
            }
            else
            {
                sourceList = sourceRoot.inventory;
            }
            if (!IsCurrentOrUnscoped(isCurrent) || sourceList == null)
                return false;

            int sourceIndex = -1;
            for (int i = 0; i < sourceList.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                if (!ReferenceEquals(sourceList[i], item)) continue;
                if (sourceIndex >= 0) return false;
                sourceIndex = i;
            }
            if (sourceIndex < 0 || !IsCurrentOrUnscoped(isCurrent) ||
                ContainsItemReferenceGuarded(
                    item, destinationRoot, 0, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            if (!TryChooseNestedChestItemDestination(
                    destinationRoot, item, isCurrent,
                    out Item destinationOwner, out List<Item> destinationList) ||
                !IsCurrentOrUnscoped(isCurrent) || destinationOwner == null ||
                destinationList == null ||
                destinationList.Contains(item) ||
                ReferenceEquals(destinationList, sourceList))
                return false;

            plan = new NestedChestItemMovePlan
            {
                SourceRoot = sourceRoot,
                SourceOwner = fromBag ?? sourceRoot,
                FromBag = fromBag,
                SourceList = sourceList,
                SourceIndex = sourceIndex,
                DestinationRoot = destinationRoot,
                DestinationOwner = destinationOwner,
                DestinationList = destinationList,
                Item = item,
                ToChest = toChest,
                Count = count
            };
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryChooseNestedChestItemDestination(
            Item destinationRoot,
            Item item,
            Func<bool> isCurrent,
            out Item destinationOwner,
            out List<Item> destinationList)
        {
            destinationOwner = null;
            destinationList = null;
            if (!IsCurrentOrUnscoped(isCurrent) || destinationRoot == null ||
                item == null || item.IsEmpty())
                return false;
            ItemDefinition definition = item.definition;
            if (!IsCurrentOrUnscoped(isCurrent) || definition == null ||
                definition.stack_count <= 0 || item.value > definition.stack_count)
                return false;

            List<Item> rootItems = destinationRoot.inventory;
            int rootSize = destinationRoot.inventory_size;
            if (!IsCurrentOrUnscoped(isCurrent) || rootItems == null ||
                rootSize < 0 || rootItems.Count > rootSize)
                return false;

            bool rootHasSameId = false;
            bool rootHasMergeableSameId = false;
            var sameIdBags = new List<Item>();
            var mergeableSameIdBags = new List<Item>();
            var emptyBags = new List<Item>();
            for (int i = 0; i < rootItems.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item existing = rootItems[i];
                // Native AddItem compacts empty slots before placing the item.
                // Refuse those ambiguous roots instead of guessing a different
                // selected slot or mutating a partially compacted list.
                if (existing == null || existing.IsEmpty()) return false;
                if (string.Equals(existing.id, item.id, StringComparison.Ordinal))
                {
                    rootHasSameId = true;
                    if (definition.stack_count > 1 &&
                        existing.value < definition.stack_count)
                        rootHasMergeableSameId = true;
                }
                if (!existing.is_bag) continue;
                ItemDefinition bagDefinition = existing.definition;
                if (!IsCurrentOrUnscoped(isCurrent) || bagDefinition == null ||
                    definition.can_be_inserted_in_bag == null ||
                    !definition.can_be_inserted_in_bag.Contains(bagDefinition.bag_type))
                    continue;
                List<Item> bagItems = existing.inventory;
                int bagSize = existing.inventory_size;
                if (!IsCurrentOrUnscoped(isCurrent) || bagItems == null ||
                    bagItems.Count > bagSize)
                    return false;
                bool sameId = false;
                bool mergeableSameId = false;
                for (int j = 0; j < bagItems.Count; j++)
                {
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                    Item bagItem = bagItems[j];
                    if (bagItem == null || bagItem.IsEmpty()) return false;
                    if (!string.Equals(bagItem.id, item.id, StringComparison.Ordinal))
                        continue;
                    sameId = true;
                    mergeableSameId |= definition.stack_count > 1 &&
                        bagItem.value < definition.stack_count;
                }
                if (sameId)
                {
                    sameIdBags.Add(existing);
                    if (mergeableSameId) mergeableSameIdBags.Add(existing);
                }
                else emptyBags.Add(existing);
            }
            if (!IsCurrentOrUnscoped(isCurrent)) return false;

            bool rootHasSpace = rootItems.Count < rootSize;
            if (definition.stack_count == 1)
            {
                // Native AddItem creates one distinct slot for each
                // nonstackable item. Its priority is the main list when it
                // already contains that id, then a matching bag, then the main
                // list, then an eligible empty bag.
                if (rootHasSameId && rootHasSpace)
                {
                    destinationOwner = destinationRoot;
                    destinationList = rootItems;
                }
                else if (TryFirstBagWithSpace(
                             sameIdBags, isCurrent,
                             out destinationOwner, out destinationList))
                {
                }
                else if (rootHasSpace)
                {
                    destinationOwner = destinationRoot;
                    destinationList = rootItems;
                }
                else if (!TryFirstBagWithSpace(
                             emptyBags, isCurrent,
                             out destinationOwner, out destinationList))
                {
                    return false;
                }
            }
            else
            {
                // A complete stack may cross custody only if the native
                // priority order has a distinct slot. Existing partial stacks
                // would merge or split the selected value, so refuse them.
                if (rootHasMergeableSameId || mergeableSameIdBags.Count != 0)
                    return false;
                if (rootHasSpace)
                {
                    destinationOwner = destinationRoot;
                    destinationList = rootItems;
                }
                else if (TryFirstBagWithSpace(
                             sameIdBags, isCurrent,
                             out destinationOwner, out destinationList))
                {
                }
                else if (!TryFirstBagWithSpace(
                             emptyBags, isCurrent,
                             out destinationOwner, out destinationList))
                {
                    return false;
                }
            }
            return IsCurrentOrUnscoped(isCurrent) &&
                destinationOwner != null && destinationList != null;
        }

        private static bool TryAddNestedCampaignItem(
            Item destinationRoot,
            Item item,
            int count,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || item == null ||
                count != item.value ||
                !TryChooseNestedChestItemDestination(
                    destinationRoot, item, isCurrent,
                    out Item owner, out List<Item> destination) ||
                destination == null || destination.Contains(item) ||
                ReferenceEquals(destination, item.inventory) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            int capacity = owner.inventory_size;
            if (!IsCurrentOrUnscoped(isCurrent) || destination.Count >= capacity ||
                !TryChooseNestedChestItemDestination(
                    destinationRoot, item, isCurrent,
                    out Item confirmedOwner, out List<Item> confirmedDestination) ||
                !ReferenceEquals(owner, confirmedOwner) ||
                !ReferenceEquals(destination, confirmedDestination) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            // No game callback runs between this final identity fence and the
            // direct append; the decoded nested item is inserted as-is rather
            // than passed through the lossy native Item(Item) copy.
            destination.Add(item);
            return true;
        }

        private sealed class NestedCustodyWalkEntry
        {
            internal Item Item;
            internal int Depth;
            internal bool RootSecondary;
            internal ushort RootIndex;
            internal byte[] PathListKinds;
            internal ushort[] PathIndices;
        }

        private static bool TryCollectNestedCustodyDocuments(
            IEnumerable<Item> roots,
            Func<bool> isCurrent,
            out Dictionary<string, int> documents)
        {
            documents = null;
            if (roots == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            var pending = new Stack<NestedCustodyWalkEntry>();
            var visited = new HashSet<Item>(CampaignChestItemReferenceComparer.Instance);
            foreach (Item root in roots)
            {
                if (root == null) continue;
                pending.Push(new NestedCustodyWalkEntry { Item = root, Depth = 0 });
            }
            var collected = new Dictionary<string, int>(StringComparer.Ordinal);
            int nodeCount = 0;
            while (pending.Count > 0)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                NestedCustodyWalkEntry visit = pending.Pop();
                Item item = visit.Item;
                if (item == null || visit.Depth < 0 || visit.Depth > MaxPersonalItemPathDepth ||
                    ++nodeCount > 8192 || !visited.Add(item) ||
                    !TrySerializeNestedChestMoveItem(
                        item, isCurrent, out string json) ||
                    string.IsNullOrEmpty(json) || !IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (collected.TryGetValue(json, out int previous))
                {
                    if (previous == int.MaxValue) return false;
                    collected[json] = previous + 1;
                }
                else
                {
                    collected.Add(json, 1);
                }

                List<Item> primary = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    (primary?.Count ?? 0) > 1024 ||
                    (secondary?.Count ?? 0) > 1024)
                    return false;
                if (secondary != null)
                    for (int index = secondary.Count - 1; index >= 0; index--)
                        if (secondary[index] != null)
                            pending.Push(new NestedCustodyWalkEntry
                            {
                                Item = secondary[index],
                                Depth = visit.Depth + 1
                            });
                if (primary != null)
                    for (int index = primary.Count - 1; index >= 0; index--)
                        if (primary[index] != null)
                            pending.Push(new NestedCustodyWalkEntry
                            {
                                Item = primary[index],
                                Depth = visit.Depth + 1
                            });
            }

            documents = collected;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryCollectNestedCustodyDocuments(
            Item root,
            Func<bool> isCurrent,
            out Dictionary<string, int> documents) =>
            TryCollectNestedCustodyDocuments(
                root == null ? null : new[] { root }, isCurrent, out documents);

        private static bool TryCollectNestedCustodyDocuments(
            RemotePersonalInventoryCheckpoint checkpoint,
            Func<bool> isCurrent,
            out Dictionary<string, int> documents)
        {
            return TryCollectNestedCustodyDocuments(
                checkpoint, isCurrent, out documents, out _);
        }

        private static bool TryCollectNestedCustodyDocuments(
            RemotePersonalInventoryCheckpoint checkpoint,
            Func<bool> isCurrent,
            out Dictionary<string, int> documents,
            out List<NestedChestCheckpointOccurrence> occurrences)
        {
            documents = null;
            occurrences = null;
            if (checkpoint?.Inventory == null ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            List<Item> primaryRoots = checkpoint.Inventory.inventory;
            List<Item> secondaryRoots = checkpoint.Inventory.secondary_inventory;
            if ((primaryRoots?.Count ?? 0) > 1024 ||
                (secondaryRoots?.Count ?? 0) > 1024 ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            var pending = new Stack<NestedCustodyWalkEntry>();
            if (secondaryRoots != null)
                for (int index = secondaryRoots.Count - 1; index >= 0; index--)
                    if (secondaryRoots[index] != null)
                        pending.Push(new NestedCustodyWalkEntry
                        {
                            Item = secondaryRoots[index],
                            Depth = 0,
                            RootSecondary = true,
                            RootIndex = checked((ushort)index),
                            PathListKinds = Array.Empty<byte>(),
                            PathIndices = Array.Empty<ushort>()
                        });
            if (primaryRoots != null)
                for (int index = primaryRoots.Count - 1; index >= 0; index--)
                    if (primaryRoots[index] != null)
                        pending.Push(new NestedCustodyWalkEntry
                        {
                            Item = primaryRoots[index],
                            Depth = 0,
                            RootSecondary = false,
                            RootIndex = checked((ushort)index),
                            PathListKinds = Array.Empty<byte>(),
                            PathIndices = Array.Empty<ushort>()
                        });

            var visited = new HashSet<Item>(
                CampaignChestItemReferenceComparer.Instance);
            var collected = new Dictionary<string, int>(StringComparer.Ordinal);
            var captured = new List<NestedChestCheckpointOccurrence>();
            int nodeCount = 0;
            while (pending.Count > 0)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                NestedCustodyWalkEntry visit = pending.Pop();
                Item item = visit.Item;
                if (item == null || visit.Depth < 0 ||
                    visit.Depth > MaxPersonalItemPathDepth ||
                    ++nodeCount > 8192 || !visited.Add(item) ||
                    !TrySerializeNestedChestMoveItem(
                        item, isCurrent, out string json) ||
                    string.IsNullOrEmpty(json) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (collected.TryGetValue(json, out int previous))
                {
                    if (previous == int.MaxValue) return false;
                    collected[json] = previous + 1;
                }
                else
                {
                    collected.Add(json, 1);
                }
                captured.Add(new NestedChestCheckpointOccurrence
                {
                    Key = BuildNestedChestCheckpointOccurrenceKey(
                        checkpoint.Revision,
                        visit.RootSecondary,
                        visit.RootIndex,
                        visit.PathListKinds,
                        visit.PathIndices),
                    ItemJson = json
                });

                List<Item> primary = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    (primary?.Count ?? 0) > 1024 ||
                    (secondary?.Count ?? 0) > 1024)
                    return false;
                PushNestedChestCheckpointChildren(
                    pending, visit, primary, rootSecondary: false);
                PushNestedChestCheckpointChildren(
                    pending, visit, secondary, rootSecondary: true);
            }

            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            documents = collected;
            occurrences = captured;
            return true;
        }

        private static void PushNestedChestCheckpointChildren(
            Stack<NestedCustodyWalkEntry> pending,
            NestedCustodyWalkEntry parent,
            List<Item> children,
            bool rootSecondary)
        {
            if (children == null) return;
            for (int index = children.Count - 1; index >= 0; index--)
            {
                Item child = children[index];
                if (child == null) continue;
                byte[] kinds = new byte[parent.PathListKinds.Length + 1];
                ushort[] indices = new ushort[parent.PathIndices.Length + 1];
                Array.Copy(parent.PathListKinds, kinds, parent.PathListKinds.Length);
                Array.Copy(parent.PathIndices, indices, parent.PathIndices.Length);
                kinds[kinds.Length - 1] = rootSecondary ? (byte)1 : (byte)0;
                indices[indices.Length - 1] = checked((ushort)index);
                pending.Push(new NestedCustodyWalkEntry
                {
                    Item = child,
                    Depth = parent.Depth + 1,
                    RootSecondary = parent.RootSecondary,
                    RootIndex = parent.RootIndex,
                    PathListKinds = kinds,
                    PathIndices = indices
                });
            }
        }

        private static bool TryResolveNestedChestWitnessPath(
            Item root,
            bool hasRootList,
            bool rootSecondary,
            ushort rootIndex,
            byte[] pathListKinds,
            ushort[] pathIndices,
            Func<bool> isCurrent,
            out Item selected,
            out List<Item> ancestors,
            out List<Item> selectedList,
            out int selectedIndex)
        {
            selected = null;
            ancestors = null;
            selectedList = null;
            selectedIndex = -1;
            if (root == null || pathListKinds == null || pathIndices == null ||
                pathListKinds.Length != pathIndices.Length ||
                pathListKinds.Length > InventoryOperationV3Codec.MaxNestedChestDepositPathDepth ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            Item rootItem;
            if (hasRootList)
            {
                List<Item> rootItems = rootSecondary
                    ? root.secondary_inventory
                    : root.inventory;
                if (!IsCurrentOrUnscoped(isCurrent) || rootItems == null ||
                    rootIndex >= rootItems.Count)
                    return false;
                rootItem = rootItems[rootIndex];
            }
            else
            {
                if (rootSecondary || rootIndex != 0U)
                    return false;
                rootItem = root;
            }
            if (rootItem == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            var ancestorNodes = new List<Item>();
            Item current = rootItem;
            List<Item> list = null;
            int index = -1;
            for (int edge = 0; edge < pathIndices.Length; edge++)
            {
                if (!IsCurrentOrUnscoped(isCurrent) || pathListKinds[edge] > 1U)
                    return false;
                ancestorNodes.Add(current);
                list = pathListKinds[edge] == 1U
                    ? current.secondary_inventory
                    : current.inventory;
                index = pathIndices[edge];
                if (!IsCurrentOrUnscoped(isCurrent) || list == null ||
                    index < 0 || index >= list.Count || list[index] == null)
                    return false;
                current = list[index];
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
            }

            selected = current;
            ancestors = ancestorNodes;
            selectedList = list;
            selectedIndex = index;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryFirstBagWithSpace(
            List<Item> bags,
            Func<bool> isCurrent,
            out Item owner,
            out List<Item> items)
        {
            owner = null;
            items = null;
            if (bags == null) return false;
            for (int i = 0; i < bags.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item bag = bags[i];
                List<Item> candidate = bag?.inventory;
                int capacity = bag?.inventory_size ?? 0;
                if (!IsCurrentOrUnscoped(isCurrent) || candidate == null ||
                    candidate.Count >= capacity)
                    continue;
                owner = bag;
                items = candidate;
                return true;
            }
            return false;
        }

        private static bool IsNestedChestItemMovePlanCurrent(
            NestedChestItemMovePlan plan,
            Func<bool> isCurrent)
        {
            if (plan == null || !IsCurrentOrUnscoped(isCurrent) ||
                plan.SourceList == null || plan.DestinationList == null ||
                !ReferenceEquals(plan.SourceOwner?.inventory, plan.SourceList) ||
                !ReferenceEquals(plan.DestinationOwner?.inventory,
                    plan.DestinationList) ||
                plan.SourceIndex < 0 ||
                plan.SourceIndex >= plan.SourceList.Count ||
                !ReferenceEquals(plan.SourceList[plan.SourceIndex], plan.Item) ||
                plan.DestinationList.Contains(plan.Item))
                return false;
            if (!ReferenceEquals(plan.DestinationOwner, plan.DestinationRoot) &&
                !ContainsItemReferenceGuarded(
                    plan.DestinationRoot, plan.DestinationOwner, 0, isCurrent))
                return false;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryApplyNestedChestItemMovePlan(
            NestedChestItemMovePlan plan,
            Func<bool> isCurrent)
        {
            if (!IsNestedChestItemMovePlanCurrent(plan, isCurrent) ||
                plan.Count != plan.Item.value)
                return false;

            int destinationCapacity = plan.DestinationOwner.inventory_size;
            if (!IsCurrentOrUnscoped(isCurrent) ||
                plan.DestinationList.Count >= destinationCapacity ||
                !TryCreateNestedChestItemMovePlan(
                    plan.SourceRoot, plan.DestinationRoot, plan.Item,
                    plan.FromBag, plan.Count, plan.ToChest, isCurrent,
                    out NestedChestItemMovePlan currentPlan) ||
                !ReferenceEquals(currentPlan.SourceList, plan.SourceList) ||
                currentPlan.SourceIndex != plan.SourceIndex ||
                !ReferenceEquals(currentPlan.DestinationOwner,
                    plan.DestinationOwner) ||
                !ReferenceEquals(currentPlan.DestinationList,
                    plan.DestinationList) ||
                !IsNestedChestItemMovePlanCurrent(plan, isCurrent))
                return false;

            // The native AddItem path clones with Item(Item), which drops
            // secondary_inventory. Moving the exact selected reference into a
            // preselected distinct list keeps the complete bounded tree and
            // avoids a clone/merge/partial rollback window.
            plan.DestinationList.Add(plan.Item);
            plan.SourceList.RemoveAt(plan.SourceIndex);
            plan.Item.equipped_as = ItemDefinition.EquipmentType.None;
            return true;
        }

        private LocalTypedNestedMoveAdmission TryCaptureLocalTypedNestedChestMoveProof(
            WorldGameObject chest,
            ChestGUI gui,
            MultiInventory playerInventory,
            MultiInventory chestInventory,
            out LocalTypedNestedChestMoveProof proof)
        {
            proof = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (online == null || transport == null || lobby == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) || session == null)
                return LocalTypedNestedMoveAdmission.Vanilla;

            CampaignOperationBindingStatus campaignStatus =
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, out CampaignOperationBinding campaign);
            if (campaignStatus == CampaignOperationBindingStatus.NoTypedCampaign)
                return LocalTypedNestedMoveAdmission.Vanilla;
            if (campaignStatus != CampaignOperationBindingStatus.Bound ||
                campaign == null)
                return LocalTypedNestedMoveAdmission.Refused;

            // A current typed session owns this item action even while the
            // online transport is disabled. If any authority or root check
            // fails, do not fall through to the native lossy copy constructor.
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            object worldRoot = game?.world_root;
            WorldGameObject player = game?.player;
            Item playerData = player?.data;
            List<Item> playerPrimary = playerData?.inventory;
            List<Item> playerSecondary = playerData?.secondary_inventory;
            if (!isActiveAndEnabled || isSyncEnabled || isApplyingRemote ||
                online.IsOnlineCoopEnabled ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                !MainGame.game_started || game == null || save == null ||
                slot == null || worldRoot == null || player == null ||
                playerData == null ||
                !ReferenceEquals(chest?.data,
                    chestInventory?.all != null && chestInventory.all.Count > 0
                        ? chestInventory.all[0]?.data : null) ||
                !ReferenceEquals(playerInventory?.all != null && playerInventory.all.Count > 0
                        ? playerInventory.all[0]?.data : null,
                    playerData) ||
                !transport.IsStateReceiverSessionBound(session) ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId ||
                session.LocalActorSteamId != SteamUser.GetSteamID().m_SteamID ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID !=
                    session.HostSteamId ||
                SteamMatchmaking.GetNumLobbyMembers(lobby.CurrentLobbyID) != 1 ||
                online.GetRemotePlayersSnapshot().Count != 0 ||
                !IsNativeCampaignChestItemTreeTarget(chest))
                return LocalTypedNestedMoveAdmission.Refused;

            if (!SteamIdCharacterResolver.TryResolve(
                    session.LocalActorSteamId,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) || handle == null ||
                handle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCapture(
                    handle, out CharacterHandleContinuation continuation,
                    out CharacterHandleFailure _) || continuation == null ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle, out WorldGameObject resolvedPlayer,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resolvedPlayer, player) ||
                !campaign.IsPassiveCurrent() ||
                !ReferenceEquals(campaign.ReadCurrentHead(), campaign.AdmittedHead) ||
                !campaign.IsPassiveCurrent() ||
                !transport.IsStateReceiverSessionBound(session) ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.save_slot, slot) ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(game.player, player) ||
                !ReferenceEquals(player.data, playerData) ||
                !ReferenceEquals(playerData.inventory, playerPrimary) ||
                !ReferenceEquals(playerData.secondary_inventory, playerSecondary) ||
                !IsNativeCampaignChestItemTreeTarget(chest))
                return LocalTypedNestedMoveAdmission.Refused;

            proof = new LocalTypedNestedChestMoveProof
            {
                Owner = this,
                Online = online,
                Transport = transport,
                Lobby = lobby,
                Game = game,
                Save = save,
                Slot = slot,
                WorldRoot = worldRoot,
                Player = player,
                PlayerData = playerData,
                PlayerPrimary = playerPrimary,
                PlayerSecondary = playerSecondary,
                Lifecycle = inventorySyncLifecycleIncarnation,
                ReceiverCycle = receiverSubscriptionCycle,
                Session = session,
                Handle = handle,
                Continuation = continuation,
                Campaign = campaign,
                CharacterGeneration = SteamIdCharacterResolver.SessionGeneration,
                SteamId = session.LocalActorSteamId
            };
            return IsLocalTypedNestedChestMoveProofCurrent(proof, chest)
                ? LocalTypedNestedMoveAdmission.Admitted
                : LocalTypedNestedMoveAdmission.Refused;
        }

        private bool IsLocalTypedNestedChestMoveProofCurrent(
            LocalTypedNestedChestMoveProof proof,
            WorldGameObject chest)
        {
            if (proof == null || !ReferenceEquals(proof.Owner, this) ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                !isActiveAndEnabled || isSyncEnabled || isApplyingRemote ||
                !ReferenceEquals(inventorySyncLifecycleIncarnation,
                    proof.Lifecycle) ||
                !ReferenceEquals(receiverSubscriptionCycle, proof.ReceiverCycle) ||
                !ReferenceEquals(OnlineCoopManager.Instance, proof.Online) ||
                proof.Online?.IsOnlineCoopEnabled != false ||
                !ReferenceEquals(SteamP2PManager.Instance, proof.Transport) ||
                !ReferenceEquals(SteamLobbyManager.Instance, proof.Lobby) ||
                !proof.Lobby.IsInLobby ||
                proof.Lobby.CurrentLobbyID.m_SteamID != proof.Session.LobbyId ||
                !proof.Transport.IsStateReceiverSessionBound(proof.Session) ||
                proof.Session.Role != ActorOperationSessionRole.Host ||
                proof.Session.LocalActorSteamId != proof.Session.HostSteamId ||
                proof.Session.LocalActorSteamId != proof.SteamId ||
                !SteamManager.Initialized ||
                SteamUser.GetSteamID().m_SteamID != proof.SteamId ||
                SteamMatchmaking.GetLobbyOwner(proof.Lobby.CurrentLobbyID).m_SteamID !=
                    proof.Session.HostSteamId ||
                SteamMatchmaking.GetNumLobbyMembers(proof.Lobby.CurrentLobbyID) != 1 ||
                proof.Online.GetRemotePlayersSnapshot().Count != 0 ||
                !MainGame.game_started ||
                !ReferenceEquals(MainGame.me, proof.Game) ||
                !ReferenceEquals(proof.Game.save, proof.Save) ||
                !ReferenceEquals(proof.Game.save_slot, proof.Slot) ||
                !ReferenceEquals(proof.Game.world_root, proof.WorldRoot) ||
                !ReferenceEquals(proof.Game.player, proof.Player) ||
                !ReferenceEquals(proof.Player?.data, proof.PlayerData) ||
                !ReferenceEquals(proof.PlayerData?.inventory, proof.PlayerPrimary) ||
                !ReferenceEquals(proof.PlayerData?.secondary_inventory,
                    proof.PlayerSecondary) ||
                SteamIdCharacterResolver.SessionGeneration !=
                    proof.CharacterGeneration ||
                !proof.Campaign.IsPassiveCurrent() ||
                !IsNativeCampaignChestItemTreeTarget(chest))
                return false;
            if (!SteamIdCharacterResolver.TryResume(
                    proof.Continuation, out SteamIdCharacterHandle resumed,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resumed, proof.Handle) ||
                resumed.SteamId != proof.SteamId)
                return false;
            if (!IsNativeCampaignChestItemTreeTarget(chest))
                return false;
            return isActiveAndEnabled && !isSyncEnabled && !isApplyingRemote &&
                ReferenceEquals(InventorySync.Instance, this) &&
                ReferenceEquals(inventorySyncLifecycleIncarnation, proof.Lifecycle) &&
                ReferenceEquals(receiverSubscriptionCycle, proof.ReceiverCycle) &&
                ReferenceEquals(OnlineCoopManager.Instance, proof.Online) &&
                !proof.Online.IsOnlineCoopEnabled &&
                ReferenceEquals(SteamP2PManager.Instance, proof.Transport) &&
                proof.Transport.IsStateReceiverSessionBound(proof.Session) &&
                ReferenceEquals(SteamLobbyManager.Instance, proof.Lobby) &&
                proof.Lobby.IsInLobby &&
                proof.Lobby.CurrentLobbyID.m_SteamID == proof.Session.LobbyId &&
                ReferenceEquals(MainGame.me, proof.Game) &&
                ReferenceEquals(proof.Game.save, proof.Save) &&
                ReferenceEquals(proof.Game.save_slot, proof.Slot) &&
                ReferenceEquals(proof.Game.world_root, proof.WorldRoot) &&
                ReferenceEquals(proof.Game.player, proof.Player) &&
                ReferenceEquals(proof.Player.data, proof.PlayerData) &&
                ReferenceEquals(proof.PlayerData.inventory, proof.PlayerPrimary) &&
                ReferenceEquals(proof.PlayerData.secondary_inventory,
                    proof.PlayerSecondary) &&
                SteamIdCharacterResolver.SessionGeneration ==
                    proof.CharacterGeneration &&
                proof.Campaign.IsPassiveCurrent();
        }

        private bool TryMoveNestedItemLocallyForTypedHost(
            LocalTypedNestedChestMoveProof proof,
            ChestGUI gui,
            WorldGameObject chest,
            Item item,
            int count,
            bool toChest,
            Item fromBag,
            MultiInventory playerInventory,
            MultiInventory chestInventory,
            bool afterCountGui)
        {
            if (proof == null || gui == null || chest == null || item == null ||
                count <= 0 || !IsLocalTypedNestedChestMoveProofCurrent(proof, chest) ||
                !ChestGuiMoveItemOperationPatch.HasExactNativeBindings(
                    gui, chest, playerInventory, chestInventory) ||
                !ReferenceEquals((toChest ? gui.player_panel : gui.chest_panel)?.selected_item,
                    item))
                return false;

            Item chestData = chest.data;
            Item sourceRoot = toChest ? proof.PlayerData : chestData;
            Item destinationRoot = toChest ? chestData : proof.PlayerData;
            if (!TryCreateNestedChestItemMovePlan(
                    sourceRoot, destinationRoot, item, fromBag, count, toChest,
                    () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest),
                    out NestedChestItemMovePlan plan) ||
                !TrySerializeNestedChestMoveItem(
                    item,
                    () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest),
                    out string _) ||
                !IsLocalTypedNestedChestMoveProofCurrent(proof, chest) ||
                !IsNestedChestItemMovePlanCurrent(
                    plan, () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest)) ||
                !IsNativeCampaignChestItemTreeTarget(chest,
                    () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest)) ||
                !IsLocalTypedNestedChestMoveProofCurrent(proof, chest))
                return false;

            if (!TryApplyNestedChestItemMovePlan(
                    plan, () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest)))
                return false;

            // The movement is local-only. It does not enable the network
            // inventory synchronizer or emit a gameplay frame. The ordinary
            // host checkpoint path persists this exact tree on the next save.
            RefreshNestedChestMoveUi(
                gui, item, toChest, afterCountGui,
                () => IsLocalTypedNestedChestMoveProofCurrent(proof, chest));
            return true;
        }

        private static void RefreshNestedChestMoveUi(
            ChestGUI gui,
            Item item,
            bool toChest,
            bool afterCountGui,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || gui == null || item == null)
                return;
            if (item.is_bag)
            {
                bool redrawn = false;
                try
                {
                    var redraw = typeof(ChestGUI).GetMethod(
                        "FullRedrawPanels",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic);
                    if (redraw != null && redraw.GetParameters().Length == 1)
                    {
                        redraw.Invoke(gui, new object[] { -1 });
                        redrawn = true;
                    }
                }
                catch (Exception)
                {
                    // The item transfer remains complete; normal panel
                    // lifecycle will redraw it after an update.
                }
                if (redrawn || !IsCurrentOrUnscoped(isCurrent)) return;
            }

            if (!TryRefreshNestedChestMoveUiStep(
                    "player panel redraw",
                    () => gui.player_panel?.Redraw(), isCurrent) ||
                !TryRefreshNestedChestMoveUiStep(
                    "chest panel redraw",
                    () => gui.chest_panel?.Redraw(), isCurrent))
                return;
            if (!toChest && !TryRefreshNestedChestMoveUiStep(
                    "withdrawal equip callback",
                    () => MainGame.me?.player?.TryEquipPickupedDrop(item, false),
                    isCurrent))
                return;
            InventoryPanelGUI selected = toChest ? gui.player_panel : gui.chest_panel;
            if (!TryRefreshNestedChestMoveUiStep(
                    "selection update",
                    () => selected?.UpdateSelection(afterCountGui), isCurrent))
                return;
            TryRefreshNestedChestMoveUiStep(
                "tooltip redraw", () => TooltipsManager.Redraw(), isCurrent);
        }

        private static bool TryRefreshNestedChestMoveUiStep(
            string stepName,
            Action step,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            try
            {
                step?.Invoke();
            }
            catch (Exception ex)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Nested chest item transfer UI " +
                    stepName + " failed: " + ex.Message);
            }
            return IsCurrentOrUnscoped(isCurrent);
        }
    }
}
