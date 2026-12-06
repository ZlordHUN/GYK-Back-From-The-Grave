using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// One concrete item read back after a native inventory insertion. The stored
    /// item is the actual copy, split stack or merged stack; DestinationOwner is
    /// the exact Item inventory that now holds it (the outer owner or a nested
    /// bag). PriorCount is that stored stack's value before the insertion.
    /// </summary>
    internal readonly struct NativeProducerStoredOutput
    {
        internal NativeProducerStoredOutput(Item item, object destinationOwner, int priorCount)
        {
            Item = item;
            DestinationOwner = destinationOwner;
            PriorCount = priorCount;
        }

        internal Item Item { get; }
        internal object DestinationOwner { get; }
        internal int PriorCount { get; }
    }

    internal readonly struct NativeProducerInventorySnapshotEntry
    {
        internal NativeProducerInventorySnapshotEntry(Item item, object owner, int value)
        {
            Item = item;
            Owner = owner;
            Value = value;
        }

        internal Item Item { get; }
        internal object Owner { get; }
        internal int Value { get; }
    }

    internal sealed class NativeProducerInventorySnapshot
    {
        internal NativeProducerInventorySnapshot(NativeProducerInventorySnapshotEntry[] entries)
        {
            Entries = entries;
        }

        internal NativeProducerInventorySnapshotEntry[] Entries { get; }
    }

    /// <summary>
    /// One AddItem patch invocation's read-back attempt. Harmony may run both
    /// the postfix and finalizer after a successful call, or only the finalizer
    /// after an exception. The before snapshot is consumed by the first attempt
    /// so the same stored result cannot be attributed twice.
    /// </summary>
    internal sealed class NativeProducerInventoryReadBackAttempt
    {
        private readonly NativeProducerInventorySnapshot before;
        private bool attempted;

        internal NativeProducerInventoryReadBackAttempt(
            NativeProducerInventorySnapshot before)
        {
            this.before = before;
        }

        internal bool TryCollect(Item owner,
            out NativeProducerStoredOutput[] results)
        {
            results = null;
            if (attempted) return false;
            attempted = true;
            return NativeProducerInventoryReadBack.TryCollect(
                before, owner, out results);
        }
    }

    /// <summary>
    /// Bounded before/after read-back of one native Item.AddItem call. It records
    /// the actual stored stacks and their exact inventory owner instead of the
    /// Item argument. Cycles, null nodes or trees beyond the node/depth bound make
    /// the snapshot incomplete, and the caller then falls back to its existing
    /// input-argument record. This is observe-only and never mutates an Item.
    /// </summary>
    internal static class NativeProducerInventoryReadBack
    {
        internal const int MaxNodes = 1024;
        internal const int MaxDepth = 4;

        internal static bool TrySnapshot(Item owner,
            out NativeProducerInventorySnapshot snapshot)
        {
            snapshot = null;
            if (owner == null) return false;
            var entries = new List<NativeProducerInventorySnapshotEntry>();
            var visited = new HashSet<Item>(ItemReferenceComparer.Instance);
            if (!WalkOwner(owner, 0, entries, visited)) return false;
            snapshot = new NativeProducerInventorySnapshot(entries.ToArray());
            return true;
        }

        /// <summary>
        /// Reads back the owner tree after the insertion, compares it with the
        /// same-identity before snapshot, and returns only newly inserted items
        /// and stacks whose value grew. Entries inside a newly inserted container
        /// are not reported separately: the container's own digest already covers
        /// its nested content. Returns false when either bounded snapshot is
        /// unavailable; the caller must not treat that as an empty result.
        /// </summary>
        internal static bool TryCollect(NativeProducerInventorySnapshot before,
            Item owner, out NativeProducerStoredOutput[] results)
        {
            results = null;
            if (before == null || !TrySnapshot(owner, out var after)) return false;
            var prior = new Dictionary<Item, NativeProducerInventorySnapshotEntry>(
                ItemReferenceComparer.Instance);
            for (int i = 0; i < before.Entries.Length; i++)
                prior[before.Entries[i].Item] = before.Entries[i];

            var newItems = new HashSet<Item>(ItemReferenceComparer.Instance);
            for (int i = 0; i < after.Entries.Length; i++)
                if (!prior.ContainsKey(after.Entries[i].Item)) newItems.Add(after.Entries[i].Item);

            var collected = new List<NativeProducerStoredOutput>();
            var seen = new HashSet<Item>(ItemReferenceComparer.Instance);
            for (int i = 0; i < after.Entries.Length; i++)
            {
                NativeProducerInventorySnapshotEntry entry = after.Entries[i];
                if (!seen.Add(entry.Item)) continue;
                if (entry.Owner is Item ownerItem && newItems.Contains(ownerItem))
                    continue;
                if (prior.TryGetValue(entry.Item, out var previous))
                {
                    if (entry.Value > previous.Value)
                        collected.Add(new NativeProducerStoredOutput(
                            entry.Item, entry.Owner, previous.Value));
                }
                else if (entry.Value > 0)
                {
                    collected.Add(new NativeProducerStoredOutput(
                        entry.Item, entry.Owner, 0));
                }
            }
            results = collected.ToArray();
            return true;
        }

        private static bool WalkOwner(Item owner, int depth,
            List<NativeProducerInventorySnapshotEntry> entries, HashSet<Item> visited)
        {
            if (owner == null || depth > MaxDepth || !visited.Add(owner)) return false;
            if (!WalkChildren(owner.inventory, owner, depth, entries, visited)) return false;
            if (!WalkChildren(owner.secondary_inventory, owner, depth, entries, visited))
                return false;
            return true;
        }

        private static bool WalkChildren(List<Item> children, object owner, int depth,
            List<NativeProducerInventorySnapshotEntry> entries, HashSet<Item> visited)
        {
            if (children == null) return true;
            for (int i = 0; i < children.Count; i++)
            {
                Item child = children[i];
                if (child == null) continue;
                if (entries.Count >= MaxNodes) return false;
                entries.Add(new NativeProducerInventorySnapshotEntry(
                    child, owner, child.value));
                if (!WalkOwner(child, depth + 1, entries, visited)) return false;
            }
            return true;
        }

        private sealed class ItemReferenceComparer : IEqualityComparer<Item>
        {
            internal static readonly ItemReferenceComparer Instance =
                new ItemReferenceComparer();

            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);

            public int GetHashCode(Item item) => RuntimeHelpers.GetHashCode(item);
        }
    }
}
