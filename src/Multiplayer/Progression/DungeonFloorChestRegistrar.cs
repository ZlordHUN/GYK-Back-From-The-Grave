using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The draw side of floor chest identity (decision 108, note EQ, slice d-floor4 parts a and b). The postfix on
    // DungeonRoomInterior.DrawRoom calls RecordDrawnRoom once per drawn room. It records each floor container that the
    // native draw spawned under the floor's root, keyed by DungeonFloorChestKey. A chest is recorded only when exactly one
    // spawned object matches its object id and exact spawn position. Two matches make the key ambiguous, and no match
    // records nothing. Either way the chest stays unroutable (fail closed).
    //
    // This file is also the game side of the copy and personal interfaces in DungeonFloorChestProtocol.cs: a native chest
    // copy, the local player's items, and the reverse lookup from a chest to its key. Main-thread only. Nothing here
    // changes a chest or the save except through a holder's accepted move (see the protocol).
    internal static class DungeonFloorChestRegistrar
    {
        private static readonly DungeonFloorChestRegistry<WorldGameObject> registry =
            new DungeonFloorChestRegistry<WorldGameObject>();
        private static readonly ConditionalWeakTable<WorldGameObject, string> chestKeys =
            new ConditionalWeakTable<WorldGameObject, string>();

        internal static DungeonFloorChestRegistry<WorldGameObject> Registry => registry;

        // Connects the protocol to this registry and to the local player. Idempotent.
        internal static void Install()
        {
            DungeonFloorChestCopies.Resolver = ResolveCopy;
            DungeonFloorChestCopies.KeyOf = KeyOfChest;
            DungeonFloorChestCopies.Personal = LocalPersonal;
        }

        internal static void RecordDrawnRoom(TextureDrawer root, DungeonRoomInterior room, Vector2 offset)
        {
            Install();
            if (root == null || room == null || room.interior_objects == null ||
                root.cur_dungeon_preset == null) return;
            int level = root.cur_dungeon_preset.dungeon_level;
            GameSave save = MainGame.me?.save;
            if (save == null ||
                !DungeonRegistryState.TryCaptureFloorReference(save, level, out DungeonFloorReference reference))
                return;

            Transform rootTransform = root.transform;
            int childCount = rootTransform.childCount;
            for (int i = 0; i < room.interior_objects.Count; i++)
            {
                SerializedWGO placed = room.interior_objects[i];
                if (placed == null || placed.obj_type != SerializedWGO.WorldObjectType.WGO ||
                    string.IsNullOrEmpty(placed.id)) continue;

                Vector2 at = placed.coordinates + offset;
                int x = Mathf.RoundToInt(at.x);
                int y = Mathf.RoundToInt(at.y);
                if (!DungeonFloorChestKey.TryBuild(level, reference.Seed, reference.RandomCalls,
                        placed.id, x, y, out string key)) continue;

                var matches = new List<WorldGameObject>();
                for (int c = 0; c < childCount; c++)
                {
                    WorldGameObject child = rootTransform.GetChild(c).GetComponent<WorldGameObject>();
                    if (child == null || child.is_removed || child.obj_id != placed.id) continue;
                    Vector3 local = child.transform.localPosition;
                    if (Mathf.Abs(local.x - at.x) > 0.01f || Mathf.Abs(local.y - at.y) > 0.01f) continue;
                    if (child.data == null || child.data.inventory_size <= 0) continue;
                    matches.Add(child);
                }

                // One match registers the chest. Two or more give the key a second entry, which the registry
                // marks ambiguous.
                for (int m = 0; m < matches.Count; m++)
                {
                    registry.TryRecord(key, matches[m], root);
                    chestKeys.Remove(matches[m]);
                    chestKeys.Add(matches[m], key);
                }
            }
        }

        // A floor's entries leave with its drawn root (DestroyTiles).
        internal static void RemoveRoot(object root) => registry.RemoveOwner(root);

        // A GUI callback must still target the exact registered native chest it opened. A stale GUI cannot use its old
        // floor key to redirect a move to a newly drawn chest that happens to reuse the key.
        internal static bool IsCurrentChest(string floorKey, object target)
        {
            WorldGameObject chest = target as WorldGameObject;
            return chest != null && !chest.is_removed && registry.TryGet(floorKey, out WorldGameObject current) &&
                ReferenceEquals(chest, current);
        }

        // A new world (save slot change, disconnect) forgets every floor and retires unresolved raw-item quarantine.
        // The exact references are deliberately discarded, never restored into a later campaign.
        internal static void Clear()
        {
            registry.Clear();
            LocalPersonal.RetireOutstanding();
        }

        private static IDungeonFloorChestCopy ResolveCopy(string floorKey)
        {
            if (!registry.TryGet(floorKey, out WorldGameObject chest)) return null;
            return new WorldGameObjectCopy(floorKey, chest);
        }

        private static string KeyOfChest(object chest)
        {
            var world = chest as WorldGameObject;
            if (world == null) return null;
            return chestKeys.TryGetValue(world, out string key) ? key : null;
        }

        private static readonly IDungeonFloorChestPersonal LocalPersonal = new LocalPlayerItems();

        // A native floor container, seen through the protocol's copy interface.
        private sealed class WorldGameObjectCopy : IDungeonFloorChestCopy
        {
            private sealed class StackChange
            {
                internal List<Item> Items;
                internal Item Item;
                internal int Index;
                internal int BeforeValue;
                internal int Amount;
                internal bool Removed;
            }

            private readonly string floorKey;
            private readonly WorldGameObject chest;
            private readonly Item data;
            private readonly List<Item> inventory;

            internal WorldGameObjectCopy(string floorKey, WorldGameObject chest)
            {
                this.floorKey = floorKey;
                this.chest = chest;
                data = chest?.data;
                inventory = data?.inventory;
            }

            public bool IsCurrent() => IsCurrentChest(floorKey, chest) && data != null && inventory != null &&
                ReferenceEquals(chest?.data, data) && ReferenceEquals(data.inventory, inventory);

            public bool TryToken(out string token)
            {
                token = string.Empty;
                if (!IsCurrent() || NativeItemStateBoundary.HasNestedSecondary(data, true))
                    return false;
                try
                {
                    string captured = InventorySync.FloorChestRevisionToken(chest);
                    if (!IsCurrent() || string.IsNullOrEmpty(captured)) return false;
                    token = captured;
                    return true;
                }
                catch (Exception)
                {
                    // A state the native wire cannot serialize is a local refusal, not a
                    // failed handler. The holder can still send the refusal for its forward.
                    return false;
                }
            }

            // Mutations use an exact canonical stack state. Item.RemoveItem(itemId, ...) can select a different stack
            // with the same id but a different quality, durability, parameters, or nested state.
            public int TryMove(bool toChest, string itemJson, int count)
            {
                Item item = InventorySync.DeserializeItem(itemJson);
                if (!IsCurrent() || data == null || item == null || item.IsEmpty() ||
                    string.IsNullOrEmpty(item.id) || count <= 0)
                    return 0;
                List<Item> inventory = this.inventory;
                if (inventory == null) return 0;
                string campaignState = ItemStateKey(item, ItemOwnershipContext.CampaignWorldState);
                if (string.IsNullOrEmpty(campaignState)) return 0;

                if (toChest)
                {
                    // Character-only item fields cannot become campaign-owned chest state. Refuse such an item instead
                    // of silently stripping its personal state during the relay or save.
                    string personalState = ItemStateKey(item, ItemOwnershipContext.SteamIdCharacterState);
                    if (!string.Equals(personalState, campaignState, StringComparison.Ordinal) ||
                        (RequiresSingleStackState(item) && HasDifferentStateForId(inventory, item.id, campaignState,
                            ItemOwnershipContext.CampaignWorldState)) || !IsCurrent()) return 0;
                    int before = CountExact(inventory, campaignState, ItemOwnershipContext.CampaignWorldState);
                    item.value = count;
                    if (!data.CanAddItem(item, true, true) || !IsCurrent()) return 0;
                    if (!IsCurrent() || (RequiresSingleStackState(item) && HasDifferentStateForId(inventory, item.id,
                            campaignState, ItemOwnershipContext.CampaignWorldState)) || !IsCurrent()) return 0;
                    data.AddItem(item, true);
                    if (!IsCurrent()) return 0;
                    int after = CountExact(inventory, campaignState, ItemOwnershipContext.CampaignWorldState);
                    return Math.Max(0, Math.Min(count, after - before));
                }

                if (CountExact(inventory, campaignState, ItemOwnershipContext.CampaignWorldState) < count ||
                    !IsCurrent()) return 0;

                int remaining = count;
                var changes = new List<StackChange>();
                var visited = new HashSet<Item>();
                for (int i = inventory.Count - 1; i >= 0 && remaining > 0; i--)
                {
                    Item stack = inventory[i];
                    if (stack == null || !visited.Add(stack)) continue;
                    string stackState = ItemStateKey(stack, ItemOwnershipContext.CampaignWorldState);
                    if (!IsCurrent() || i >= inventory.Count || !ReferenceEquals(inventory[i], stack)) return 0;
                    if (!string.Equals(stackState, campaignState, StringComparison.Ordinal)) continue;
                    int moved = Math.Min(remaining, Math.Max(0, stack.value));
                    if (moved <= 0) continue;
                    changes.Add(new StackChange
                    {
                        Items = inventory,
                        Item = stack,
                        Index = i,
                        BeforeValue = stack.value,
                        Amount = moved,
                        Removed = stack.value == moved
                    });
                    remaining -= moved;
                }
                if (remaining != 0 || !IsCurrent()) return 0;
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (!IsCurrent() || !ReferenceEquals(change.Items, inventory) ||
                        change.Index >= inventory.Count ||
                        !ReferenceEquals(inventory[change.Index], change.Item) ||
                        change.Item.value != change.BeforeValue)
                        return 0;
                }
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (change.Removed) inventory.RemoveAt(change.Index);
                    else change.Item.value = change.BeforeValue - change.Amount;
                }
                return count;
            }

            // Reverse only the exact stack state measured as moved. No ID-only selection or speculative refund is used.
            public bool Undo(bool toChest, string itemJson, int moved)
            {
                Item item = InventorySync.DeserializeItem(itemJson);
                if (!IsCurrent() || item == null ||
                    item.IsEmpty() || string.IsNullOrEmpty(item.id) || moved <= 0)
                    return false;
                item.value = moved;
                string state = ItemStateKey(item, ItemOwnershipContext.CampaignWorldState);
                if (string.IsNullOrEmpty(state) || !IsCurrent()) return false;
                if (toChest)
                    return RemoveExact(state, moved,
                        ItemOwnershipContext.CampaignWorldState) && IsCurrent();
                for (int i = 0; i < inventory.Count; i++)
                {
                    Item stack = inventory[i];
                    if (stack == null) continue;
                    string stackState = ItemStateKey(stack, ItemOwnershipContext.CampaignWorldState);
                    if (!IsCurrent() || i >= inventory.Count || !ReferenceEquals(inventory[i], stack))
                        return false;
                    if (string.Equals(stackState, state, StringComparison.Ordinal))
                    {
                        if (!IsCurrent() || i >= inventory.Count || !ReferenceEquals(inventory[i], stack))
                            return false;
                        stack.value += moved;
                        return true;
                    }
                }
                if (inventory.Count >= data.inventory_size || !IsCurrent()) return false;
                inventory.Add(item);
                return true;
            }

            private bool RemoveExact(string state, int count, ItemOwnershipContext context)
            {
                if (!IsCurrent()) return false;
                List<Item> inventory = this.inventory;
                if (inventory == null || string.IsNullOrEmpty(state) || count <= 0 ||
                    CountExact(inventory, state, context) < count || !IsCurrent() ||
                    !ReferenceEquals(this.inventory, inventory)) return false;
                int remaining = count;
                var changes = new List<StackChange>();
                var visited = new HashSet<Item>();
                for (int i = inventory.Count - 1; i >= 0 && remaining > 0; i--)
                {
                    Item stack = inventory[i];
                    if (stack == null || !visited.Add(stack)) continue;
                    string stackState = ItemStateKey(stack, context);
                    if (!IsCurrent() || !ReferenceEquals(this.inventory, inventory) ||
                        i >= inventory.Count || !ReferenceEquals(inventory[i], stack)) return false;
                    if (!string.Equals(stackState, state, StringComparison.Ordinal)) continue;
                    int moved = Math.Min(remaining, Math.Max(0, stack.value));
                    if (moved <= 0) continue;
                    changes.Add(new StackChange
                    {
                        Items = inventory,
                        Item = stack,
                        Index = i,
                        BeforeValue = stack.value,
                        Amount = moved,
                        Removed = stack.value == moved
                    });
                    remaining -= moved;
                }
                if (remaining != 0 || !IsCurrent() || !ReferenceEquals(this.inventory, inventory)) return false;
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (!IsCurrent() || !ReferenceEquals(this.inventory, inventory) ||
                        change.Index >= inventory.Count ||
                        !ReferenceEquals(inventory[change.Index], change.Item) ||
                        change.Item.value != change.BeforeValue)
                        return false;
                }
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (change.Removed) inventory.RemoveAt(change.Index);
                    else change.Item.value = change.BeforeValue - change.Amount;
                }
                return true;
            }

            public List<string> ItemJsons()
            {
                var result = new List<string>();
                if (!IsCurrent()) return result;
                if (!IsCurrent()) return result;
                foreach (Item item in inventory)
                {
                    if (item == null || item.IsEmpty()) continue;
                    string json = InventorySync.SerializeItem(item, ItemOwnershipContext.CampaignWorldState, () => true);
                    if (!string.IsNullOrEmpty(json)) result.Add(json);
                }
                return result;
            }

            // Replaces the primary contents in place, so the native list keeps its identity.
            public bool TryReplaceContents(IList<string> itemJsons)
            {
                if (!IsCurrent() || itemJsons == null) return false;
                var items = new List<Item>();
                foreach (string json in itemJsons)
                {
                    Item item = InventorySync.DeserializeItem(json);
                    if (item == null || item.IsEmpty()) return false;
                    items.Add(item);
                }
                if (!IsCurrent()) return false;
                inventory.Clear();
                inventory.AddRange(items);
                return true;
            }
        }

        private static string ItemStateKey(Item source, ItemOwnershipContext context)
        {
            if (source == null || source.IsEmpty()) return null;
            string json = InventorySync.SerializeItem(source, context, () => true);
            Item normalized = InventorySync.DeserializeItem(json);
            if (normalized == null || normalized.IsEmpty()) return null;
            normalized.value = 1;
            return InventorySync.SerializeItem(normalized, context, () => true);
        }

        private static int CountExact(List<Item> inventory, string state, ItemOwnershipContext context)
        {
            if (inventory == null || string.IsNullOrEmpty(state)) return 0;
            int count = 0;
            foreach (Item item in inventory)
            {
                if (item == null || !string.Equals(ItemStateKey(item, context), state, StringComparison.Ordinal)) continue;
                count = count >= int.MaxValue - Math.Max(0, item.value)
                    ? int.MaxValue
                    : count + Math.Max(0, item.value);
            }
            return count;
        }

        private static bool HasDifferentStateForId(List<Item> inventory, string itemId, string targetState,
            ItemOwnershipContext context)
        {
            if (inventory == null) return false;
            foreach (Item item in inventory)
            {
                if (item == null || !string.Equals(item.id, itemId, StringComparison.Ordinal)) continue;
                if (!string.Equals(ItemStateKey(item, context), targetState, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        // Native non-stackables such as tools can coexist in separate slots with one ID and distinct durability.
        // Unknown definitions and stackable items keep the conservative single-state rule.
        private static bool RequiresSingleStackState(Item item) =>
            item == null || item.definition == null || item.definition.stack_count != 1;

        // The local player's own items. A deposit needs the items; a withdrawal needs room for the count (checked before the
        // take is sent, and checked again when the answer arrives).
        private sealed class LocalPlayerItems : IDungeonFloorChestPersonal
        {
            private readonly struct ReservationIdentity : IEquatable<ReservationIdentity>
            {
                internal ReservationIdentity(DungeonFloorChestPersonalScope scope, ulong requester, uint operationId)
                {
                    Scope = scope;
                    Requester = requester;
                    OperationId = operationId;
                }

                private DungeonFloorChestPersonalScope Scope { get; }
                private ulong Requester { get; }
                private uint OperationId { get; }

                public bool Equals(ReservationIdentity other) => ReferenceEquals(Scope, other.Scope) &&
                    Requester == other.Requester && OperationId == other.OperationId;
                public override bool Equals(object value) => value is ReservationIdentity other && Equals(other);
                public override int GetHashCode() =>
                    ((Scope == null ? 0 : RuntimeHelpers.GetHashCode(Scope)) * 397 ^ Requester.GetHashCode()) * 397 ^
                    OperationId.GetHashCode();
            }

            private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
            {
                internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
                public bool Equals(T left, T right) => ReferenceEquals(left, right);
                public int GetHashCode(T value) => value == null ? 0 : RuntimeHelpers.GetHashCode(value);
            }

            private sealed class StackChange
            {
                internal List<Item> Items;
                internal Item Item;
                internal int Index;
                internal int BeforeValue;
                internal int Amount;
                internal bool Removed;
            }

            private sealed class ExpectedItemList
            {
                internal Item[] BeforeItems;
                internal Item[] Items;
                internal string[] States;
                internal bool[] CompareStates;
            }

            private sealed class AppliedTake
            {
                internal DungeonFloorChestPersonalScope Scope;
                internal Item Root;
                internal int Count;
                internal List<StackChange> Changes;
                internal readonly Dictionary<List<Item>, ExpectedItemList> ExpectedLists =
                    new Dictionary<List<Item>, ExpectedItemList>(ReferenceComparer<List<Item>>.Instance);
            }

            private readonly Dictionary<ReservationIdentity, AppliedTake> applied =
                new Dictionary<ReservationIdentity, AppliedTake>();

            public void RetireOutstanding() => applied.Clear();

            public bool CanApply(DungeonFloorChestTake take)
            {
                Item data = MainGame.me?.player?.data;
                Item item = Build(take, take.Count);
                if (data == null || item == null) return false;
                if (take.ToChest)
                {
                    if (!ScopeIsCurrent(take.PersonalScope) || !ReferenceEquals(data, take.PersonalScope.Root)) return false;
                    string personalState = ItemStateKey(item, ItemOwnershipContext.SteamIdCharacterState);
                    if (!ScopeIsCurrent(take.PersonalScope) ||
                        !ReferenceEquals(MainGame.me?.player?.data, data)) return false;
                    string campaignState = ItemStateKey(item, ItemOwnershipContext.CampaignWorldState);
                    if (!ScopeIsCurrent(take.PersonalScope) ||
                        !ReferenceEquals(MainGame.me?.player?.data, data)) return false;
                    int available = CountExactTree(data, personalState);
                    return ScopeIsCurrent(take.PersonalScope) &&
                        ReferenceEquals(MainGame.me?.player?.data, data) &&
                        !string.IsNullOrEmpty(personalState) &&
                        string.Equals(personalState, campaignState, StringComparison.Ordinal) &&
                        available >= take.Count;
                }
                return data.CanAddItem(item, true, true);
            }

            // Debit the exact local stack(s) before the same-machine holder credits the chest.
            public bool Apply(DungeonFloorChestTake take)
            {
                if (take == null || !take.ToChest || !CanApply(take)) return false;
                Item data = MainGame.me?.player?.data;
                if (data == null || !TryReservationIdentity(take, out ReservationIdentity key) ||
                    !IsCurrentDeposit(take, data) || applied.ContainsKey(key)) return false;
                string state = ItemStateKey(Build(take, take.Count), ItemOwnershipContext.SteamIdCharacterState);
                if (!IsCurrentDeposit(take, data)) return false;
                var changes = new List<StackChange>();
                int remaining = take.Count;
                var visited = new HashSet<Item>();
                if (!RemoveExactTree(take, data, data.inventory, state, ref remaining, changes, visited) ||
                    !RemoveExactTree(take, data, data.secondary_inventory, state, ref remaining, changes, visited) ||
                    remaining != 0 || !IsCurrentDeposit(take, data)) return false;

                var reservation = new AppliedTake
                {
                    Scope = take.PersonalScope,
                    Root = data,
                    Count = take.Count,
                    Changes = changes
                };
                for (int i = 0; i < changes.Count; i++)
                {
                    List<Item> items = changes[i].Items;
                    if (reservation.ExpectedLists.ContainsKey(items)) continue;
                    if (!TryCaptureExpectedList(take, data, items, changes,
                            out ExpectedItemList expected)) return false;
                    reservation.ExpectedLists.Add(items, expected);
                }

                if (!IsCurrentDeposit(take, data) ||
                    !ExpectedListsBeforeDebitCurrent(data, reservation)) return false;
                var appliedChanges = new List<StackChange>();
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (!IsCurrentDeposit(take, data) ||
                        !ContainsList(data, change.Items, 0, new HashSet<Item>()) ||
                        change.Index >= change.Items.Count ||
                        !ReferenceEquals(change.Items[change.Index], change.Item) ||
                        change.Item.value != change.BeforeValue)
                    {
                        RestorePartial(take, data, appliedChanges);
                        return false;
                    }
                    if (change.Removed) change.Items.RemoveAt(change.Index);
                    else change.Item.value = change.BeforeValue - change.Amount;
                    appliedChanges.Add(change);
                }
                if (!IsCurrentDeposit(take, data) ||
                    !ExpectedListsAfterDebitCurrent(data, reservation))
                {
                    RestorePartial(take, data, appliedChanges);
                    return false;
                }
                applied.Add(key, reservation);
                return true;
            }

            public bool Restore(DungeonFloorChestTake take, int count)
            {
                if (take == null || count <= 0 || count != take.Count ||
                    !TryReservationIdentity(take, out ReservationIdentity key) ||
                    !applied.TryGetValue(key, out AppliedTake reservation) ||
                    !ReferenceEquals(reservation.Scope, take.PersonalScope) || !ScopeIsCurrent(reservation.Scope)) return false;
                Item current = MainGame.me?.player?.data;
                if (!ReferenceEquals(current, reservation.Root) ||
                    !ExpectedListsCurrent(current, reservation) ||
                    !ScopeIsCurrent(reservation.Scope) ||
                    !ExpectedListsAfterDebitCurrent(current, reservation)) return false;

                // All snapshots are checked before the first write. Reinsert in ascending source order so every item
                // returns to its original index without shifting a later insertion.
                var ordered = new List<StackChange>(reservation.Changes);
                ordered.Sort((left, right) =>
                {
                    int listOrder = RuntimeHelpers.GetHashCode(left.Items).CompareTo(RuntimeHelpers.GetHashCode(right.Items));
                    return listOrder != 0 ? listOrder : left.Index.CompareTo(right.Index);
                });
                if (!ScopeIsCurrent(reservation.Scope) ||
                    !ReferenceEquals(MainGame.me?.player?.data, reservation.Root) ||
                    !ExpectedListsAfterDebitCurrent(reservation.Root, reservation)) return false;
                foreach (StackChange change in ordered)
                {
                    if (!ScopeIsCurrent(reservation.Scope) ||
                        !ReferenceEquals(MainGame.me?.player?.data, reservation.Root) ||
                        !ContainsList(reservation.Root, change.Items, 0, new HashSet<Item>())) return false;
                    if (change.Removed)
                    {
                        if (ContainsReference(change.Items, change.Item) || change.Index > change.Items.Count)
                            return false;
                        change.Items.Insert(change.Index, change.Item);
                    }
                    else
                    {
                        if (change.Index >= change.Items.Count ||
                            !ReferenceEquals(change.Items[change.Index], change.Item) ||
                            change.Item.value != change.BeforeValue - change.Amount) return false;
                        change.Item.value = change.BeforeValue;
                    }
                }
                applied.Remove(key);
                return true;
            }

            public void Complete(DungeonFloorChestTake take)
            {
                if (TryReservationIdentity(take, out ReservationIdentity key)) applied.Remove(key);
            }

            // Places the largest part of an accepted withdrawal that the bag has room for. The room check is the native
            // CanAddItem, searched by count because it is monotone in the count.
            public int PlaceWithdrawn(DungeonFloorChestTake take)
            {
                MainGame game = MainGame.me;
                WorldGameObject player = game?.player;
                Item data = player?.data;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (take == null || data == null || take.ToChest || take.Count <= 0 || transport == null ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null ||
                    take.Requester == 0UL || take.Requester != session.LocalActorSteamId ||
                    !transport.IsStateReceiverSessionBound(session)) return 0;
                List<Item> inventory = data.inventory;
                List<Item> secondaryInventory = data.secondary_inventory;
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new DungeonFloorChestPlacementRefusedException();
                Item candidate = Build(take, take.Count);
                if (candidate == null) return 0;
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new DungeonFloorChestPlacementRefusedException();
                string state = ItemStateKey(candidate, ItemOwnershipContext.CampaignWorldState);
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new DungeonFloorChestPlacementRefusedException();
                if (string.IsNullOrEmpty(state) ||
                    (RequiresSingleStackState(candidate) && HasDifferentStateForIdTree(data, candidate.id, state))) return 0;
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new DungeonFloorChestPlacementRefusedException();
                int low = 0;
                int high = take.Count;
                while (low < high)
                {
                    int middle = low + (high - low + 1) / 2;
                    Item probe = Build(take, middle);
                    if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                            transport, session))
                        throw new DungeonFloorChestPlacementRefusedException();
                    bool canAdd = probe != null && data.CanAddItem(probe, true, true);
                    if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                            transport, session))
                        throw new DungeonFloorChestPlacementRefusedException();
                    if (canAdd) low = middle;
                    else high = middle - 1;
                }
                if (low == 0) return 0;
                Item placed = Build(take, low);
                if (placed == null) return 0;
                int before = CountExactTree(data, state);
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new DungeonFloorChestPlacementRefusedException();
                data.AddItem(placed, true);
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new InvalidOperationException("The native withdrawal insertion changed its captured character or session.");
                int after = CountExactTree(data, state);
                if (!IsCurrentWithdrawalTarget(take, game, player, data, inventory, secondaryInventory,
                        transport, session))
                    throw new InvalidOperationException("The native withdrawal count changed its captured character or session.");
                return Math.Max(0, Math.Min(low, after - before));
            }

            private static bool IsCurrentWithdrawalTarget(DungeonFloorChestTake take, MainGame game,
                WorldGameObject player, Item data, List<Item> inventory, List<Item> secondaryInventory,
                SteamP2PManager transport, ActorOperationSessionBinding session)
            {
                if (take == null || game == null || player == null || data == null || transport == null || session == null ||
                    take.Requester != session.LocalActorSteamId ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.player, player) ||
                    !ReferenceEquals(player.data, data) || !ReferenceEquals(data.inventory, inventory) ||
                    !ReferenceEquals(data.secondary_inventory, secondaryInventory) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, session) || !transport.IsStateReceiverSessionBound(session))
                    return false;

                DungeonFloorChestPersonalScope scope = take.PersonalScope;
                if (scope != null &&
                    (!ReferenceEquals(scope.Session, session) || !ReferenceEquals(scope.Character, player) ||
                     !ReferenceEquals(scope.Root, data) || scope.IsCurrent == null || !scope.IsCurrent()))
                    return false;

                // Scope callbacks are reentrant. Recheck the captured target after they return, immediately before
                // the native capacity/debit boundary or the final AddItem call.
                return ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.player, player) &&
                    ReferenceEquals(player.data, data) && ReferenceEquals(data.inventory, inventory) &&
                    ReferenceEquals(data.secondary_inventory, secondaryInventory) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.TryGetStateReceiverSession(out currentSession) &&
                    ReferenceEquals(currentSession, session) && transport.IsStateReceiverSessionBound(session);
            }

            // Drops the part that did not fit at the requester's feet, as a normal ground drop, and announces it to the
            // other peers like any local drop. The items are never lost.
            public DungeonFloorChestDropOutcome DropOverflow(DungeonFloorChestTake take, int count)
            {
                MainGame game = MainGame.me;
                WorldGameObject player = game?.player;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (take == null || count <= 0 || player == null || transport == null ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null ||
                    take.Requester == 0UL || take.Requester != session.LocalActorSteamId ||
                    (take.PersonalScope != null &&
                     (!ReferenceEquals(take.PersonalScope.Session, session) || !take.PersonalScope.IsCurrent())) ||
                    !transport.IsStateReceiverSessionBound(session)) return DungeonFloorChestDropOutcome.Refused;
                Item item = Build(take, count);
                if (item == null || !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.player, player) ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, session) || !transport.IsStateReceiverSessionBound(session))
                    return DungeonFloorChestDropOutcome.Refused;
                DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
                bool admitted = ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(session.LocalActorSteamId, session.Epoch));
                if (!admitted) return DungeonFloorChestDropOutcome.Refused;
                if (!DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer dungeon))
                    return DungeonFloorChestDropOutcome.Refused;
                Transform worldRoot = game.world_root as Transform;
                bool hasPreset = dungeon != null && dungeon.cur_dungeon_preset != null;
                bool loaded = dungeon != null && dungeon.dungeon_is_loaded_now;
                bool loadedFloorMatchesRoot = DungeonFloorLiveSync.TryLoadedFloorLevel(out int level) &&
                    dungeon != null && hasPreset && level == dungeon.cur_dungeon_preset.dungeon_level;
                bool occupantOnLoadedFloor = loadedFloorMatchesRoot &&
                    ledger.IsOccupant(session.LocalActorSteamId, level);
                bool actorHasAnyFloorOccupancy = false;
                for (int knownLevel = DungeonFloorChestKey.MinLevel;
                     knownLevel <= DungeonFloorChestKey.MaxLevel; knownLevel++)
                {
                    if (!ledger.IsOccupant(session.LocalActorSteamId, knownLevel)) continue;
                    actorHasAnyFloorOccupancy = true;
                    break;
                }
                FloorChestOverflowParentRoute route = FloorDropWorldRoutePolicy.ResolveChestOverflowParent(
                    operationCurrent: IsCurrentOverflowActor(game, player, take, transport, session,
                        dungeon, worldRoot),
                    actorAdmitted: admitted,
                    dungeonRootAvailable: dungeon != null,
                    dungeonLoaded: loaded,
                    hasDungeonPreset: hasPreset,
                    loadedFloorMatchesRoot: loadedFloorMatchesRoot,
                    occupantOnLoadedFloor: occupantOnLoadedFloor,
                    actorHasAnyFloorOccupancy: actorHasAnyFloorOccupancy,
                    dungeonTransformAvailable: dungeon != null && dungeon.transform != null,
                    worldRootAvailable: worldRoot != null,
                    playerUnderWorldRoot: worldRoot != null && player.transform != null &&
                        player.transform.IsChildOf(worldRoot));
                Transform parent = route == FloorChestOverflowParentRoute.Dungeon
                    ? dungeon.transform
                    : route == FloorChestOverflowParentRoute.Surface ? worldRoot : null;
                if (parent == null || !IsCurrentOverflowActor(game, player, take, transport, session,
                        dungeon, worldRoot))
                    return DungeonFloorChestDropOutcome.Refused;
                Vector3 position = player.transform.position;
                if (!IsCurrentOverflowActor(game, player, take, transport, session, dungeon, worldRoot))
                    return DungeonFloorChestDropOutcome.Refused;
                DropResGameObject created;
                try
                {
                    created = DropResGameObject.Drop(
                        position,
                        item,
                        parent,
                        Direction.IgnoreDirection,
                        1f,
                        -1,
                        true,
                        true);
                }
                catch (Exception)
                {
                    return DungeonFloorChestDropOutcome.Interrupted;
                }
                if (created == null) return DungeonFloorChestDropOutcome.Interrupted;
                CombatSync.Instance?.NotifyLocalDropCreated(created);
                return DungeonFloorChestDropOutcome.Delivered;
            }

            private static bool IsCurrentOverflowActor(MainGame game, WorldGameObject player,
                DungeonFloorChestTake take, SteamP2PManager transport, ActorOperationSessionBinding session,
                TextureDrawer dungeon, Transform worldRoot)
            {
                TextureDrawer currentDungeon;
                if (take == null || game == null || player == null || transport == null || session == null ||
                    take.Requester != session.LocalActorSteamId ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.player, player) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, session) || !transport.IsStateReceiverSessionBound(session) ||
                    !DungeonFloorRootAccess.TryGetCurrentRoot(game, out currentDungeon) ||
                    !ReferenceEquals(currentDungeon, dungeon) || !ReferenceEquals(game.world_root, worldRoot))
                    return false;
                DungeonFloorChestPersonalScope scope = take.PersonalScope;
                if (scope != null &&
                    (!ReferenceEquals(scope.Session, session) || !ReferenceEquals(scope.Character, player) ||
                     !ReferenceEquals(scope.Root, player.data) || scope.IsCurrent == null || !scope.IsCurrent()))
                    return false;
                // The scope predicate can invoke callbacks. Recheck actor, session and roots after it returns.
                return ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.player, player) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.TryGetStateReceiverSession(out currentSession) &&
                    ReferenceEquals(currentSession, session) && transport.IsStateReceiverSessionBound(session) &&
                    DungeonFloorRootAccess.TryGetCurrentRoot(game, out currentDungeon) &&
                    ReferenceEquals(currentDungeon, dungeon) && ReferenceEquals(game.world_root, worldRoot) &&
                    (scope == null || ReferenceEquals(scope.Root, player.data));
            }

            private static Item Build(DungeonFloorChestTake take, int count)
            {
                Item item = InventorySync.DeserializeItem(take.ItemJson);
                if (item == null || item.IsEmpty() || string.IsNullOrEmpty(item.id) || count <= 0) return null;
                item.value = count;
                item.equipped_as = ItemDefinition.EquipmentType.None;
                return item;
            }

            private static bool TryReservationIdentity(DungeonFloorChestTake take, out ReservationIdentity identity)
            {
                identity = default;
                if (take == null || take.Requester == 0UL || take.OperationId == 0U || take.PersonalScope == null)
                    return false;
                identity = new ReservationIdentity(take.PersonalScope, take.Requester, take.OperationId);
                return true;
            }

            private static bool ScopeIsCurrent(DungeonFloorChestPersonalScope scope)
            {
                if (scope == null || scope.Session == null || scope.Character == null || scope.Root == null ||
                    scope.IsCurrent == null) return false;
                try
                {
                    return scope.IsCurrent() &&
                        ReferenceEquals(MainGame.me?.player, scope.Character) &&
                        ReferenceEquals(MainGame.me?.player?.data, scope.Root);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private static int CountExactTree(Item root, string state)
            {
                var visited = new HashSet<Item>();
                return CountExactTree(root?.inventory, state, 0, visited) +
                    CountExactTree(root?.secondary_inventory, state, 0, visited);
            }

            private static int CountExactTree(List<Item> items, string state, int depth, HashSet<Item> visited)
            {
                if (items == null || depth > 6) return 0;
                int total = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item == null || !visited.Add(item)) continue;
                    if (string.Equals(ItemStateKey(item, ItemOwnershipContext.SteamIdCharacterState), state,
                            StringComparison.Ordinal))
                        total = total >= int.MaxValue - Math.Max(0, item.value)
                            ? int.MaxValue : total + Math.Max(0, item.value);
                    int children = CountExactTree(item.inventory, state, depth + 1, visited);
                    total = total >= int.MaxValue - children ? int.MaxValue : total + children;
                    children = CountExactTree(item.secondary_inventory, state, depth + 1, visited);
                    total = total >= int.MaxValue - children ? int.MaxValue : total + children;
                }
                return total;
            }

            private static bool RemoveExactTree(DungeonFloorChestTake take, Item root, List<Item> items,
                string state, ref int remaining,
                List<StackChange> changes, HashSet<Item> visited)
            {
                if (!IsCurrentDeposit(take, root)) return false;
                if (items == null) return true;
                for (int i = items.Count - 1; i >= 0 && remaining > 0; i--)
                {
                    Item item = items[i];
                    if (item == null || !visited.Add(item)) continue;
                    string itemState = ItemStateKey(item, ItemOwnershipContext.SteamIdCharacterState);
                    if (!IsCurrentDeposit(take, root) ||
                        !ContainsList(root, items, 0, new HashSet<Item>()) ||
                        i >= items.Count || !ReferenceEquals(items[i], item)) return false;
                    if (string.Equals(itemState, state, StringComparison.Ordinal))
                    {
                        int beforeValue = item.value;
                        int amount = Math.Min(remaining, Math.Max(0, beforeValue));
                        if (amount <= 0) continue;
                        var change = new StackChange
                        {
                            Items = items,
                            Item = item,
                            Index = i,
                            BeforeValue = beforeValue,
                            Amount = amount,
                            Removed = amount == beforeValue
                        };
                        changes.Add(change);
                        remaining -= amount;
                    }
                    else if (!RemoveExactTree(take, root, item.inventory, state, ref remaining, changes, visited) ||
                        !RemoveExactTree(take, root, item.secondary_inventory, state, ref remaining, changes, visited))
                        return false;
                }
                return true;
            }

            private static bool TryCaptureExpectedList(
                DungeonFloorChestTake take,
                Item root,
                List<Item> items,
                List<StackChange> changes,
                out ExpectedItemList expected)
            {
                expected = null;
                if (items == null || changes == null ||
                    !IsCurrentDeposit(take, root) ||
                    !ContainsList(root, items, 0, new HashSet<Item>())) return false;
                var beforeItems = new Item[items.Count];
                for (int i = 0; i < items.Count; i++) beforeItems[i] = items[i];

                var afterItems = new List<Item>(beforeItems.Length);
                var states = new List<string>(beforeItems.Length);
                var compareStates = new List<bool>(beforeItems.Length);
                for (int i = 0; i < beforeItems.Length; i++)
                {
                    Item item = beforeItems[i];
                    StackChange change = ChangeFor(changes, items, i);
                    if (change != null && change.Removed) continue;

                    bool compareState = item == null ||
                        !HasChangedDescendant(item, changes, new HashSet<Item>());
                    Item snapshot = item;
                    if (change != null && compareState)
                    {
                        snapshot = item == null ? null : CloneExpectedStateItem(
                            take, root, item, ItemOwnershipContext.SteamIdCharacterState);
                        if (snapshot == null) return false;
                        snapshot.value = change.BeforeValue - change.Amount;
                    }
                    string state = !compareState || snapshot == null ? null : InventorySync.SerializeItem(
                        snapshot, ItemOwnershipContext.SteamIdCharacterState, () => true);
                    if (!IsCurrentDeposit(take, root) ||
                        !ContainsList(root, items, 0, new HashSet<Item>()) ||
                        !ReferenceListMatches(items, beforeItems) ||
                        !ReferenceEquals(items[i], item)) return false;
                    if (compareState && item != null && string.IsNullOrEmpty(state)) return false;
                    afterItems.Add(item);
                    states.Add(state);
                    compareStates.Add(compareState);
                }
                if (!IsCurrentDeposit(take, root) ||
                    !ContainsList(root, items, 0, new HashSet<Item>()) ||
                    !ReferenceListMatches(items, beforeItems)) return false;
                expected = new ExpectedItemList
                {
                    BeforeItems = beforeItems,
                    Items = afterItems.ToArray(),
                    States = states.ToArray(),
                    CompareStates = compareStates.ToArray()
                };
                return true;
            }

            private static Item CloneExpectedStateItem(
                DungeonFloorChestTake take,
                Item root,
                Item source,
                ItemOwnershipContext context)
            {
                if (source == null || !IsCurrentDeposit(take, root)) return null;
                // Item(Item) drops native fields. Round-trip the exact personal
                // state through the bounded codec so the expected after-state
                // retains parameters, nested items and other admitted metadata.
                string json = InventorySync.SerializeItem(source, context, () => true);
                if (string.IsNullOrEmpty(json) || !IsCurrentDeposit(take, root)) return null;
                if (!BoundedItemJson.TryDeserializeGuarded(
                        json, false, context, () => IsCurrentDeposit(take, root),
                        out Item snapshot, out string _)) return null;
                return IsCurrentDeposit(take, root) ? snapshot : null;
            }

            private static bool ExpectedListsCurrent(Item root, AppliedTake reservation)
            {
                if (root == null || reservation == null || !ScopeIsCurrent(reservation.Scope) ||
                    !ReferenceEquals(MainGame.me?.player?.data, root)) return false;
                foreach (KeyValuePair<List<Item>, ExpectedItemList> pair in reservation.ExpectedLists)
                {
                    ExpectedItemList expected = pair.Value;
                    if (expected == null || !ExpectedListReferencesCurrent(root, pair.Key, expected))
                        return false;
                    for (int i = 0; i < expected.Items.Length; i++)
                    {
                        Item item = expected.Items[i];
                        string current = !expected.CompareStates[i] || item == null ? null :
                            InventorySync.SerializeItem(
                                item, ItemOwnershipContext.SteamIdCharacterState, () => true);
                        if (!ScopeIsCurrent(reservation.Scope) ||
                            !ReferenceEquals(MainGame.me?.player?.data, root) ||
                            !ExpectedListReferencesCurrent(root, pair.Key, expected) ||
                            !ReferenceEquals(pair.Key[i], item) ||
                            (expected.CompareStates[i] &&
                             !string.Equals(current, expected.States[i], StringComparison.Ordinal))) return false;
                    }
                }
                return ScopeIsCurrent(reservation.Scope) &&
                    ReferenceEquals(MainGame.me?.player?.data, root) &&
                    ExpectedListsAfterDebitCurrent(root, reservation);
            }

            private static StackChange ChangeFor(List<StackChange> changes, List<Item> items, int index)
            {
                for (int i = 0; i < changes.Count; i++)
                    if (ReferenceEquals(changes[i].Items, items) && changes[i].Index == index)
                        return changes[i];
                return null;
            }

            private static bool HasChangedDescendant(
                Item item, List<StackChange> changes, HashSet<Item> visited)
            {
                if (item == null || changes == null || visited == null || !visited.Add(item)) return false;
                for (int i = 0; i < changes.Count; i++)
                {
                    StackChange change = changes[i];
                    if (ReferenceEquals(item.inventory, change.Items) ||
                        ReferenceEquals(item.secondary_inventory, change.Items)) return true;
                }
                if (HasChangedDescendant(item.inventory, changes, visited) ||
                    HasChangedDescendant(item.secondary_inventory, changes, visited)) return true;
                return false;
            }

            private static bool HasChangedDescendant(
                List<Item> items, List<StackChange> changes, HashSet<Item> visited)
            {
                if (items == null) return false;
                for (int i = 0; i < items.Count; i++)
                    if (HasChangedDescendant(items[i], changes, visited)) return true;
                return false;
            }

            private static bool ReferenceListMatches(List<Item> items, Item[] expected)
            {
                if (items == null || expected == null || items.Count != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (!ReferenceEquals(items[i], expected[i])) return false;
                return true;
            }

            private static bool ExpectedListReferencesCurrent(
                Item root, List<Item> list, ExpectedItemList expected) =>
                root != null && list != null && expected != null &&
                ContainsList(root, list, 0, new HashSet<Item>()) &&
                ReferenceListMatches(list, expected.Items);

            private static bool ExpectedListsBeforeDebitCurrent(Item root, AppliedTake reservation)
            {
                if (root == null || reservation == null) return false;
                foreach (KeyValuePair<List<Item>, ExpectedItemList> pair in reservation.ExpectedLists)
                {
                    ExpectedItemList expected = pair.Value;
                    if (expected == null ||
                        !ContainsList(root, pair.Key, 0, new HashSet<Item>()) ||
                        !ReferenceListMatches(pair.Key, expected.BeforeItems)) return false;
                    for (int i = 0; i < reservation.Changes.Count; i++)
                    {
                        StackChange change = reservation.Changes[i];
                        if (!ReferenceEquals(change.Items, pair.Key)) continue;
                        if (change.Index >= pair.Key.Count ||
                            !ReferenceEquals(pair.Key[change.Index], change.Item) ||
                            change.Item.value != change.BeforeValue) return false;
                    }
                }
                return true;
            }

            private static bool ExpectedListsAfterDebitCurrent(Item root, AppliedTake reservation)
            {
                if (root == null || reservation == null) return false;
                foreach (KeyValuePair<List<Item>, ExpectedItemList> pair in reservation.ExpectedLists)
                    if (!ExpectedListReferencesCurrent(root, pair.Key, pair.Value)) return false;
                foreach (StackChange change in reservation.Changes)
                {
                    if (change.Removed)
                    {
                        if (ContainsReference(change.Items, change.Item)) return false;
                    }
                    else if (IndexOfReference(change.Items, change.Item) < 0 ||
                        change.Item.value != change.BeforeValue - change.Amount) return false;
                }
                return true;
            }

            private static bool ContainsReference(List<Item> items, Item target)
            {
                if (items == null || target == null) return false;
                for (int i = 0; i < items.Count; i++)
                    if (ReferenceEquals(items[i], target)) return true;
                return false;
            }

            private static int IndexOfReference(List<Item> items, Item target)
            {
                if (items == null || target == null) return -1;
                for (int i = 0; i < items.Count; i++)
                    if (ReferenceEquals(items[i], target)) return i;
                return -1;
            }

            private static bool ContainsList(Item root, List<Item> target, int depth, HashSet<Item> visited)
            {
                if (root == null || depth > 6 || !visited.Add(root)) return false;
                if (ReferenceEquals(root.inventory, target) || ReferenceEquals(root.secondary_inventory, target)) return true;
                return ContainsList(root.inventory, target, depth + 1, visited) ||
                    ContainsList(root.secondary_inventory, target, depth + 1, visited);
            }

            private static bool ContainsList(List<Item> items, List<Item> target, int depth, HashSet<Item> visited)
            {
                if (items == null || depth > 6) return false;
                foreach (Item item in items)
                {
                    if (item == null || !visited.Add(item)) continue;
                    if (ReferenceEquals(item.inventory, target) || ReferenceEquals(item.secondary_inventory, target) ||
                        ContainsList(item.inventory, target, depth + 1, visited) ||
                        ContainsList(item.secondary_inventory, target, depth + 1, visited)) return true;
                }
                return false;
            }

            private static bool HasDifferentStateForIdTree(Item root, string itemId, string targetState)
            {
                var visited = new HashSet<Item>();
                return HasDifferentStateForIdTree(root?.inventory, itemId, targetState, 0, visited) ||
                    HasDifferentStateForIdTree(root?.secondary_inventory, itemId, targetState, 0, visited);
            }

            private static bool HasDifferentStateForIdTree(List<Item> items, string itemId, string targetState,
                int depth, HashSet<Item> visited)
            {
                if (items == null || depth > 6) return false;
                foreach (Item item in items)
                {
                    if (item == null || !visited.Add(item)) continue;
                    if (string.Equals(item.id, itemId, StringComparison.Ordinal) &&
                        !string.Equals(ItemStateKey(item, ItemOwnershipContext.CampaignWorldState), targetState,
                            StringComparison.Ordinal)) return true;
                    if (HasDifferentStateForIdTree(item.inventory, itemId, targetState, depth + 1, visited) ||
                        HasDifferentStateForIdTree(item.secondary_inventory, itemId, targetState, depth + 1, visited)) return true;
                }
                return false;
            }

            private static bool IsCurrentDeposit(DungeonFloorChestTake take, Item root) =>
                take != null && take.ToChest && take.Count > 0 && ScopeIsCurrent(take.PersonalScope) &&
                ReferenceEquals(root, take.PersonalScope.Root) && ReferenceEquals(MainGame.me?.player?.data, root) &&
                TryReservationIdentity(take, out ReservationIdentity _);

            private static void RestorePartial(DungeonFloorChestTake take, Item root, List<StackChange> changes)
            {
                if (!IsCurrentDeposit(take, root) || changes == null) return;
                for (int i = changes.Count - 1; i >= 0; i--)
                {
                    StackChange change = changes[i];
                    if (!IsCurrentDeposit(take, root) || change.Items == null ||
                        !ContainsList(root, change.Items, 0, new HashSet<Item>())) return;
                    if (change.Removed)
                    {
                        if (ContainsReference(change.Items, change.Item) ||
                            change.Index > change.Items.Count) return;
                        change.Items.Insert(change.Index, change.Item);
                    }
                    else
                    {
                        if (change.Index >= change.Items.Count ||
                            !ReferenceEquals(change.Items[change.Index], change.Item) ||
                            change.Item.value != change.BeforeValue - change.Amount) return;
                        change.Item.value = change.BeforeValue;
                    }
                }
            }
        }
    }
}
