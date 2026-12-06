using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Only the caller's catalogued consumable token is normalized. Ordinary
    // resources and permanent personal rewards never enter this operation.
    internal static class StoryTokenInventory
    {
        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) =>
                ReferenceEquals(value, null) ? 0 : RuntimeHelpers.GetHashCode(value);
        }

        private static readonly ReferenceComparer<Item> ItemComparer = new ReferenceComparer<Item>();
        private static readonly ReferenceComparer<List<Item>> ItemListComparer = new ReferenceComparer<List<Item>>();

        internal sealed class IdentitySet
        {
            internal readonly HashSet<Item> Items = new HashSet<Item>(ItemComparer);
            internal readonly HashSet<List<Item>> Lists = new HashSet<List<Item>>(ItemListComparer);
        }

        private sealed class StoryTokenEntry
        {
            internal Item Item;
            internal List<Item> Owner;
            internal List<Item> Inventory;
            internal List<Item> SecondaryInventory;
            internal Item[] InventoryItems;
            internal Item[] SecondaryItems;
            internal string Id;
            internal int Value;
            internal int Depth;
        }

        internal static bool TryReconcile(Item root, string tokenId, bool retainOne,
            Func<bool> isCurrent, Func<bool> canMutate,
            out bool changed, out bool hasToken)
        {
            changed = false;
            hasToken = false;
            bool MutationCurrent()
            {
                if (isCurrent == null) return false;
                try { return isCurrent(); }
                catch (Exception) { return false; }
            }

            bool CanMutate()
            {
                if (canMutate == null) return false;
                try { return canMutate(); }
                catch (Exception) { return false; }
            }

            if (root == null || string.IsNullOrEmpty(tokenId) || !MutationCurrent()) return false;

            // Most inventories do not contain the one story item being swept.
            // Walk those read-only without copying every list just to report
            // absence. The mutation proof is still required on both sides of
            // the walk because the caller may use absence to issue a grant.
            if (!TryScanForToken(root, tokenId, out bool containsToken)) return false;
            if (!containsToken)
            {
                if (!MutationCurrent() || !TryScanForToken(root, tokenId, out containsToken)) return false;
                if (!containsToken) return true;
                // The proof callback itself may synchronously change the Item
                // tree. If it introduced this token, fall through to the
                // fully captured mutation path instead of reporting stale
                // absence to the grant adapter.
            }

            var pending = new Stack<StoryTokenEntry>();
            var seen = new HashSet<Item>(ItemComparer);
            var entries = new List<StoryTokenEntry>();
            var tokens = new List<StoryTokenEntry>();
            if (!TryCaptureEntry(root, null, 0, out StoryTokenEntry rootEntry)) return false;
            pending.Push(rootEntry);
            while (pending.Count > 0)
            {
                StoryTokenEntry entry = pending.Pop();
                if (entry.Depth > 4 || !seen.Add(entry.Item) || seen.Count > 8192) return false;
                entries.Add(entry);
                bool token = entry.Owner != null && string.Equals(entry.Id, tokenId, StringComparison.Ordinal);
                foreach (List<Item> list in new[] { entry.Inventory, entry.SecondaryInventory })
                {
                    if (list == null) continue;
                    Item[] children = ReferenceEquals(list, entry.Inventory)
                        ? entry.InventoryItems : entry.SecondaryItems;
                    if (children.Length > 1024 || (token && children.Length != 0)) return false;
                    for (int i = children.Length - 1; i >= 0; i--)
                    {
                        Item child = children[i];
                        if (child != null)
                        {
                            if (!TryCaptureEntry(child, list, entry.Depth + 1, out StoryTokenEntry childEntry)) return false;
                            pending.Push(childEntry);
                        }
                    }
                }
                if (token) tokens.Add(entry);
            }

            // A proof callback can observe a replaced actor/session, and even a
            // same-thread callback can change the tree while the walk is in
            // progress. Pin every native Item, list, list member and relevant
            // field before honoring the proof or touching the inventory.
            if (!MutationCurrent() || !IsTreeCurrent(entries) || !CanMutate() ||
                !MutationCurrent() || !IsTreeCurrent(entries)) return false;

            // All ownership paths and exact list contents are validated before
            // mutating any list. A malformed/aliased/stale tree cannot cause
            // partial inventory destruction.
            foreach (StoryTokenEntry token in tokens)
            {
                if (retainOne && !hasToken && token.Value > 0)
                {
                    hasToken = true;
                    if (token.Value != 1)
                    {
                        token.Item.value = 1;
                        changed = true;
                    }
                }
                else
                {
                    token.Owner.Remove(token.Item);
                    changed = true;
                }
            }
            return true;
        }

        internal static bool ContainsToken(Item root, string tokenId)
        {
            return TryScanForToken(root, tokenId, out bool containsToken) && containsToken;
        }

        internal static bool TryCaptureIdentitySet(Item root, out IdentitySet identities)
        {
            identities = null;
            if (root == null) return false;
            var captured = new IdentitySet();
            var pending = new Stack<StoryTokenEntry>();
            var seen = new HashSet<Item>(ItemComparer);
            pending.Push(new StoryTokenEntry { Item = root });
            while (pending.Count > 0)
            {
                StoryTokenEntry entry = pending.Pop();
                if (entry.Item == null || entry.Depth > 4 || !seen.Add(entry.Item) || seen.Count > 8192 ||
                    !captured.Items.Add(entry.Item))
                    return false;

                List<Item> inventory = entry.Item.inventory;
                List<Item> secondary = entry.Item.secondary_inventory;
                if ((inventory?.Count ?? 0) > 1024 || (secondary?.Count ?? 0) > 1024 ||
                    (inventory != null && !captured.Lists.Add(inventory)) ||
                    (secondary != null && !captured.Lists.Add(secondary)))
                    return false;
                PushChildren(pending, inventory, entry.Depth + 1);
                PushChildren(pending, secondary, entry.Depth + 1);
            }
            identities = captured;
            return true;
        }

        internal static bool IsTreeDisjointFrom(Item root, IdentitySet protectedTree)
        {
            if (root == null || protectedTree == null) return false;
            try
            {
                var pending = new Stack<StoryTokenEntry>();
                var seen = new HashSet<Item>(ItemComparer);
                pending.Push(new StoryTokenEntry { Item = root });
                while (pending.Count > 0)
                {
                    StoryTokenEntry entry = pending.Pop();
                    if (entry.Item == null || entry.Depth > 4 || !seen.Add(entry.Item) || seen.Count > 8192 ||
                        protectedTree.Items.Contains(entry.Item))
                        return false;

                    List<Item> inventory = entry.Item.inventory;
                    List<Item> secondary = entry.Item.secondary_inventory;
                    if ((inventory?.Count ?? 0) > 1024 || (secondary?.Count ?? 0) > 1024 ||
                        (inventory != null && protectedTree.Lists.Contains(inventory)) ||
                        (secondary != null && protectedTree.Lists.Contains(secondary)))
                        return false;
                    PushChildren(pending, inventory, entry.Depth + 1);
                    PushChildren(pending, secondary, entry.Depth + 1);
                }
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        internal static bool IsIdentitySetCurrent(Item root, IdentitySet expected)
        {
            if (root == null || expected == null) return false;
            try
            {
                var pending = new Stack<StoryTokenEntry>();
                var seenItems = new HashSet<Item>(ItemComparer);
                var seenLists = new HashSet<List<Item>>(ItemListComparer);
                pending.Push(new StoryTokenEntry { Item = root });
                while (pending.Count > 0)
                {
                    StoryTokenEntry entry = pending.Pop();
                    Item item = entry.Item;
                    if (item == null || entry.Depth > 4 || !seenItems.Add(item) || seenItems.Count > 8192 ||
                        !expected.Items.Contains(item))
                        return false;

                    List<Item> inventory = item.inventory;
                    List<Item> secondary = item.secondary_inventory;
                    if ((inventory?.Count ?? 0) > 1024 || (secondary?.Count ?? 0) > 1024 ||
                        (inventory != null && (!expected.Lists.Contains(inventory) || !seenLists.Add(inventory))) ||
                        (secondary != null && (!expected.Lists.Contains(secondary) || !seenLists.Add(secondary))))
                        return false;
                    PushChildren(pending, inventory, entry.Depth + 1);
                    PushChildren(pending, secondary, entry.Depth + 1);
                }
                return seenItems.Count == expected.Items.Count && seenLists.Count == expected.Lists.Count;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryScanForToken(Item root, string tokenId, out bool containsToken)
        {
            containsToken = false;
            if (root == null || string.IsNullOrEmpty(tokenId)) return false;
            try
            {
                var pending = new Stack<StoryTokenEntry>();
                var seen = new HashSet<Item>(ItemComparer);
                pending.Push(new StoryTokenEntry { Item = root });
                while (pending.Count > 0)
                {
                    StoryTokenEntry entry = pending.Pop();
                    if (entry.Item == null || entry.Depth > 4 || !seen.Add(entry.Item) || seen.Count > 8192)
                        return false;
                    if (entry.Owner != null && string.Equals(entry.Item.id, tokenId, StringComparison.Ordinal))
                    {
                        containsToken = true;
                        return true;
                    }

                    List<Item> inventory = entry.Item.inventory;
                    List<Item> secondary = entry.Item.secondary_inventory;
                    if ((inventory?.Count ?? 0) > 1024 || (secondary?.Count ?? 0) > 1024)
                        return false;
                    PushChildren(pending, inventory, entry.Depth + 1);
                    PushChildren(pending, secondary, entry.Depth + 1);
                }
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        private static void PushChildren(Stack<StoryTokenEntry> pending, List<Item> list, int depth)
        {
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] != null) pending.Push(new StoryTokenEntry { Item = list[i], Owner = list, Depth = depth });
        }

        private static bool TryCaptureEntry(Item item, List<Item> owner, int depth, out StoryTokenEntry entry)
        {
            entry = null;
            if (item == null) return false;
            List<Item> inventory = item.inventory;
            List<Item> secondary = item.secondary_inventory;
            if ((inventory?.Count ?? 0) > 1024 || (secondary?.Count ?? 0) > 1024) return false;
            try
            {
                entry = new StoryTokenEntry
                {
                    Item = item,
                    Owner = owner,
                    Inventory = inventory,
                    SecondaryInventory = secondary,
                    InventoryItems = inventory?.ToArray(),
                    SecondaryItems = secondary?.ToArray(),
                    Id = item.id,
                    Value = item.value,
                    Depth = depth
                };
                return true;
            }
            catch (Exception)
            {
                entry = null;
                return false;
            }
        }

        private static bool IsTreeCurrent(List<StoryTokenEntry> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                StoryTokenEntry entry = entries[i];
                if (entry.Item == null ||
                    !ReferenceEquals(entry.Item.inventory, entry.Inventory) ||
                    !ReferenceEquals(entry.Item.secondary_inventory, entry.SecondaryInventory) ||
                    !string.Equals(entry.Item.id, entry.Id, StringComparison.Ordinal) ||
                    entry.Item.value != entry.Value ||
                    !IsListCurrent(entry.Inventory, entry.InventoryItems) ||
                    !IsListCurrent(entry.SecondaryInventory, entry.SecondaryItems))
                    return false;
            }
            return true;
        }

        private static bool IsListCurrent(List<Item> current, Item[] captured)
        {
            if (captured == null) return current == null;
            if (current == null || current.Count != captured.Length) return false;
            for (int i = 0; i < captured.Length; i++)
                if (!ReferenceEquals(current[i], captured[i])) return false;
            return true;
        }

    }
}
