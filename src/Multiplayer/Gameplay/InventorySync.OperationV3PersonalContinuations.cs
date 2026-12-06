using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class NestedPersonalCheckpointReferenceSnapshot
        {
            internal ActorOperationSessionBinding Session;
            internal CharacterHandleContinuation Actor;
            internal uint Revision;
            internal Item PlayerData;
            // Withdrawal receipts use a detached root and private one-item
            // sentinel list. Checkpoints use PlayerData's live roots.
            internal Item DetachedRoot;
            internal List<Item> PrimaryRootList;
            internal List<Item> SecondaryRootList;
            internal Item[] PrimaryRoots;
            internal Item[] SecondaryRoots;
            internal readonly Dictionary<Item, NestedPersonalCheckpointOccurrence>
                Occurrences = new Dictionary<Item, NestedPersonalCheckpointOccurrence>(
                    PersonalItemReferenceComparer.Instance);
            internal readonly Dictionary<List<Item>, Item[]> OrderedLists =
                new Dictionary<List<Item>, Item[]>(PersonalItemListReferenceComparer.Instance);
            internal readonly Dictionary<Item, NestedPersonalItemChildLists> ItemChildren =
                new Dictionary<Item, NestedPersonalItemChildLists>(
                    PersonalItemReferenceComparer.Instance);
        }

        private sealed class NestedPersonalCheckpointOccurrence
        {
            internal bool RootSecondary;
            internal ushort RootIndex;
            internal byte[] PathListKinds;
            internal ushort[] PathIndices;
            internal Item[] Items;
            internal List<Item>[] Lists;
        }

        private sealed class NestedPersonalItemChildLists
        {
            internal List<Item> Primary;
            internal List<Item> Secondary;
        }

        private sealed class PersonalItemListReferenceComparer : IEqualityComparer<List<Item>>
        {
            internal static readonly PersonalItemListReferenceComparer Instance =
                new PersonalItemListReferenceComparer();
            public bool Equals(List<Item> left, List<Item> right) =>
                ReferenceEquals(left, right);
            public int GetHashCode(List<Item> value) =>
                RuntimeHelpers.GetHashCode(value);
        }

        // A checkpoint's exact payload array is also its ACK promotion token.
        // Keeping the bounded occurrence graph keyed by that array means an ACK
        // can promote the exact graph without borrowing a later actor, session,
        // parent, or checkpoint's identity state.
        private readonly ConditionalWeakTable<byte[], NestedPersonalCheckpointReferenceSnapshot>
            personalCheckpointReferenceSnapshots =
                new ConditionalWeakTable<byte[], NestedPersonalCheckpointReferenceSnapshot>();

        // An authenticated withdrawal receipt is its own immutable witness
        // key. A later byte-identical descendant cannot borrow this graph.
        private readonly ConditionalWeakTable<LocalNestedWithdrawalReceipt,
            NestedPersonalCheckpointReferenceSnapshot>
            localNestedWithdrawalReceiptReferenceSnapshots =
                new ConditionalWeakTable<LocalNestedWithdrawalReceipt,
                    NestedPersonalCheckpointReferenceSnapshot>();

        private bool TryCaptureNestedPersonalCheckpointReferenceSnapshot(
            uint revision,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation actor,
            Item playerData,
            List<Item> primaryRoots,
            List<Item> secondaryRoots,
            Func<bool> isCurrent,
            out NestedPersonalCheckpointReferenceSnapshot snapshot)
        {
            snapshot = null;
            if (revision == 0U || session == null || actor == null ||
                playerData == null || primaryRoots == null ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(playerData.inventory, primaryRoots) ||
                !ReferenceEquals(playerData.secondary_inventory, secondaryRoots))
                return false;

            var captured = new NestedPersonalCheckpointReferenceSnapshot
            {
                Session = session,
                Actor = actor,
                Revision = revision,
                PlayerData = playerData,
                PrimaryRootList = primaryRoots,
                SecondaryRootList = secondaryRoots,
                PrimaryRoots = CopyPersonalCheckpointRootReferences(primaryRoots),
                SecondaryRoots = CopyPersonalCheckpointRootReferences(secondaryRoots)
            };
            var visited = new HashSet<Item>(PersonalItemReferenceComparer.Instance);
            if (!CaptureNestedCheckpointRootList(
                    captured, primaryRoots, secondary: false, visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(playerData.inventory, primaryRoots) ||
                !CaptureNestedCheckpointRootList(
                    captured, secondaryRoots, secondary: true, visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(playerData.secondary_inventory, secondaryRoots) ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    captured.PrimaryRoots, primaryRoots) ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    captured.SecondaryRoots, secondaryRoots))
                return false;

            // The scope callback can itself run native lookups. Check it first,
            // then make the reference-graph scan terminal and callback-free.
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalReferenceSnapshotGraphCurrent(captured))
                return false;
            snapshot = captured;
            return true;
        }

        private static bool CaptureNestedCheckpointRootList(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            List<Item> roots,
            bool secondary,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (snapshot == null || (roots == null && !secondary) ||
                (roots != null && roots.Count >
                    (secondary ? MaxPersonalSecondaryItems : MaxPersonalPrimaryItems)) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !TryCaptureNestedCheckpointOrderedList(snapshot, roots, isCurrent))
                return false;
            if (roots == null)
                return true;

            for (int i = 0; i < roots.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                Item root = roots[i];
                if (root == null)
                {
                    if (!secondary)
                        return false;
                    continue;
                }
                if (snapshot.Occurrences.Count >= MaxPersonalItemTreeNodes ||
                    i > InventoryOperationV3Codec.MaxNestedChestDepositPathIndex ||
                    !visited.Add(root))
                    return false;

                var pathKinds = new List<byte>();
                var pathIndices = new List<ushort>();
                var pathItems = new List<Item> { root };
                var pathLists = new List<List<Item>> { roots };
                if (!RecordNestedCheckpointOccurrence(
                        snapshot, root, secondary, (ushort)i,
                        pathKinds, pathIndices, pathItems, pathLists) ||
                    !CaptureNestedCheckpointChildren(
                        snapshot, root, secondary, (ushort)i, 0,
                        pathKinds, pathIndices, pathItems, pathLists,
                        visited, isCurrent) ||
                    !IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(roots[i], root))
                    return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool CaptureNestedCheckpointChildren(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            Item parent,
            bool rootSecondary,
            ushort rootIndex,
            int depth,
            List<byte> pathKinds,
            List<ushort> pathIndices,
            List<Item> pathItems,
            List<List<Item>> pathLists,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (parent == null || depth > MaxPersonalItemTreeDepth ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            List<Item> primary = parent.inventory;
            List<Item> secondary = parent.secondary_inventory;
            if (snapshot.ItemChildren.ContainsKey(parent))
                return false;
            snapshot.ItemChildren.Add(parent, new NestedPersonalItemChildLists
            {
                Primary = primary,
                Secondary = secondary
            });
            if (!CaptureNestedCheckpointChildList(
                    snapshot, parent, primary, secondary: false, rootSecondary,
                    rootIndex, depth, pathKinds, pathIndices, pathItems, pathLists,
                    visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(parent.inventory, primary))
                return false;

            if (!CaptureNestedCheckpointChildList(
                    snapshot, parent, secondary, secondary: true, rootSecondary,
                    rootIndex, depth, pathKinds, pathIndices, pathItems, pathLists,
                    visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(parent.secondary_inventory, secondary) ||
                !ReferenceEquals(parent.inventory, primary))
                return false;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool CaptureNestedCheckpointChildList(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            Item parent,
            List<Item> children,
            bool secondary,
            bool rootSecondary,
            ushort rootIndex,
            int depth,
            List<byte> pathKinds,
            List<ushort> pathIndices,
            List<Item> pathItems,
            List<List<Item>> pathLists,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (children == null)
                return true;
            if (children.Count > MaxPersonalPrimaryItems ||
                !TryCaptureNestedCheckpointOrderedList(snapshot, children, isCurrent))
                return false;

            for (int i = 0; i < children.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (!ReferenceEquals(
                        secondary ? parent.secondary_inventory : parent.inventory,
                        children) || i >= children.Count)
                    return false;
                Item child = children[i];
                if (child == null)
                    continue;
                if (snapshot.Occurrences.Count >= MaxPersonalItemTreeNodes ||
                    i > InventoryOperationV3Codec.MaxNestedChestDepositPathIndex ||
                    !visited.Add(child))
                    return false;

                pathKinds.Add(secondary ? (byte)1 : (byte)0);
                pathIndices.Add((ushort)i);
                pathItems.Add(child);
                pathLists.Add(children);
                bool captured = RecordNestedCheckpointOccurrence(
                        snapshot, child, rootSecondary, rootIndex,
                        pathKinds, pathIndices, pathItems, pathLists) &&
                    CaptureNestedCheckpointChildren(
                        snapshot, child, rootSecondary, rootIndex, depth + 1,
                        pathKinds, pathIndices, pathItems, pathLists,
                        visited, isCurrent);
                pathLists.RemoveAt(pathLists.Count - 1);
                pathItems.RemoveAt(pathItems.Count - 1);
                pathIndices.RemoveAt(pathIndices.Count - 1);
                pathKinds.RemoveAt(pathKinds.Count - 1);
                if (!captured || !IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(
                        secondary ? parent.secondary_inventory : parent.inventory,
                        children) ||
                    !ReferenceEquals(children[i], child))
                    return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool RecordNestedCheckpointOccurrence(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            Item item,
            bool rootSecondary,
            ushort rootIndex,
            List<byte> pathKinds,
            List<ushort> pathIndices,
            List<Item> pathItems,
            List<List<Item>> pathLists)
        {
            if (snapshot == null || item == null || pathKinds == null ||
                pathIndices == null || pathItems == null || pathLists == null ||
                pathItems.Count != pathKinds.Count + 1 ||
                pathItems.Count != pathIndices.Count + 1 ||
                pathLists.Count != pathItems.Count ||
                snapshot.Occurrences.ContainsKey(item))
                return false;
            snapshot.Occurrences.Add(item, new NestedPersonalCheckpointOccurrence
            {
                RootSecondary = rootSecondary,
                RootIndex = rootIndex,
                PathListKinds = pathKinds.ToArray(),
                PathIndices = pathIndices.ToArray(),
                Items = pathItems.ToArray(),
                Lists = pathLists.ToArray()
            });
            return true;
        }

        private static bool TryCaptureNestedCheckpointOrderedList(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            List<Item> items,
            Func<bool> isCurrent)
        {
            if (items == null)
                return true;
            if (snapshot.OrderedLists.TryGetValue(items, out Item[] existing))
                return IsPersonalCheckpointRootReferenceListCurrent(existing, items);
            Item[] copy = CopyPersonalCheckpointRootReferences(items);
            if (!IsPersonalCheckpointRootReferenceListCurrent(copy, items) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            snapshot.OrderedLists.Add(items, copy);
            return true;
        }

        private static bool IsNestedPersonalReferenceSnapshotGraphCurrent(
            NestedPersonalCheckpointReferenceSnapshot snapshot)
        {
            if (snapshot == null)
                return false;

            if (snapshot.DetachedRoot != null)
            {
                if (snapshot.PlayerData != null ||
                    snapshot.PrimaryRootList == null ||
                    snapshot.PrimaryRoots == null ||
                    snapshot.PrimaryRoots.Length != 1 ||
                    !ReferenceEquals(snapshot.PrimaryRoots[0], snapshot.DetachedRoot) ||
                    snapshot.PrimaryRootList.Count != 1 ||
                    !ReferenceEquals(snapshot.PrimaryRootList[0], snapshot.DetachedRoot))
                    return false;
            }
            else if (snapshot.PlayerData == null ||
                !ReferenceEquals(snapshot.PlayerData.inventory, snapshot.PrimaryRootList) ||
                !ReferenceEquals(snapshot.PlayerData.secondary_inventory, snapshot.SecondaryRootList) ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    snapshot.PrimaryRoots, snapshot.PrimaryRootList) ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    snapshot.SecondaryRoots, snapshot.SecondaryRootList))
                return false;

            foreach (KeyValuePair<List<Item>, Item[]> entry in snapshot.OrderedLists)
                if (entry.Key == null ||
                    !IsPersonalCheckpointRootReferenceListCurrent(entry.Value, entry.Key))
                    return false;

            foreach (KeyValuePair<Item, NestedPersonalItemChildLists> entry in
                     snapshot.ItemChildren)
            {
                Item item = entry.Key;
                NestedPersonalItemChildLists children = entry.Value;
                if (item == null || children == null ||
                    !ReferenceEquals(item.inventory, children.Primary) ||
                    !ReferenceEquals(item.secondary_inventory, children.Secondary) ||
                    (children.Primary != null &&
                     !snapshot.OrderedLists.ContainsKey(children.Primary)) ||
                    (children.Secondary != null &&
                     !snapshot.OrderedLists.ContainsKey(children.Secondary)))
                    return false;
            }
            return true;
        }

        private static bool IsNestedPersonalOccurrenceReferenceCurrent(
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            NestedPersonalCheckpointOccurrence occurrence)
        {
            if (snapshot == null || occurrence == null ||
                occurrence.Items == null || occurrence.Items.Length == 0 ||
                occurrence.Lists == null ||
                occurrence.Lists.Length != occurrence.Items.Length ||
                occurrence.PathIndices == null ||
                occurrence.PathListKinds == null ||
                occurrence.PathIndices.Length != occurrence.Items.Length - 1 ||
                occurrence.PathListKinds.Length != occurrence.PathIndices.Length)
                return false;

            if (snapshot.DetachedRoot != null)
            {
                if (snapshot.PrimaryRootList == null ||
                    snapshot.PrimaryRootList.Count != 1 ||
                    !ReferenceEquals(snapshot.PrimaryRootList[0], snapshot.DetachedRoot) ||
                    occurrence.RootSecondary || occurrence.RootIndex != 0U ||
                    !ReferenceEquals(occurrence.Items[0], snapshot.DetachedRoot) ||
                    !ReferenceEquals(occurrence.Lists[0], snapshot.PrimaryRootList))
                    return false;
            }
            else
            {
                Item root = occurrence.Items[0];
                List<Item> rootList = occurrence.RootSecondary
                    ? snapshot.PlayerData?.secondary_inventory
                    : snapshot.PlayerData?.inventory;
                if (snapshot.PlayerData == null || rootList == null ||
                    !ReferenceEquals(rootList,
                        occurrence.RootSecondary
                            ? snapshot.SecondaryRootList : snapshot.PrimaryRootList) ||
                    occurrence.RootIndex >= rootList.Count ||
                    !ReferenceEquals(rootList[occurrence.RootIndex], root) ||
                    !ReferenceEquals(occurrence.Lists[0], rootList))
                    return false;
            }

            for (int i = 1; i < occurrence.Items.Length; i++)
            {
                Item parent = occurrence.Items[i - 1];
                Item child = occurrence.Items[i];
                List<Item> list = occurrence.Lists[i];
                int index = occurrence.PathIndices[i - 1];
                bool secondary = occurrence.PathListKinds[i - 1] != 0;
                if (parent == null || child == null || list == null ||
                    index < 0 || index >= list.Count ||
                    !ReferenceEquals(
                        secondary ? parent.secondary_inventory : parent.inventory,
                        list) ||
                    !ReferenceEquals(list[index], child) ||
                    !snapshot.OrderedLists.TryGetValue(list, out Item[] expectedOrder) ||
                    !IsPersonalCheckpointRootReferenceListCurrent(expectedOrder, list))
                    return false;
            }

            int targetDepth = occurrence.Items.Length - 1;
            foreach (NestedPersonalCheckpointOccurrence descendant in
                     snapshot.Occurrences.Values)
            {
                if (descendant?.Items == null ||
                    descendant.Items.Length < occurrence.Items.Length)
                    continue;
                bool insideTarget = true;
                for (int i = 0; i < occurrence.Items.Length; i++)
                    if (!ReferenceEquals(occurrence.Items[i], descendant.Items[i]))
                    {
                        insideTarget = false;
                        break;
                    }
                if (!insideTarget)
                    continue;

                for (int i = targetDepth; i < descendant.Items.Length; i++)
                {
                    Item item = descendant.Items[i];
                    if (!snapshot.ItemChildren.TryGetValue(
                            item, out NestedPersonalItemChildLists children) ||
                        children == null ||
                        !ReferenceEquals(item.inventory, children.Primary) ||
                        !ReferenceEquals(item.secondary_inventory, children.Secondary) ||
                        (children.Primary != null &&
                         (!snapshot.OrderedLists.TryGetValue(
                              children.Primary, out Item[] primaryOrder) ||
                          !IsPersonalCheckpointRootReferenceListCurrent(
                              primaryOrder, children.Primary))) ||
                        (children.Secondary != null &&
                         (!snapshot.OrderedLists.TryGetValue(
                              children.Secondary, out Item[] secondaryOrder) ||
                          !IsPersonalCheckpointRootReferenceListCurrent(
                              secondaryOrder, children.Secondary))))
                        return false;

                    if (i == targetDepth)
                        continue;
                    List<Item> list = descendant.Lists[i];
                    int index = descendant.PathIndices[i - 1];
                    if (list == null || index < 0 || index >= list.Count ||
                        !ReferenceEquals(list[index], item) ||
                        !snapshot.OrderedLists.TryGetValue(
                            list, out Item[] expectedOrder) ||
                        !IsPersonalCheckpointRootReferenceListCurrent(
                            expectedOrder, list))
                        return false;
                }
            }
            return true;
        }

        private bool TryCaptureLocalNestedWithdrawalReceiptOccurrenceSnapshot(
            LocalNestedWithdrawalReceipt receipt,
            Func<bool> isCurrent,
            out NestedPersonalCheckpointReferenceSnapshot snapshot)
        {
            snapshot = null;
            if (receipt == null || receipt.OperationId == 0U || receipt.Actor == null ||
                receipt.Session?.Role != ActorOperationSessionRole.Client ||
                receipt.Root == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            // This private list gives the common bounded graph walker a stable
            // root slot without treating the withdrawn Item as player inventory.
            var roots = new List<Item> { receipt.Root };
            var captured = new NestedPersonalCheckpointReferenceSnapshot
            {
                Session = receipt.Session,
                Actor = receipt.Actor,
                Revision = receipt.OperationId,
                DetachedRoot = receipt.Root,
                PrimaryRootList = roots,
                PrimaryRoots = new[] { receipt.Root },
                SecondaryRoots = Array.Empty<Item>()
            };
            var visited = new HashSet<Item>(PersonalItemReferenceComparer.Instance);
            if (!CaptureNestedCheckpointRootList(
                    captured, roots, secondary: false, visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalReferenceSnapshotGraphCurrent(captured))
                return false;

            snapshot = captured;
            return true;
        }

        private bool TryGetCurrentNestedWithdrawalReceiptOccurrence(
            LocalNestedWithdrawalReceipt receipt,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation actor,
            Item selectedItem,
            Func<bool> isCurrent,
            out NestedPersonalCheckpointReferenceSnapshot snapshot,
            out NestedPersonalCheckpointOccurrence occurrence)
        {
            snapshot = null;
            occurrence = null;
            if (receipt == null || receipt.OperationId == 0U || selectedItem == null ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !localNestedWithdrawalReceiptReferenceSnapshots.TryGetValue(
                    receipt, out NestedPersonalCheckpointReferenceSnapshot captured) ||
                captured == null || captured.Revision != receipt.OperationId ||
                !ReferenceEquals(captured.Session, session) ||
                !SameCharacterContinuation(captured.Actor, actor) ||
                !ReferenceEquals(captured.DetachedRoot, receipt.Root) ||
                !captured.Occurrences.TryGetValue(selectedItem, out occurrence) ||
                occurrence == null || occurrence.Items == null ||
                occurrence.Items.Length == 0 ||
                !ReferenceEquals(occurrence.Items[0], receipt.Root) ||
                !ReferenceEquals(occurrence.Items[occurrence.Items.Length - 1], selectedItem) ||
                occurrence.RootSecondary || occurrence.RootIndex != 0U ||
                !IsNestedPersonalOccurrenceReferenceCurrent(captured, occurrence))
                return false;

            for (int i = 0; i < occurrence.Items.Length; i++)
            {
                List<Item> list = occurrence.Lists[i];
                Item expected = occurrence.Items[i];
                int index = i == 0 ? 0 : occurrence.PathIndices[i - 1];
                if (list == null || index < 0 || index >= list.Count ||
                    !ReferenceEquals(list[index], expected))
                    return false;
                if (i == 0)
                {
                    if (!ReferenceEquals(list, captured.PrimaryRootList))
                        return false;
                    continue;
                }

                Item parent = occurrence.Items[i - 1];
                bool secondary = occurrence.PathListKinds[i - 1] != 0;
                if (!ReferenceEquals(
                        secondary ? parent.secondary_inventory : parent.inventory,
                        list) ||
                    !captured.OrderedLists.TryGetValue(list, out Item[] expectedOrder) ||
                    !IsPersonalCheckpointRootReferenceListCurrent(expectedOrder, list))
                    return false;
            }

            // Finish with a callback-free scan of the exact authenticated
            // receipt occurrence and its captured parent lists.
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalOccurrenceReferenceCurrent(captured, occurrence))
                return false;
            snapshot = captured;
            return true;
        }

        private bool TryGetCurrentNestedCheckpointOccurrence(
            byte[] payload,
            uint revision,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation actor,
            Item playerData,
            CharacterItemPath path,
            Item selectedItem,
            Func<bool> isCurrent,
            out NestedPersonalCheckpointReferenceSnapshot snapshot,
            out NestedPersonalCheckpointOccurrence occurrence)
        {
            snapshot = null;
            occurrence = null;
            if (payload == null || revision == 0U || session == null || actor == null ||
                playerData == null || path?.Segments == null || selectedItem == null ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !personalCheckpointReferenceSnapshots.TryGetValue(
                    payload, out NestedPersonalCheckpointReferenceSnapshot captured) ||
                captured == null || captured.Revision != revision ||
                !ReferenceEquals(captured.Session, session) ||
                !SameCharacterContinuation(captured.Actor, actor) ||
                !ReferenceEquals(captured.PlayerData, playerData) ||
                !captured.Occurrences.TryGetValue(selectedItem, out occurrence) ||
                occurrence == null ||
                occurrence.Items == null || occurrence.Items.Length == 0 ||
                !ReferenceEquals(occurrence.Items[occurrence.Items.Length - 1], selectedItem) ||
                path.Segments.Length != occurrence.PathIndices.Length + 1 ||
                !ReferenceEquals(playerData.inventory, captured.PrimaryRootList) ||
                !ReferenceEquals(playerData.secondary_inventory, captured.SecondaryRootList))
                return false;

            CharacterItemPathSegment root = path.Segments[0];
            if (root.Secondary != occurrence.RootSecondary || root.Index < 0 ||
                root.Index != occurrence.RootIndex)
                return false;
            for (int i = 0; i < occurrence.PathIndices.Length; i++)
            {
                CharacterItemPathSegment edge = path.Segments[i + 1];
                if (edge.Secondary != (occurrence.PathListKinds[i] != 0) ||
                    edge.Index != occurrence.PathIndices[i])
                    return false;
            }

            if (!TryResolveCharacterItemPath(
                    playerData, path, isCurrent, out Item resolved) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(resolved, selectedItem))
                return false;

            for (int i = 0; i < occurrence.Items.Length; i++)
            {
                List<Item> list = occurrence.Lists[i];
                Item expected = occurrence.Items[i];
                int index = i == 0 ? occurrence.RootIndex : occurrence.PathIndices[i - 1];
                if (list == null)
                    return false;

                if (i == 0)
                {
                    List<Item> currentRootList = root.Secondary
                        ? playerData.secondary_inventory
                        : playerData.inventory;
                    if (!ReferenceEquals(list, currentRootList) ||
                        root.Index >= currentRootList.Count ||
                        !ReferenceEquals(currentRootList[root.Index], expected))
                        return false;
                    continue;
                }

                if (index < 0 || index >= list.Count ||
                    !ReferenceEquals(list[index], expected) ||
                    !captured.OrderedLists.TryGetValue(list, out Item[] expectedOrder) ||
                    !IsPersonalCheckpointRootReferenceListCurrent(expectedOrder, list))
                    return false;

                if (i > 0)
                {
                    Item parent = occurrence.Items[i - 1];
                    bool secondary = occurrence.PathListKinds[i - 1] != 0;
                    if (!ReferenceEquals(
                            secondary ? parent.secondary_inventory : parent.inventory,
                            list))
                        return false;
                }
            }

            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalOccurrenceReferenceCurrent(captured, occurrence))
                return false;
            snapshot = captured;
            return true;
        }

        private static Item[] CopyPersonalCheckpointRootReferences(
            IList<Item> items)
        {
            if (items == null || items.Count == 0)
                return Array.Empty<Item>();
            var copy = new Item[items.Count];
            for (int i = 0; i < items.Count; i++)
                copy[i] = items[i];
            return copy;
        }

        private static bool IsPersonalCheckpointRootReferenceListCurrent(
            Item[] expected,
            IList<Item> current)
        {
            if (expected == null)
                return false;
            int count = current?.Count ?? 0;
            if (expected.Length != count)
                return false;
            for (int i = 0; i < expected.Length; i++)
                if (!ReferenceEquals(expected[i], current[i]))
                    return false;
            return true;
        }

        private static bool MatchesPersonalInventoryCheckpoint(
            RemotePersonalInventoryCheckpoint checkpoint,
            string inventoryJson,
            List<string> secondaryJson,
            List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness> bagAcquisitions)
        {
            if (checkpoint == null ||
                !string.Equals(
                    checkpoint.InventoryJson,
                    inventoryJson,
                    StringComparison.Ordinal) ||
                checkpoint.SecondaryJson == null || secondaryJson == null ||
                checkpoint.SecondaryJson.Count != secondaryJson.Count ||
                checkpoint.BagAcquisitions == null || bagAcquisitions == null ||
                checkpoint.BagAcquisitions.Count != bagAcquisitions.Count)
                return false;

            for (int i = 0; i < secondaryJson.Count; i++)
                if (!string.Equals(
                        checkpoint.SecondaryJson[i],
                        secondaryJson[i],
                        StringComparison.Ordinal))
                    return false;
            for (int i = 0; i < bagAcquisitions.Count; i++)
            {
                InventoryOperationV3Codec.PersonalBagAcquisitionWitness left =
                    checkpoint.BagAcquisitions[i];
                InventoryOperationV3Codec.PersonalBagAcquisitionWitness right =
                    bagAcquisitions[i];
                if (left == null || right == null ||
                    !string.Equals(left.DropId, right.DropId, StringComparison.Ordinal) ||
                    left.RootSecondary != right.RootSecondary ||
                    left.RootIndex != right.RootIndex ||
                    !string.Equals(left.ItemJson, right.ItemJson, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>
            ClonePersonalBagAcquisitionWitnesses(
                List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness> witnesses)
        {
            var result = new List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>();
            if (witnesses == null) return result;
            foreach (InventoryOperationV3Codec.PersonalBagAcquisitionWitness witness in witnesses)
                if (witness != null)
                    result.Add(new InventoryOperationV3Codec.PersonalBagAcquisitionWitness
                    {
                        DropId = witness.DropId,
                        RootSecondary = witness.RootSecondary,
                        RootIndex = witness.RootIndex,
                        ItemJson = witness.ItemJson
                    });
            return result;
        }

        private bool HasUnsettledNestedPersonalChestMove(
            LocalOperationAuthority authority,
            OperationV3Lease lease)
        {
            ActorOperationSessionBinding session = authority?.Session ?? lease?.Session;
            CharacterHandleContinuation actor =
                authority?.LocalContinuation ?? lease?.LocalContinuation;
            if (session?.Role != ActorOperationSessionRole.Client ||
                actor == null || pendingChestMoves.Count == 0)
                return false;

            foreach (ChestMoveCapture pending in pendingChestMoves.Values)
            {
                if (pending == null || !pending.NestedItemMove ||
                    !pending.NestedPersonalDeltaApplied ||
                    !ReferenceEquals(
                        pending.CaptureResetIncarnation,
                        chestMoveCaptureResetIncarnation) ||
                    !ReferenceEquals(pending.LocalAuthority?.Session, session) ||
                    !SameCharacterContinuation(
                        pending.LocalAuthority?.LocalContinuation, actor))
                    continue;

                // An accepted verdict commits the optimistic delta. A rejected
                // move commits only after its exact personal rollback finishes.
                // Until then, a checkpoint of the optimistic image could make
                // a host rejection look like permission to retain a withdrawal.
                if (pending.VerdictReceived && pending.VerdictAccepted ||
                    pending.ResultRollbackApplied)
                    continue;
                return true;
            }
            return false;
        }

        private static int CountPersonalInventoryItem(Item inventory, string itemId)
        {
            if (inventory == null)
                return 0;
            return SaturatingAddItemCounts(
                CountItemsRecursive(inventory.inventory, itemId, 0),
                CountItemsRecursive(inventory.secondary_inventory, itemId, 0));
        }

        private static int CountItemRecursive(
            Item root,
            string itemId,
            int depth)
        {
            if (root == null || string.IsNullOrEmpty(itemId) || depth > 6)
                return 0;
            int count = string.Equals(
                root.id, itemId, StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0, root.value)
                : 0;
            count = SaturatingAddItemCounts(
                count,
                CountItemsRecursive(root.inventory, itemId, depth + 1));
            return SaturatingAddItemCounts(
                count,
                CountItemsRecursive(root.secondary_inventory, itemId, depth + 1));
        }

        private static int CountItemsRecursive(
            List<Item> items,
            string itemId,
            int depth)
        {
            if (items == null || depth > 6)
                return 0;
            int count = 0;
            for (int i = 0; i < items.Count; i++)
                count = SaturatingAddItemCounts(
                    count,
                    CountItemRecursive(items[i], itemId, depth));
            return count;
        }

        private static int SaturatingAddItemCounts(int left, int right)
        {
            return left >= int.MaxValue - right ? int.MaxValue : left + right;
        }

        private bool IsPersonalInventoryCheckpointClient()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (!isSyncEnabled || onlineCoop == null ||
                !onlineCoop.IsOnlineCoopEnabled || onlineCoop.IsHost ||
                !CanUseInventoryState())
                return false;

            CSteamID host = SteamLobbyManager.Instance?.GetLobbyOwner() ??
                CSteamID.Nil;
            return PeerSupportsPersonalUseValidation(host);
        }

        private static List<string> SerializeItemList(
            List<Item> items,
            ItemOwnershipContext context = ItemOwnershipContext.CampaignWorldState,
            Func<bool> isCurrent = null)
        {
            var result = new List<string>();
            if (items == null)
                return result;

            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException(
                        "Captured snapshot scope changed before secondary Item serialization.");
                string json = SerializeItem(items[i], context, isCurrent);
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException(
                        "Captured snapshot scope changed during secondary Item serialization.");
                result.Add(json);
            }
            return result;
        }

        private void ResetPersonalInventoryCheckpointDirty(bool dirty)
        {
            personalInventoryCheckpointDirtyGeneration = new object();
            personalInventoryCheckpointDirty = dirty;
            personalInventoryCheckpointAuthority = null;
        }

        private void MarkPersonalInventoryCheckpointDirty(
            OperationV3Lease lease = null,
            LocalOperationInvocation localInvocation = null,
            Func<bool> isCurrent = null)
        {
            if (isCurrent != null && !isCurrent())
                return;
            if (lease != null && localInvocation != null)
                return;

            if (lease != null)
            {
                if (!IsOperationV3LeaseCurrent(lease) || lease.LocalIsHost ||
                    !IsOperationV3LeasePassiveCurrent(lease) ||
                    (isCurrent != null && !isCurrent()))
                    return;
                personalInventoryCheckpointDirtyGeneration = new object();
                personalInventoryCheckpointDirty = true;
                return;
            }

            if (localInvocation != null)
            {
                if (!IsLocalOperationInvocationPassiveCurrent(localInvocation) ||
                    localInvocation.Authority?.Session?.Role !=
                        ActorOperationSessionRole.Client ||
                    (isCurrent != null && !isCurrent()))
                    return;
                personalInventoryCheckpointDirtyGeneration = new object();
                personalInventoryCheckpointDirty = true;
                return;
            }

            // A mutation hook may re-enter during the exact local capture or
            // queue callback that is currently preparing a checkpoint. Reuse
            // that invocation's passive proof instead of attempting to open a
            // competing authority capture (which intentionally refuses nested
            // invocations), and rotate the dirty ticket so the older send cannot
            // clear this newer work.
            LocalOperationInvocation activeInvocation =
                currentLocalOperationInvocation;
            if (activeInvocation != null &&
                activeInvocation.Authority?.Session?.Role ==
                    ActorOperationSessionRole.Client &&
                IsLocalOperationInvocationPassiveCurrent(activeInvocation) &&
                (isCurrent == null || isCurrent()))
            {
                personalInventoryCheckpointDirtyGeneration = new object();
                personalInventoryCheckpointDirty = true;
                return;
            }

            // Hosts and offline sessions never publish a character checkpoint.
            // Keep this frequent mutation hook cheap instead of capturing Steam
            // membership/session authority only to reject the host afterward.
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (!isSyncEnabled || !isActiveAndEnabled ||
                online?.IsOnlineCoopEnabled != true || online.IsHost ||
                (personalInventoryCheckpointDirty &&
                 personalInventoryCheckpointInFlightRevision == 0U))
                return;

            // Mutation hooks may run outside the periodic Update path. Capture
            // exact local authority before setting a durable dirty flag so an
            // old/replaced manager cannot leave proposal work attached to a new
            // session merely because the character IDs happen to match.
            if (!TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.InventorySnapshot,
                    out LocalOperationAuthority authority) ||
                authority.Session?.Role != ActorOperationSessionRole.Client ||
                !IsLocalOperationAuthorityPassiveCurrent(authority) ||
                (isCurrent != null && !isCurrent()))
                return;

            personalInventoryCheckpointDirtyGeneration = new object();
            personalInventoryCheckpointDirty = true;
        }

        private bool TryRecordLocalBagAcquisition(
            ActorOperationSessionBinding session,
            string dropId,
            WorldGameObject player,
            Item playerData,
            Item insertedBag,
            bool rootSecondary,
            ushort rootIndex)
        {
            if (!isSyncEnabled || !isActiveAndEnabled || session == null ||
                session.Role != ActorOperationSessionRole.Client ||
                !InventoryOperationV3Codec.IsSaneBagAcquisitionDropId(dropId) ||
                insertedBag == null || rootIndex > InventoryOperationV3Codec.MaxNestedChestDepositPathIndex)
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online?.IsOnlineCoopEnabled != true || online.IsHost)
                return false;

            LocalOperationInvocation invocation = currentLocalOperationInvocation;
            LocalOperationAuthority authority = invocation?.Authority;
            bool ownsInvocation = false;
            if (authority == null)
            {
                if (!TryCaptureLocalOperationAuthority(
                        LocalOperationAuthorityKind.InventorySnapshot,
                        out authority) || authority.Session?.Role != ActorOperationSessionRole.Client ||
                    !TryBeginLocalOperationInvocation(
                        authority, insertedBag, out invocation))
                    return false;
                ownsInvocation = true;
            }

            try
            {
                bool Current() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    ReferenceEquals(authority.Session, session) &&
                    ReferenceEquals(authority.LocalPlayer, player) &&
                    ReferenceEquals(authority.LocalPlayerData, playerData) &&
                    ReferenceEquals(player?.data, playerData) &&
                    ReferenceEquals(MainGame.me?.player, player) &&
                    ReferenceEquals(playerData?.inventory, authority.LocalPrimaryItems) &&
                    ReferenceEquals(playerData?.secondary_inventory, authority.LocalSecondaryItems) &&
                    IsLocalOperationAuthorityPassiveCurrent(authority);
                if (!IsLocalOperationInvocationCurrent(invocation) || !Current() ||
                    authority.LocalContinuation?.SteamId != session.LocalActorSteamId ||
                    !DropPlacementPolicy.IsEmptyNativeBag(insertedBag, Current))
                    return false;

                List<Item> rootList = rootSecondary
                    ? authority.LocalSecondaryItems
                    : authority.LocalPrimaryItems;
                if (rootList == null || rootIndex >= rootList.Count ||
                    !ReferenceEquals(rootList[rootIndex], insertedBag) || !Current())
                    return false;

                string itemJson = SerializeItem(
                    insertedBag,
                    ItemOwnershipContext.SteamIdCharacterState,
                    Current);
                if (string.IsNullOrEmpty(itemJson) || !Current() ||
                    !TrySerializePersonalNativeBagShell(
                        insertedBag, Current, out string shellJson) ||
                    string.IsNullOrEmpty(shellJson))
                    return false;
                if (!Current() || !DropPlacementPolicy.IsEmptyNativeBag(insertedBag, Current) ||
                    rootIndex >= rootList.Count ||
                    !ReferenceEquals(rootList[rootIndex], insertedBag))
                    return false;

                if (localBagAcquisitionWitnesses.TryGetValue(
                        dropId, out LocalBagAcquisitionWitness existing))
                    return existing != null &&
                        ReferenceEquals(existing.Session, session) &&
                        SameCharacterContinuation(
                            existing.Actor, authority.LocalContinuation) &&
                        ReferenceEquals(existing.Item, insertedBag) &&
                        string.Equals(existing.ItemJson, itemJson, StringComparison.Ordinal) &&
                        string.Equals(existing.ShellJson, shellJson, StringComparison.Ordinal);
                if (localBagAcquisitionWitnesses.Count >=
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                    return false;

                localBagAcquisitionWitnesses.Add(dropId,
                    new LocalBagAcquisitionWitness
                    {
                        DropId = dropId,
                        Actor = authority.LocalContinuation,
                        Session = session,
                        Item = insertedBag,
                        ItemJson = itemJson,
                        ShellJson = shellJson,
                        RootSecondary = rootSecondary,
                        RootIndex = rootIndex,
                        NextReportAt = Time.realtimeSinceStartup
                    });
                MarkPersonalInventoryCheckpointDirty(
                    localInvocation: invocation,
                    isCurrent: Current);
                return Current();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Could not retain the exact empty bag pickup " +
                    "witness: " + ex.Message);
                return false;
            }
            finally
            {
                if (ownsInvocation)
                    EndLocalOperationInvocation(invocation);
            }
        }

        private bool TryResolvePersonalInventoryActor(
            string boundary,
            out SteamIdCharacterHandle handle,
            out WorldGameObject player)
        {
            handle = null;
            player = null;
            CharacterHandleContinuation actor = personalInventoryActor;
            if (actor == null)
            {
                if (!SteamIdCharacterResolver.TryResolveLocal(
                        out SteamIdCharacterHandle localHandle,
                        out CharacterHandleFailure resolveFailure))
                {
                    ReportCharacterHandleFailure(boundary, resolveFailure);
                    return false;
                }
                if (!SteamIdCharacterResolver.TryCapture(
                        localHandle,
                        out actor,
                        out CharacterHandleFailure captureFailure))
                {
                    ReportCharacterHandleFailure(boundary, captureFailure);
                    return false;
                }
                if (personalInventoryActor == null)
                    personalInventoryActor = actor;
                else if (!SameCharacterContinuation(
                             personalInventoryActor, actor))
                    return false;
                actor = personalInventoryActor;
            }

            if (!SteamIdCharacterResolver.TryResume(
                    actor,
                    out handle,
                    out CharacterHandleFailure resumeFailure))
            {
                ReportCharacterHandleFailure(boundary, resumeFailure);
                return false;
            }
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out player,
                    out CharacterHandleFailure liveFailure))
            {
                ReportCharacterHandleFailure(boundary, liveFailure);
                return false;
            }
            return player != null;
        }

        private void ReportCharacterHandleFailure(
            string boundary,
            CharacterHandleFailure failure)
        {
            string key = (boundary ?? string.Empty) + ":" + failure;
            if (reportedCharacterHandleFailures.Count >=
                    MaxRejectedInventoryTargetDiagnostics ||
                !reportedCharacterHandleFailures.Add(key))
                return;
            CoopMod.Logger.LogWarning(
                $"[InventorySync] Rejected actor-sensitive {boundary}: " +
                $"character handle {failure}");
        }

        private void ReportPersonalItemPathFailure(string boundary)
        {
            string key = (boundary ?? string.Empty) + ":item-path";
            if (reportedCharacterHandleFailures.Count >=
                    MaxRejectedInventoryTargetDiagnostics ||
                !reportedCharacterHandleFailures.Add(key))
                return;
            CoopMod.Logger.LogWarning(
                $"[InventorySync] Rejected actor-sensitive {boundary}: " +
                "the selected item or source bag is not reachable from the " +
                "acting Steam-ID inventory");
        }

        private bool TryEnterPendingPersonalUseActor(
            PendingPersonalUse pending,
            string boundary,
            OperationV3Lease lease,
            out CharacterActorScope actorScope,
            out SteamIdCharacterHandle handle,
            out WorldGameObject player)
        {
            actorScope = null;
            handle = null;
            player = null;
            if (pending?.Actor == null ||
                (lease != null && !IsOperationV3LeaseCurrent(lease)))
                return false;

            if (!pending.Actor.TryEnter(
                    out actorScope,
                    out CharacterHandleFailure resumeFailure))
            {
                if (lease == null || IsOperationV3LeasePassiveCurrent(lease))
                    ReportCharacterHandleFailure(boundary, resumeFailure);
                return false;
            }

            handle = actorScope.Handle;
            CharacterHandleFailure liveFailure =
                CharacterHandleFailure.InvalidHandle;
            if ((lease != null &&
                 (!IsOperationV3LeasePassiveCurrent(lease) ||
                  !ReferenceEquals(handle, lease.LocalHandle))) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out player,
                    out liveFailure) ||
                (lease != null &&
                 (!IsOperationV3LeasePassiveCurrent(lease) ||
                  !ReferenceEquals(player, lease.LocalPlayer))))
            {
                actorScope.Dispose();
                actorScope = null;
                handle = null;
                player = null;
                if (lease == null || IsOperationV3LeasePassiveCurrent(lease))
                    ReportCharacterHandleFailure(boundary, liveFailure);
                return false;
            }

            return true;
        }

        private static bool TryResolveCharacterItemPath(
            Item root,
            CharacterItemPath path,
            Func<bool> isCurrent,
            out Item item)
        {
            item = root;
            if (!IsCurrentOrUnscoped(isCurrent) ||
                root == null || path?.Segments == null ||
                path.Segments.Length > MaxPersonalItemPathDepth)
            {
                item = null;
                return false;
            }

            for (int i = 0; i < path.Segments.Length; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                {
                    item = null;
                    return false;
                }
                CharacterItemPathSegment segment = path.Segments[i];
                List<Item> items = segment.Secondary
                    ? item?.secondary_inventory
                    : item?.inventory;
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    items == null || segment.Index < 0 ||
                    segment.Index >= items.Count)
                {
                    item = null;
                    return false;
                }
                Item parent = item;
                Item next = items[segment.Index];
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(
                        segment.Secondary
                            ? parent?.secondary_inventory
                            : parent?.inventory,
                        items))
                {
                    item = null;
                    return false;
                }
                item = next;
                if (!IsCurrentOrUnscoped(isCurrent) || item == null)
                {
                    item = null;
                    return false;
                }
            }

            return item != null && IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryResolvePendingPersonalItem(
            PendingPersonalUse pending,
            WorldGameObject player,
            Func<bool> isCurrent,
            out Item item,
            out Item useFromBag)
        {
            item = null;
            useFromBag = null;
            Item root = player?.data;
            List<Item> primaryItems = root?.inventory;
            List<Item> secondaryItems = root?.secondary_inventory;
            bool PlayerStateCurrent() =>
                IsCurrentOrUnscoped(isCurrent) && player != null &&
                ReferenceEquals(player.data, root) && root != null &&
                ReferenceEquals(root.inventory, primaryItems) &&
                ReferenceEquals(root.secondary_inventory, secondaryItems);

            if (!PlayerStateCurrent() || pending == null || root == null ||
                !TryResolveCharacterItemPath(
                    root, pending.ItemPath, PlayerStateCurrent, out item) ||
                !PlayerStateCurrent() ||
                item == null || item.IsEmpty() || !PlayerStateCurrent())
            {
                item = null;
                return false;
            }

            string resolvedItemId = item.id;
            if (!PlayerStateCurrent() ||
                !string.Equals(
                    resolvedItemId,
                    pending.ItemId,
                    StringComparison.Ordinal))
            {
                item = null;
                return false;
            }
            ItemDefinition definition = item.definition;
            if (!PlayerStateCurrent() || definition?.can_be_used != true ||
                !PlayerStateCurrent())
            {
                item = null;
                return false;
            }

            if (pending.UseFromBagPath == null)
                return true;
            if (!TryResolveCharacterItemPath(
                    root,
                    pending.UseFromBagPath,
                    PlayerStateCurrent,
                    out useFromBag) ||
                !ContainsItemReferenceGuarded(
                    useFromBag, item, 0, PlayerStateCurrent) ||
                !PlayerStateCurrent())
            {
                item = null;
                useFromBag = null;
                return false;
            }

            return true;
        }

        private static bool ContainsItemReferenceGuarded(
            Item root,
            Item target,
            int depth,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) ||
                root == null || target == null || depth > MaxPersonalItemPathDepth)
                return false;
            if (ReferenceEquals(root, target))
                return true;
            if (ContainsItemReferenceGuarded(
                    root.inventory, target, depth + 1, isCurrent))
                return true;
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            return ContainsItemReferenceGuarded(
                root.secondary_inventory, target, depth + 1, isCurrent);
        }

        private static bool ContainsItemReferenceGuarded(
            List<Item> items,
            Item target,
            int depth,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || items == null)
                return false;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                bool contains = ContainsItemReferenceGuarded(
                    items[i], target, depth, isCurrent);
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (contains)
                    return true;
            }
            return false;
        }

        private static bool TrySerializePersonalNativeBagShell(
            Item bag, Func<bool> isCurrent, out string json)
        {
            json = string.Empty;
            if (!DropPlacementPolicy.TryCreateNativeBagShellCopy(
                    bag, isCurrent, out Item shellCopy) ||
                !TrySerializePersonalCheckpointItem(
                    shellCopy, isCurrent, out json, out string _) ||
                string.IsNullOrEmpty(json) || !IsCurrentOrUnscoped(isCurrent))
            {
                json = string.Empty;
                return false;
            }
            return true;
        }

        private void TrySendPersonalInventoryCheckpoint(
            OperationV3Lease lease = null,
            LocalOperationInvocation localInvocation = null)
        {
            if (lease == null && localInvocation == null &&
                (!personalInventoryCheckpointDirty ||
                 personalInventoryCheckpointInFlightRevision != 0U))
                return;
            if (lease == null && localInvocation == null)
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                if (!isSyncEnabled || !isActiveAndEnabled ||
                    online?.IsOnlineCoopEnabled != true || online.IsHost)
                    return;
                if (!TryCaptureLocalOperationAuthority(
                        LocalOperationAuthorityKind.InventorySnapshot,
                        out LocalOperationAuthority authority) ||
                    authority.Session?.Role != ActorOperationSessionRole.Client ||
                    !TryBeginLocalOperationInvocation(
                        authority, new object(), out LocalOperationInvocation invocation))
                    return;
                try
                {
                    TrySendPersonalInventoryCheckpoint(null, invocation);
                }
                finally
                {
                    EndLocalOperationInvocation(invocation);
                }
                return;
            }

            LocalOperationAuthority localAuthority = localInvocation?.Authority;
            bool ScopePassiveCurrent() => lease != null
                ? IsOperationV3LeasePassiveCurrent(lease)
                : IsLocalOperationInvocationPassiveCurrent(localInvocation);
            bool ScopeCurrent() => lease != null
                ? IsOperationV3LeaseCurrent(lease)
                : IsLocalOperationInvocationCurrent(localInvocation);
            if (lease != null &&
                (lease.LocalIsHost || !IsOperationV3LeaseCurrent(lease)))
                return;
            if (localInvocation != null &&
                (localAuthority?.Session?.Role != ActorOperationSessionRole.Client ||
                 !IsLocalOperationInvocationCurrent(localInvocation)))
                return;

            if (localAuthority != null &&
                localAuthority.Kind == LocalOperationAuthorityKind.InventorySnapshot)
            {
                bool capability = PeerSupportsPersonalUseValidation(
                    new CSteamID(localAuthority.Session.HostSteamId));
                if (!ScopeCurrent() || !capability)
                    return;
            }

            if (!personalInventoryCheckpointDirty ||
                personalInventoryCheckpointInFlightRevision != 0U ||
                (lease == null && localInvocation == null) ||
                (pendingPersonalUse?.RequestSent == true &&
                 !pendingPersonalUse.VanillaInvocationStarted) ||
                HasUnsettledNestedPersonalChestMove(localAuthority, lease) ||
                !ScopePassiveCurrent())
                return;
            object dirtyGeneration = personalInventoryCheckpointDirtyGeneration;

            if (!InventoryOperationV3Codec.EnsureFieldCoverage())
            {
                if (InventoryOperationV3ReceiveFlow.ShouldReportSchemaRefusalOnce(
                        schemaAvailable: false,
                        ref personalInventorySchemaRefusalReported))
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal checkpoint remains dirty because " +
                        "the v3 operation schema is unavailable");
                }
                return;
            }
            InventoryOperationV3ReceiveFlow.ShouldReportSchemaRefusalOnce(
                schemaAvailable: true,
                ref personalInventorySchemaRefusalReported);
            if (!ScopePassiveCurrent())
                return;

            WorldGameObject player;
            SteamIdCharacterHandle currentActorHandle = null;
            if (lease == null)
            {
                if (localAuthority == null ||
                    !SteamIdCharacterResolver.TryResume(
                        localAuthority.LocalContinuation,
                        out currentActorHandle,
                        out CharacterHandleFailure _) ||
                    !ScopePassiveCurrent() ||
                    !ReferenceEquals(currentActorHandle, localAuthority.LocalHandle))
                    return;
                player = localAuthority.LocalPlayer;
            }
            else
            {
                if (!SteamIdCharacterResolver.TryResume(
                        lease.LocalContinuation,
                        out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure _) ||
                    !ScopePassiveCurrent() ||
                    !ReferenceEquals(handle, lease.LocalHandle) ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                        handle,
                        out player,
                        out CharacterHandleFailure _) ||
                    !ScopePassiveCurrent() ||
                    !ReferenceEquals(player, lease.LocalPlayer))
                    return;
            }

            Item playerData = localAuthority != null
                ? localAuthority.LocalPlayerData
                : player.data;
            List<Item> primaryItems = playerData?.inventory;
            List<Item> secondaryItemsLive = playerData?.secondary_inventory;
            if (lease != null && localAuthority == null &&
                !TryCaptureLocalOperationAuthorityFromReceiveLease(
                    lease, player, playerData, primaryItems, secondaryItemsLive,
                    out localAuthority))
                return;
            GameSave save = lease?.Save ?? MainGame.me?.save;
            SteamP2PManager transport = lease?.Transport ??
                localAuthority?.Transport;
            bool TargetCurrent() => ScopePassiveCurrent() &&
                (localAuthority == null ||
                 (IsLocalOperationAuthorityPassiveCurrent(localAuthority) &&
                  ReferenceEquals(localAuthority.Session, lease?.Session ??
                      localAuthority.Session))) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(MainGame.me?.save, save) &&
                ReferenceEquals(MainGame.me?.player, player) &&
                ReferenceEquals(player?.data, playerData) &&
                ReferenceEquals(playerData?.inventory, primaryItems) &&
                ReferenceEquals(playerData?.secondary_inventory, secondaryItemsLive) &&
                (lease != null
                    ? personalInventoryActor == null ||
                      SameCharacterContinuation(
                          personalInventoryActor, lease.LocalContinuation)
                    : localAuthority != null &&
                      (personalInventoryActor == null ||
                       SameCharacterContinuation(
                           personalInventoryActor, localAuthority.LocalContinuation)));
            if (playerData == null || save == null || transport == null ||
                (lease != null && !TargetCurrent()))
                return;
            if (lastAcknowledgedPersonalInventoryRevision == uint.MaxValue)
            {
                if (!TargetCurrent()) return;
                if (ReferenceEquals(
                        dirtyGeneration,
                        personalInventoryCheckpointDirtyGeneration))
                    ResetPersonalInventoryCheckpointDirty(false);
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Personal inventory checkpoint revision exhausted; " +
                    "further host-validated personal operations are disabled for this session");
                return;
            }

            try
            {
                uint revision = lastAcknowledgedPersonalInventoryRevision + 1U;
                CharacterHandleContinuation checkpointActor = lease != null
                    ? lease.LocalContinuation
                    : localAuthority.LocalContinuation;
                ActorOperationSessionBinding checkpointSession = lease?.Session ??
                    localAuthority.Session;
                if (personalInventoryActor == null)
                    personalInventoryActor = checkpointActor;
                else if (!SameCharacterContinuation(
                             personalInventoryActor, checkpointActor))
                    return;

                // Capture the exact object graph before any item preflight or
                // serialization can invoke native callbacks. No payload gets
                // an occurrence witness unless this graph is bounded and exact.
                if (!TryCaptureNestedPersonalCheckpointReferenceSnapshot(
                        revision, checkpointSession, checkpointActor, playerData,
                        primaryItems, secondaryItemsLive, TargetCurrent,
                        out NestedPersonalCheckpointReferenceSnapshot referenceSnapshot))
                    return;
                bool CheckpointSourceCurrent() =>
                    TargetCurrent() &&
                    IsNestedPersonalReferenceSnapshotGraphCurrent(referenceSnapshot);
                if (!CheckpointSourceCurrent())
                    return;

                var inventoryOnly = new Item
                {
                    inventory_size = playerData.inventory_size,
                    inventory = primaryItems ?? new List<Item>()
                };
                bool useNestedEncoding = false;
                string nestedPreflightError = string.Empty;
                if (!TargetCurrent() ||
                    !TryPersonalCheckpointNeedsNestedEncoding(
                        inventoryOnly.inventory, secondaryItemsLive,
                        CheckpointSourceCurrent, out useNestedEncoding,
                        out nestedPreflightError))
                {
                    if (TargetCurrent() && !string.IsNullOrEmpty(nestedPreflightError))
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Personal checkpoint remains dirty: " +
                            nestedPreflightError);
                    return;
                }
                if (useNestedEncoding &&
                    !TryPreflightPersonalCheckpointItems(
                        inventoryOnly, secondaryItemsLive, CheckpointSourceCurrent,
                        out nestedPreflightError))
                {
                    if (TargetCurrent())
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Personal checkpoint remains dirty: " +
                            (string.IsNullOrEmpty(nestedPreflightError)
                                ? "the bounded personal item-tree preflight was refused"
                                : nestedPreflightError));
                    return;
                }

                List<string> secondaryItems;
                if (useNestedEncoding)
                {
                    if (!TrySerializePersonalCheckpointItemList(
                            secondaryItemsLive, CheckpointSourceCurrent,
                            out secondaryItems, out string secondaryError))
                    {
                        if (TargetCurrent())
                            CoopMod.Logger.LogWarning(
                                "[InventorySync] Personal checkpoint remains dirty: " +
                                (string.IsNullOrEmpty(secondaryError)
                                    ? "a secondary item could not be serialized"
                                    : secondaryError));
                        return;
                    }
                }
                else
                {
                    secondaryItems = SerializeItemList(
                        secondaryItemsLive,
                        ItemOwnershipContext.SteamIdCharacterState,
                        CheckpointSourceCurrent);
                }
                if (!TargetCurrent()) return;
                if (secondaryItems.Count > MaxPersonalSecondaryItems)
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal inventory checkpoint exceeds its " +
                        "secondary-item limit; checkpoint not sent");
                    return;
                }

                string inventoryJson;
                if (useNestedEncoding)
                {
                    if (!TrySerializePersonalCheckpointInventoryRoot(
                            inventoryOnly, CheckpointSourceCurrent,
                            out inventoryJson, out string inventoryError))
                    {
                        if (TargetCurrent())
                            CoopMod.Logger.LogWarning(
                                "[InventorySync] Personal checkpoint remains dirty: " +
                                (string.IsNullOrEmpty(inventoryError)
                                    ? "the inventory tree could not be serialized"
                                    : inventoryError));
                        return;
                    }
                }
                else
                {
                    inventoryJson = SerializeItem(
                        inventoryOnly,
                        ItemOwnershipContext.SteamIdCharacterState,
                        CheckpointSourceCurrent);
                }
                if (!TargetCurrent()) return;
                var checkpoint =
                    new InventoryOperationV3Codec.PersonalInventoryCheckpoint
                    {
                        Revision = revision,
                        InventoryJson = inventoryJson ?? string.Empty,
                        SecondaryItemJsons = secondaryItems,
                        BagAcquisitions = CaptureLocalBagAcquisitionWitnesses(
                            referenceSnapshot, checkpointSession, checkpointActor,
                            CheckpointSourceCurrent,
                            out List<LocalBagAcquisitionWitness> attachedBagAcquisitions)
                    };
                if (!CheckpointSourceCurrent()) return;
                if (!InventoryOperationV3Codec.TryEncode(
                        checkpoint,
                        out byte[] payload))
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal inventory checkpoint is not " +
                        "representable by the bounded v3 codec; checkpoint remains dirty");
                    return;
                }

                Item[] acknowledgedPrimaryRoots = referenceSnapshot.PrimaryRoots;
                Item[] acknowledgedSecondaryRoots = referenceSnapshot.SecondaryRoots;

                // Active authority queries are coarse phase fences. The final
                // passive exact-root comparison is terminal immediately before
                // the checkpoint receipt becomes in-flight.
                if (!ScopeCurrent() || !TargetCurrent() ||
                    HasUnsettledNestedPersonalChestMove(localAuthority, lease) ||
                    !IsPersonalCheckpointRootReferenceListCurrent(
                        acknowledgedPrimaryRoots, inventoryOnly.inventory) ||
                    !IsPersonalCheckpointRootReferenceListCurrent(
                        acknowledgedSecondaryRoots, secondaryItemsLive) ||
                    !ReferenceEquals(
                        dirtyGeneration,
                        personalInventoryCheckpointDirtyGeneration) ||
                    !IsNestedPersonalReferenceSnapshotGraphCurrent(referenceSnapshot))
                    return;

                personalCheckpointReferenceSnapshots.Remove(payload);
                personalCheckpointReferenceSnapshots.Add(
                    payload, referenceSnapshot);
                personalInventoryCheckpointInFlightRevision = revision;
                personalInventoryCheckpointAuthority = localAuthority;
                if (ReferenceEquals(
                        dirtyGeneration,
                        personalInventoryCheckpointDirtyGeneration))
                    personalInventoryCheckpointDirty = false;
                personalInventoryCheckpointInFlightPayload = payload;
                personalInventoryCheckpointInFlightPrimaryRoots =
                    acknowledgedPrimaryRoots;
                personalInventoryCheckpointInFlightSecondaryRoots =
                    acknowledgedSecondaryRoots;
                personalInventoryCheckpointInFlightBagAcquisitions =
                    attachedBagAcquisitions;
                personalInventoryCheckpointSentAt = Time.realtimeSinceStartup;
                personalInventoryCheckpointRetryCount = 0;
                personalInventoryCheckpointRetryExhausted = false;
                PendingPersonalUse pending = pendingPersonalUse;
                if (pending?.VanillaInvocationStarted == true &&
                    pending.PostUseCheckpointRevision == 0U)
                    pending.PostUseCheckpointRevision = revision;
                // The transport rechecks this exact operation and actor after
                // its callback-capable admission work and immediately before
                // queueing bytes. In particular, a nested move that starts
                // during serialization or admission leaves this checkpoint
                // dirty and unsent.
                bool queued = transport.TrySendInventorySyncToHostGuarded(
                    payload,
                    localAuthority.Session,
                    () => TargetCurrent() &&
                          !HasUnsettledNestedPersonalChestMove(
                              localAuthority, null) &&
                          ReferenceEquals(
                              dirtyGeneration,
                              personalInventoryCheckpointDirtyGeneration) &&
                          ReferenceEquals(
                              personalInventoryCheckpointInFlightPayload,
                              payload) &&
                          personalInventoryCheckpointInFlightRevision == revision &&
                          ReferenceEquals(
                              personalInventoryCheckpointAuthority,
                              localAuthority) &&
                          IsNestedPersonalReferenceSnapshotGraphCurrent(
                              referenceSnapshot),
                    () => localAuthority != null &&
                          IsLocalOperationAuthorityPassiveCurrent(localAuthority) &&
                          ReferenceEquals(
                              dirtyGeneration,
                              personalInventoryCheckpointDirtyGeneration) &&
                          ReferenceEquals(
                              personalInventoryCheckpointInFlightPayload,
                              payload) &&
                          personalInventoryCheckpointInFlightRevision == revision &&
                          ReferenceEquals(
                              personalInventoryCheckpointAuthority,
                              localAuthority) &&
                          !HasUnsettledNestedPersonalChestMove(
                              localAuthority, lease) &&
                          SameCharacterContinuation(
                              personalInventoryActor,
                              localAuthority.LocalContinuation) &&
                          IsPersonalCheckpointRootReferenceListCurrent(
                              acknowledgedPrimaryRoots, primaryItems) &&
                          IsPersonalCheckpointRootReferenceListCurrent(
                              acknowledgedSecondaryRoots, secondaryItemsLive) &&
                          IsNestedPersonalReferenceSnapshotGraphCurrent(
                              referenceSnapshot));

                if (!queued && ScopePassiveCurrent() &&
                    ReferenceEquals(personalInventoryCheckpointInFlightPayload, payload) &&
                    personalInventoryCheckpointInFlightRevision == revision &&
                    ReferenceEquals(personalInventoryCheckpointAuthority, localAuthority))
                {
                    personalInventoryCheckpointInFlightRevision = 0U;
                    personalInventoryCheckpointInFlightPayload = null;
                    personalInventoryCheckpointAuthority = null;
                    personalInventoryCheckpointSentAt = 0f;
                    personalInventoryCheckpointRetryCount = 0;
                    personalInventoryCheckpointRetryExhausted = false;
                    personalInventoryCheckpointInFlightBagAcquisitions.Clear();
                    personalInventoryCheckpointDirty = true;
                    if (pending?.VanillaInvocationStarted == true &&
                        pending.PostUseCheckpointRevision == revision &&
                        ReferenceEquals(pendingPersonalUse, pending))
                        pending.PostUseCheckpointRevision = 0U;
                    return;
                }
                if (queued && TargetCurrent() &&
                    ReferenceEquals(personalInventoryCheckpointInFlightPayload, payload))
                    CoopMod.Logger.LogDebug(
                        "[InventorySync] Sent personal inventory checkpoint " +
                        $"revision={revision}");
            }
            catch (Exception ex)
            {
                if (!TargetCurrent())
                    return;
                // If send threw, retain an armed revision/payload because the
                // host may have accepted it. Capture failures before arming stay
                // dirty and can be captured again.
                if (personalInventoryCheckpointInFlightRevision == 0U ||
                    personalInventoryCheckpointInFlightPayload == null)
                {
                    personalInventoryCheckpointInFlightRevision = 0U;
                    personalInventoryCheckpointDirty = true;
                    personalInventoryCheckpointInFlightPayload = null;
                    personalInventoryCheckpointAuthority = null;
                    personalInventoryCheckpointSentAt = 0f;
                    personalInventoryCheckpointRetryCount = 0;
                    personalInventoryCheckpointRetryExhausted = false;
                    personalInventoryCheckpointInFlightBagAcquisitions.Clear();
                }
                if (TargetCurrent())
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Could not capture personal inventory " +
                        $"checkpoint: {ex.Message}");
            }
        }

        private List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>
            CaptureLocalBagAcquisitionWitnesses(
                NestedPersonalCheckpointReferenceSnapshot snapshot,
                ActorOperationSessionBinding session,
                CharacterHandleContinuation actor,
                Func<bool> isCurrent,
                out List<LocalBagAcquisitionWitness> attached)
        {
            attached = new List<LocalBagAcquisitionWitness>();
            var encoded = new List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>();
            if (snapshot == null || session == null || actor == null ||
                !IsCurrentOrUnscoped(isCurrent) || localBagAcquisitionWitnesses.Count == 0)
                return encoded;

            float now = Time.realtimeSinceStartup;
            foreach (KeyValuePair<string, LocalBagAcquisitionWitness> entry in
                     new List<KeyValuePair<string, LocalBagAcquisitionWitness>>(
                         localBagAcquisitionWitnesses))
            {
                LocalBagAcquisitionWitness witness = entry.Value;
                if (witness == null)
                    continue;

                if (!ReferenceEquals(witness.Session, session) ||
                    !SameCharacterContinuation(witness.Actor, actor) ||
                    witness.Reports >= MaxUnconfirmedBagAcquisitionReports)
                {
                    RetireLocalBagAcquisitionWitnessIfCurrent(
                        entry.Key, witness, snapshot, isCurrent);
                    continue;
                }
                if (now < witness.NextReportAt)
                    continue;

                if (!snapshot.Occurrences.TryGetValue(
                        witness.Item, out NestedPersonalCheckpointOccurrence occurrence) ||
                    occurrence == null || occurrence.Items == null ||
                    occurrence.Items.Length != 1)
                {
                    RetireLocalBagAcquisitionWitnessIfCurrent(
                        entry.Key, witness, snapshot, isCurrent);
                    continue;
                }
                Item[] roots = occurrence.RootSecondary
                    ? snapshot.SecondaryRoots
                    : snapshot.PrimaryRoots;
                if (roots == null || occurrence.RootIndex >= roots.Length ||
                    !ReferenceEquals(roots[occurrence.RootIndex], witness.Item) ||
                    !DropPlacementPolicy.IsNativeBagShell(witness.Item, isCurrent) ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    RetireLocalBagAcquisitionWitnessIfCurrent(
                        entry.Key, witness, snapshot, isCurrent);
                    continue;
                }

                if (!TrySerializePersonalNativeBagShell(
                        witness.Item, isCurrent, out string shellJson) ||
                    !string.Equals(
                        shellJson, witness.ShellJson, StringComparison.Ordinal) ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    RetireLocalBagAcquisitionWitnessIfCurrent(
                        entry.Key, witness, snapshot, isCurrent);
                    continue;
                }

                // The root reference remains authoritative if an ordinary
                // inventory mutation shifts its index or moves it between
                // primary and secondary lists.
                witness.RootSecondary = occurrence.RootSecondary;
                witness.RootIndex = occurrence.RootIndex;
                encoded.Add(new InventoryOperationV3Codec.PersonalBagAcquisitionWitness
                {
                    DropId = witness.DropId,
                    RootSecondary = witness.RootSecondary,
                    RootIndex = witness.RootIndex,
                    ItemJson = witness.ItemJson
                });
                attached.Add(witness);
                if (encoded.Count >= InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                    break;
            }
            return encoded;
        }

        private void RetireLocalBagAcquisitionWitnessIfCurrent(
            string dropId,
            LocalBagAcquisitionWitness witness,
            NestedPersonalCheckpointReferenceSnapshot snapshot,
            Func<bool> isCurrent)
        {
            if (string.IsNullOrEmpty(dropId) || witness == null || snapshot == null ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalReferenceSnapshotGraphCurrent(snapshot) ||
                !localBagAcquisitionWitnesses.TryGetValue(
                    dropId, out LocalBagAcquisitionWitness current) ||
                !ReferenceEquals(current, witness))
                return;
            localBagAcquisitionWitnesses.Remove(dropId);
        }

        private void TrySendPendingPersonalUseRequest(
            OperationV3Lease lease = null,
            LocalOperationInvocation localInvocation = null)
        {
            PendingPersonalUse pending = pendingPersonalUse;
            if (lease == null && localInvocation == null)
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                LocalOperationAuthority authority = pending?.LocalAuthority;
                if (!isSyncEnabled || !isActiveAndEnabled ||
                    online?.IsOnlineCoopEnabled != true || online.IsHost ||
                    pending == null || authority == null ||
                    !ReferenceEquals(pendingPersonalUse, pending) ||
                    !IsLocalOperationAuthorityCurrent(authority) ||
                    authority.Session?.Role != ActorOperationSessionRole.Client ||
                    !TryBeginLocalOperationInvocation(
                        authority, pending, out LocalOperationInvocation invocation))
                    return;
                try
                {
                    TrySendPendingPersonalUseRequest(null, invocation);
                }
                finally
                {
                    EndLocalOperationInvocation(invocation);
                }
                return;
            }

            LocalOperationAuthority localAuthority = localInvocation?.Authority;
            bool LeaseCurrent() => lease != null
                ? IsOperationV3LeasePassiveCurrent(lease)
                : IsLocalOperationInvocationPassiveCurrent(localInvocation);
            bool ScopeCurrent() => lease != null
                ? IsOperationV3LeaseCurrent(lease)
                : IsLocalOperationInvocationCurrent(localInvocation);
            if (lease != null &&
                (lease.LocalIsHost || !IsOperationV3LeaseCurrent(lease)))
                return;
            if (localInvocation != null &&
                (localAuthority?.Session?.Role != ActorOperationSessionRole.Client ||
                 !IsLocalOperationInvocationCurrent(localInvocation)))
                return;

            if (pending == null ||
                pending.DecisionReceived ||
                lastAcknowledgedPersonalInventoryRevision == 0U ||
                !LeaseCurrent() ||
                !ReferenceEquals(pendingPersonalUse, pending) ||
                (lease == null && (localAuthority == null ||
                    !ReferenceEquals(pending.LocalAuthority, localAuthority) ||
                    !SameCharacterContinuation(
                        personalInventoryActor, localAuthority.LocalContinuation))))
                return;

            if (!InventoryOperationV3Codec.EnsureFieldCoverage())
            {
                if (LeaseCurrent())
                    ReportRetainedPersonalUse(
                        pending, "request",
                        "the v3 operation schema is unavailable");
                return;
            }
            if (!LeaseCurrent()) return;
            if (!pending.RequestSent &&
                (personalInventoryCheckpointDirty ||
                 personalInventoryCheckpointInFlightRevision != 0U))
                return;

            SteamLobbyManager lobby = lease?.Lobby ?? localAuthority?.Lobby;
            CSteamID currentHost = lobby?.GetLobbyOwner() ?? CSteamID.Nil;
            if (!ScopeCurrent() ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                currentHost == CSteamID.Nil ||
                (lease != null &&
                 currentHost.m_SteamID != lease.Session.HostSteamId) ||
                currentHost.m_SteamID != pending.HostSteamId)
            {
                if (LeaseCurrent())
                    ReportRetainedPersonalUse(
                        pending, "request",
                        "the authoritative host identity changed");
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (pending.RequestSent &&
                now - pending.LastRequestSentAt <
                    PersonalUseRequestRetrySeconds)
                return;

            if (!TryEnterPendingPersonalUseActor(
                    pending,
                    "personal-use request",
                    lease,
                    out CharacterActorScope actorScope,
                    out SteamIdCharacterHandle actor,
                    out WorldGameObject player))
            {
                if (LeaseCurrent())
                    ReportRetainedPersonalUse(
                        pending, "request",
                        "the exact acting character is temporarily unavailable");
                return;
            }

            using (actorScope)
            {
                if (!ScopeCurrent() ||
                    !ReferenceEquals(pendingPersonalUse, pending) ||
                    !ReferenceEquals(actor, lease?.LocalHandle ??
                        localAuthority?.LocalHandle) ||
                    !ReferenceEquals(player, lease?.LocalPlayer ??
                        localAuthority?.LocalPlayer))
                    return;

                if (lease != null && localAuthority == null)
                {
                    Item playerData = player?.data;
                    if (!TryCaptureLocalOperationAuthorityFromReceiveLease(
                            lease, player, playerData,
                            playerData?.inventory,
                            playerData?.secondary_inventory,
                            out localAuthority))
                        return;
                }

                if (!TryResolvePendingPersonalItem(
                        pending,
                        player,
                        LeaseCurrent,
                        out Item item,
                        out Item _))
                {
                    if (LeaseCurrent())
                    {
                        ReportPersonalItemPathFailure("personal-use request");
                        ReportRetainedPersonalUse(
                            pending, "request",
                            "the exact item path is temporarily unavailable");
                    }
                    return;
                }
                if (!ScopeCurrent()) return;

                bool owned = JoinerProfileManager.IsOwnedByCharacter(actor, item);
                if (!ScopeCurrent() ||
                    !ReferenceEquals(pendingPersonalUse, pending)) return;
                if (!owned)
                {
                    ReportRetainedPersonalUse(
                        pending, "request",
                        "the exact item is not currently owned by the acting character");
                    return;
                }

                SteamP2PManager transport = lease?.Transport ??
                    localAuthority?.Transport;
                if (transport == null ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport))
                    return;

                if (pending.RequestAttempts == 0)
                    pending.BaselineRevision =
                        lastAcknowledgedPersonalInventoryRevision;
                if (!ScopeCurrent() ||
                    !ReferenceEquals(pendingPersonalUse, pending))
                    return;
                if (pending.RequestAttempts == int.MaxValue)
                {
                    ReportRetainedPersonalUse(
                        pending, "request",
                        "the bounded retry counter is exhausted");
                    return;
                }

                if (!InventoryOperationV3Codec.TryEncode(
                        new InventoryOperationV3Codec.PersonalUseRequest
                        {
                            OperationId = pending.OperationId,
                            CheckpointRevision = pending.BaselineRevision,
                            ItemId = pending.ItemId ?? string.Empty
                        },
                        out byte[] payload))
                {
                    if (LeaseCurrent())
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Could not encode personal item use " +
                            $"{pending.OperationId}; it remains unrequested");
                    return;
                }
                if (!ScopeCurrent() ||
                    !ReferenceEquals(pendingPersonalUse, pending) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport))
                    return;

                // Once transport is invoked delivery is uncertain. Retain this
                // exact pending tuple on both successful and throwing sends.
                bool wasRequestSent = pending.RequestSent;
                float previousRequestSentAt = pending.LastRequestSentAt;
                int previousRequestAttempts = pending.RequestAttempts;
                uint requestOperationId = pending.OperationId;
                uint requestRevision = pending.BaselineRevision;
                string requestItemId = pending.ItemId ?? string.Empty;
                ActorOperationSessionBinding requestSession = lease?.Session ??
                    localAuthority?.Session;
                byte[] expectedRequestPayload = (byte[])payload.Clone();
                pending.RequestSent = true;
                pending.LastRequestSentAt = now;
                pending.RequestAttempts++;
                try
                {
                    bool DispatchCurrent()
                    {
                        LocalOperationAuthority pendingAuthority =
                            pending.LocalAuthority;
                        if (localAuthority == null || pendingAuthority == null ||
                            !ReferenceEquals(pendingAuthority.Session, requestSession) ||
                            !ReferenceEquals(localAuthority.Session, requestSession) ||
                            !SameCharacterContinuation(
                                pendingAuthority.LocalContinuation,
                                localAuthority.LocalContinuation) ||
                            !IsLocalOperationAuthorityPassiveCurrent(pendingAuthority) ||
                            !IsLocalOperationAuthorityPassiveCurrent(localAuthority) ||
                            !ReferenceEquals(pendingPersonalUse, pending))
                            return false;

                        if (!pending.RequestSent ||
                            pending.OperationId != requestOperationId ||
                            pending.BaselineRevision != requestRevision ||
                            !string.Equals(
                                pending.ItemId ?? string.Empty,
                                requestItemId,
                                StringComparison.Ordinal) ||
                            pending.RequestAttempts != previousRequestAttempts + 1 ||
                            pending.LastRequestSentAt != now ||
                            lastAcknowledgedPersonalInventoryRevision != requestRevision ||
                            payload.Length != expectedRequestPayload.Length)
                            return false;
                        for (int index = 0; index < payload.Length; index++)
                            if (payload[index] != expectedRequestPayload[index])
                                return false;
                        return IsLocalOperationAuthorityPassiveCurrent(pendingAuthority) &&
                            IsLocalOperationAuthorityPassiveCurrent(localAuthority);
                    }

                    bool AdmissionCurrent() => ScopeCurrent() && LeaseCurrent() &&
                        ReferenceEquals(SteamP2PManager.Instance, transport) &&
                        ReferenceEquals(pendingPersonalUse, pending) &&
                        localAuthority != null && pending.LocalAuthority != null &&
                        ReferenceEquals(pending.LocalAuthority.Session, requestSession) &&
                        ReferenceEquals(localAuthority.Session, requestSession) &&
                        SameCharacterContinuation(
                            pending.LocalAuthority.LocalContinuation,
                            localAuthority.LocalContinuation);

                    bool queued = requestSession != null &&
                        transport.TrySendInventorySyncToHostGuarded(
                            payload, requestSession, AdmissionCurrent,
                            DispatchCurrent);
                    if (!queued && LeaseCurrent() &&
                        ReferenceEquals(pendingPersonalUse, pending) &&
                        (lease != null ||
                         ReferenceEquals(pending.LocalAuthority, localAuthority)))
                    {
                        pending.RequestSent = wasRequestSent;
                        pending.LastRequestSentAt = previousRequestSentAt;
                        pending.RequestAttempts = previousRequestAttempts;
                        return;
                    }
                    if (queued && LeaseCurrent() &&
                        ReferenceEquals(pendingPersonalUse, pending))
                        pending.LastRetainedFailure = string.Empty;
                }
                catch (Exception ex)
                {
                    if (LeaseCurrent())
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Personal item use {pending.OperationId} " +
                            $"may have been sent and remains pending: {ex.Message}");
                    return;
                }

                if (LeaseCurrent() &&
                    ReferenceEquals(pendingPersonalUse, pending))
                    CoopMod.Logger.LogInfo(
                        "[InventorySync] Requested host approval to use personal item " +
                        $"'{pending.ItemId}' (operation={pending.OperationId}, " +
                        $"checkpoint={pending.BaselineRevision}, " +
                        $"attempt={pending.RequestAttempts})");
            }
        }

        private void TryApplyAcceptedPersonalUse(
            PendingPersonalUse pending,
            bool force,
            OperationV3Lease lease = null,
            LocalOperationInvocation localInvocation = null)
        {
            if (pending == null ||
                !ReferenceEquals(pendingPersonalUse, pending) ||
                !pending.DecisionReceived || !pending.Accepted ||
                (lease != null && localInvocation != null) ||
                (lease != null && !IsOperationV3LeaseCurrent(lease)) ||
                (lease == null && localInvocation == null))
                return;

            LocalOperationAuthority localAuthority = localInvocation?.Authority;
            bool LeaseCurrent() => lease != null
                ? IsOperationV3LeasePassiveCurrent(lease)
                : IsLocalOperationInvocationPassiveCurrent(localInvocation);
            bool ScopeCurrent() => lease != null
                ? IsOperationV3LeaseCurrent(lease)
                : IsLocalOperationInvocationCurrent(localInvocation);
            if (localInvocation != null &&
                (localAuthority?.Session?.Role != ActorOperationSessionRole.Client ||
                 !ReferenceEquals(pending.LocalAuthority, localAuthority) ||
                 !ScopeCurrent()))
                return;
            if (pending.VanillaInvocationStarted)
            {
                if (!pending.VanillaCapabilityConsumed)
                {
                    if (LeaseCurrent())
                        ReportRetainedPersonalUse(
                            pending,
                            "approved apply",
                            "vanilla never consumed the exact one-shot capability");
                    return;
                }
                if (pending.PostUseCheckpointRevision == 0U && LeaseCurrent())
                    MarkPersonalInventoryCheckpointDirty(lease, localInvocation);
                if (LeaseCurrent())
                    TrySendPersonalInventoryCheckpoint(lease, localInvocation);
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (!force && now - pending.LastApplyAttemptAt <
                    PersonalUseApplyRetrySeconds)
                return;
            if (!ScopeCurrent() || !ReferenceEquals(pendingPersonalUse, pending))
                return;
            pending.LastApplyAttemptAt = now;
            if (pending.ApplyAttempts < int.MaxValue)
                pending.ApplyAttempts++;

            ApprovedPersonalUseToken armedToken = null;
            Func<bool> acceptedTargetCurrent = null;
            try
            {
                if (!TryEnterPendingPersonalUseActor(
                        pending,
                        "approved personal-use apply",
                        lease,
                        out CharacterActorScope actorScope,
                        out SteamIdCharacterHandle actor,
                        out WorldGameObject player))
                {
                    if (LeaseCurrent())
                        ReportRetainedPersonalUse(
                            pending,
                            "approved apply",
                            "the exact acting character is temporarily unavailable");
                    return;
                }

                using (actorScope)
                {
                    Item playerData = localAuthority?.LocalPlayerData ?? player?.data;
                    List<Item> primaryItems = localAuthority?.LocalPrimaryItems ??
                        playerData?.inventory;
                    List<Item> secondaryItems = localAuthority?.LocalSecondaryItems ??
                        playerData?.secondary_inventory;
                    bool PlayerTargetCurrent() => LeaseCurrent() &&
                        ReferenceEquals(actor, lease?.LocalHandle ??
                            localAuthority?.LocalHandle) &&
                        ReferenceEquals(player, lease?.LocalPlayer ??
                            localAuthority?.LocalPlayer) &&
                        ReferenceEquals(player?.data, playerData) &&
                        playerData != null &&
                        ReferenceEquals(playerData.inventory, primaryItems) &&
                        ReferenceEquals(playerData.secondary_inventory, secondaryItems) &&
                        ReferenceEquals(pendingPersonalUse, pending);
                    acceptedTargetCurrent = PlayerTargetCurrent;

                    if (!ScopeCurrent() ||
                        !PlayerTargetCurrent())
                        return;
                    if (!TryResolvePendingPersonalItem(
                            pending,
                            player,
                            PlayerTargetCurrent,
                            out Item item,
                            out Item useFromBag) ||
                        !PlayerTargetCurrent())
                    {
                        if (PlayerTargetCurrent())
                            ReportRetainedPersonalUse(
                                pending,
                                "approved apply",
                                "the exact item/path is temporarily unavailable");
                        return;
                    }

                    bool owned = JoinerProfileManager.IsOwnedByCharacter(actor, item);
                    if (!PlayerTargetCurrent()) return;
                    if (!owned)
                    {
                        ReportRetainedPersonalUse(
                            pending,
                            "approved apply",
                            "the exact item is not currently owned by the acting character");
                        return;
                    }
                    if (approvedPersonalUseToken != null)
                    {
                        ReportRetainedPersonalUse(
                            pending,
                            "approved apply",
                            "another exact one-shot capability is still active");
                        return;
                    }
                    if (!PlayerTargetCurrent()) return;

                    armedToken = new ApprovedPersonalUseToken
                    {
                        OperationId = pending.OperationId,
                        Actor = actor,
                        Player = player,
                        IsCurrent = PlayerTargetCurrent,
                        Item = item,
                        UseFromBag = useFromBag,
                        ItemPath = pending.ItemPath,
                        UseFromBagPath = pending.UseFromBagPath,
                        EffectBubblePosition = pending.EffectBubblePosition
                    };
                    approvedPersonalUseToken = armedToken;
                    pending.VanillaInvocationStarted = true;
                    if (!PlayerTargetCurrent()) return;
                    pending.VanillaInvocationStartedAt =
                        Time.realtimeSinceStartup;
                    pending.LastRetainedFailure = string.Empty;
                    try
                    {
                        player.UseItemFromInventory(
                            item,
                            pending.EffectBubblePosition,
                            useFromBag);
                        if (!PlayerTargetCurrent()) return;
                        pending.VanillaInvocationReturned = true;
                    }
                    catch (Exception ex)
                    {
                        if (!PlayerTargetCurrent()) return;
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Host-approved personal item use " +
                            $"{pending.OperationId} threw after invocation began; " +
                            "the operation remains indeterminate and will not be " +
                            $"invoked again: {ex.Message}");
                    }

                    if (!PlayerTargetCurrent()) return;
                    pending.VanillaCapabilityConsumed = armedToken.Consumed;
                    if (!armedToken.Consumed)
                    {
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Host-approved personal item use " +
                            $"{pending.OperationId} began without consuming its " +
                            "exact one-shot capability; it will not be invoked again");
                    }
                    else if (pending.VanillaInvocationReturned)
                    {
                        CoopMod.Logger.LogInfo(
                            $"[InventorySync] Invoked host-approved personal item " +
                            $"use {pending.OperationId}: " +
                            $"item='{pending.ItemId ?? "unknown"}'");
                    }
                }
            }
            finally
            {
                if (armedToken != null &&
                    ReferenceEquals(approvedPersonalUseToken, armedToken))
                    approvedPersonalUseToken = null;

                if (acceptedTargetCurrent != null &&
                    acceptedTargetCurrent() && ScopeCurrent() &&
                    ReferenceEquals(pendingPersonalUse, pending) &&
                    pending.VanillaInvocationStarted &&
                    pending.VanillaCapabilityConsumed)
                {
                    MarkPersonalInventoryCheckpointDirty(lease, localInvocation);
                    if (LeaseCurrent() &&
                        ReferenceEquals(pendingPersonalUse, pending))
                        TrySendPersonalInventoryCheckpoint(lease, localInvocation);
                }
                if (acceptedTargetCurrent != null &&
                    acceptedTargetCurrent() && ScopeCurrent() &&
                    ReferenceEquals(pendingPersonalUse, pending))
                    RedrawInventoryUi();
            }
        }

        private bool TryConsumeApprovedPersonalUseToken(
            WorldGameObject player,
            Item item,
            Vector3? effectBubblePosition,
            Item useFromBag)
        {
            ApprovedPersonalUseToken token = approvedPersonalUseToken;
            bool TokenCurrent() => token != null &&
                (token.IsCurrent == null || IsCurrentOrUnscoped(token.IsCurrent));
            if (token == null || token.Consumed || token.OperationId == 0U ||
                token.Actor == null || !TokenCurrent() ||
                !CharacterActorScope.IsCurrentActor(token.Actor) ||
                !TokenCurrent() || !ReferenceEquals(token.Player, player) ||
                !ReferenceEquals(token.Item, item) ||
                !ReferenceEquals(token.UseFromBag, useFromBag) ||
                !NullableVector3Equals(
                    token.EffectBubblePosition,
                    effectBubblePosition) ||
                player?.data == null || token.ItemPath == null)
                return false;

            Item playerData = player.data;
            List<Item> primary = playerData?.inventory;
            List<Item> secondary = playerData?.secondary_inventory;
            bool ExactPlayerCurrent() => TokenCurrent() &&
                ReferenceEquals(player?.data, playerData) && playerData != null &&
                ReferenceEquals(playerData.inventory, primary) &&
                ReferenceEquals(playerData.secondary_inventory, secondary);
            if (!ExactPlayerCurrent() ||
                !TryResolveCharacterItemPath(
                    playerData, token.ItemPath, ExactPlayerCurrent,
                    out Item pathItem) ||
                !ExactPlayerCurrent() || !ReferenceEquals(pathItem, item))
                return false;

            if (token.UseFromBagPath == null)
            {
                if (useFromBag != null || !ExactPlayerCurrent())
                    return false;
            }
            else if (useFromBag == null ||
                     !TryResolveCharacterItemPath(
                         playerData, token.UseFromBagPath, ExactPlayerCurrent,
                         out Item pathBag) ||
                     !ExactPlayerCurrent() || !ReferenceEquals(pathBag, useFromBag) ||
                     !ContainsItemReferenceGuarded(
                         useFromBag, item, 0, ExactPlayerCurrent) ||
                     !ExactPlayerCurrent())
            {
                return false;
            }

            if (!ExactPlayerCurrent() ||
                !ReferenceEquals(approvedPersonalUseToken, token))
                return false;
            // Consume before Harmony allows vanilla. The exact token owner check
            // prevents a stale prefix from consuming or clearing its successor.
            token.Consumed = true;
            if (ReferenceEquals(approvedPersonalUseToken, token))
                approvedPersonalUseToken = null;
            return true;
        }

        private static bool NullableVector3Equals(
            Vector3? left,
            Vector3? right)
        {
            if (left.HasValue != right.HasValue)
                return false;
            return !left.HasValue || left.Value.Equals(right.Value);
        }

        private bool TryResolveChestMovePlayer(
            ChestMoveCapture capture,
            OperationV3Lease lease,
            out Item data,
            out GameSave save,
            Func<bool> continuation = null)
        {
            data = null;
            save = null;
            bool Current() => IsOperationV3LeasePassiveCurrent(lease) &&
                (continuation == null || IsCurrentOrUnscoped(continuation));
            if (capture?.Actor == null || lease == null ||
                !Current() ||
                !SameCharacterContinuation(
                    capture.Actor, lease.LocalContinuation) ||
                !ReferenceEquals(capture.PlayerSave, lease.Save) ||
                !ReferenceEquals(MainGame.me?.save, capture.PlayerSave))
                return false;

            if (!SteamIdCharacterResolver.TryResume(
                    capture.Actor,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                !Current() ||
                !ReferenceEquals(handle, lease.LocalHandle))
                return false;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out WorldGameObject player,
                    out CharacterHandleFailure _) ||
                !Current() ||
                !ReferenceEquals(player, lease.LocalPlayer) ||
                !ReferenceEquals(player?.data, capture.PlayerData))
                return false;

            Item capturedData = player.data;
            List<Item> primary = capturedData?.inventory;
            List<Item> secondary = capturedData?.secondary_inventory;
            if (capturedData == null ||
                !ReferenceEquals(primary, capture.PlayerPrimaryItems) ||
                !ReferenceEquals(secondary, capture.PlayerSecondaryItems) ||
                !Current() ||
                !ReferenceEquals(MainGame.me?.save, capture.PlayerSave) ||
                !ReferenceEquals(player?.data, capturedData) ||
                !ReferenceEquals(capturedData.inventory, primary) ||
                !ReferenceEquals(capturedData.secondary_inventory, secondary))
                return false;

            data = capturedData;
            save = capture.PlayerSave;
            return true;
        }

        private bool RestorePersonalInventoryDelta(
            ChestMoveCapture pending,
            OperationV3Lease lease,
            Func<bool> continuation = null)
        {
            if (pending?.PlayerItemsBefore == null ||
                pending.PlayerItemsAfter == null ||
                pending.PlayerEquippedItemsBefore == null ||
                pending.PlayerEquippedItemsAfter == null ||
                lease == null || !IsOperationV3LeaseCurrent(lease) ||
                !TryResolveChestMovePlayer(
                    pending, lease, out Item playerData, out GameSave save,
                    continuation))
                return false;

            List<Item> primary = playerData.inventory;
            List<Item> secondary = playerData.secondary_inventory;
            string[] equipped = save.equipped_items;
            bool TargetCurrent() => IsOperationV3LeasePassiveCurrent(lease) &&
                (continuation == null || IsCurrentOrUnscoped(continuation)) &&
                ReferenceEquals(MainGame.me?.save, save) &&
                ReferenceEquals(save.equipped_items, equipped) &&
                ReferenceEquals(lease.LocalPlayer?.data, playerData) &&
                ReferenceEquals(playerData.inventory, primary) &&
                ReferenceEquals(playerData.secondary_inventory, secondary) &&
                ReferenceEquals(pending.PlayerData, playerData) &&
                ReferenceEquals(pending.PlayerPrimaryItems, primary) &&
                ReferenceEquals(pending.PlayerSecondaryItems, secondary) &&
                ReferenceEquals(pending.PlayerEquippedArray, equipped);
            if (!TargetCurrent() || primary == null || secondary == null)
                return false;

            int expected = 0;
            if (!pending.NestedItemMove)
            {
                int optimisticCountDelta = GetCapturedPersonalItemCount(
                        pending.PlayerItemsAfter, pending.ItemId) -
                    GetCapturedPersonalItemCount(
                        pending.PlayerItemsBefore, pending.ItemId);
                if (optimisticCountDelta == 0 && pending.RequestedCount > 0)
                    optimisticCountDelta = pending.RequestedToChest
                        ? -pending.RequestedCount
                        : pending.RequestedCount;

                int currentBefore = playerData.GetTotalCount(pending.ItemId, true);
                if (!TargetCurrent() || !IsOperationV3LeaseCurrent(lease) ||
                    !TargetCurrent())
                    return false;
                long expectedLong = (long)currentBefore - optimisticCountDelta;
                expected = expectedLong <= 0L
                    ? 0
                    : expectedLong >= int.MaxValue
                        ? int.MaxValue
                        : (int)expectedLong;
            }

            object applyScope = BeginRemoteApplyScope(lease);
            if (applyScope == null)
                return false;
            if (!TargetCurrent())
            {
                // Close the scope before leaving: a scope left open kept
                // isApplyingRemote true, which stopped every later inventory
                // send from this player for the rest of the session.
                EndRemoteApplyScope(applyScope);
                return false;
            }
            bool restored;
            try
            {
                restored = pending.NestedItemMove
                    ? RestoreNestedPersonalItemByExactIdentity(
                        pending, playerData, TargetCurrent)
                    : ReversePersonalItemDeltaGuarded(
                        playerData,
                        pending.PlayerItemsBefore,
                        pending.PlayerItemsAfter,
                        TargetCurrent);
                if (!restored || !TargetCurrent())
                    return false;

                if (!ReverseEquippedItemDeltaGuarded(
                        save,
                        pending.PlayerEquippedItemsBefore,
                        pending.PlayerEquippedItemsAfter,
                        equipped,
                        TargetCurrent) || !TargetCurrent())
                    return false;

                if (!pending.NestedItemMove)
                {
                    int afterReferenceRollback = playerData.GetTotalCount(
                        pending.ItemId, true);
                    if (!TargetCurrent())
                        return false;
                    if (afterReferenceRollback != expected)
                    {
                        int delta = Math.Abs(afterReferenceRollback - expected);
                        bool operationReturned;
                        if (afterReferenceRollback > expected)
                        {
                            operationReturned = playerData.RemoveItem(
                                pending.ItemId, delta, null);
                        }
                        else
                        {
                            if (!TryDeserializeCampaignItemForTarget(
                                    pending.ItemJson,
                                    pending.Chest,
                                    rootSecondaryCarried: false,
                                    emptyCreatesDefaultItem: false,
                                    TargetCurrent,
                                    out Item restoredItem,
                                    out string _ ) ||
                                restoredItem == null || restoredItem.IsEmpty() ||
                                !TargetCurrent() ||
                                !string.Equals(
                                    restoredItem.id,
                                    pending.ItemId,
                                    StringComparison.Ordinal))
                                return false;
                            restoredItem.value = delta;
                            restoredItem.equipped_as =
                                ItemDefinition.EquipmentType.None;
                            if (!TargetCurrent()) return false;
                            operationReturned = playerData.AddItem(
                                restoredItem, true);
                        }

                        // Native Add/Remove may call back internally. A retired
                        // operation never inspects or writes a successor target.
                        if (!TargetCurrent())
                            return false;
                        int verifiedCount = playerData.GetTotalCount(
                            pending.ItemId, true);
                        if (!TargetCurrent() || verifiedCount != expected)
                            return false;
                        if (!operationReturned && !TargetCurrent())
                            return false;
                    }
                }
                restored = true;
            }
            finally
            {
                EndRemoteApplyScope(applyScope);
            }

            if (!restored || !TargetCurrent())
                return false;
            try
            {
                RedrawInventoryUi();
                if (!TargetCurrent()) return false;
                pending.Gui?.player_panel?.Redraw();
                if (!TargetCurrent()) return false;
                TooltipsManager.Redraw();
                if (!TargetCurrent()) return false;
            }
            catch (Exception)
            {
                if (!TargetCurrent()) return false;
                // The local inventory rollback is already measured. UI refresh
                // can be retried by normal UI work and is not a state receipt.
            }

            JoinerProfileManager.NotifyPersonalInventoryChanged(
                "chest move delta rollback");
            return TargetCurrent();
        }

        private static bool TryReservePersonalChestRollback(
            ChestMoveCapture pending)
        {
            if (pending == null || pending.ResultRollbackStarted ||
                pending.ResultRollbackApplied)
                return false;

            // Reserve on the exact pending receipt before any callback-capable
            // personal inventory work. An ambiguous or interrupted rollback is
            // retained rather than replayed against a possibly changed target.
            pending.ResultRollbackStarted = true;
            return true;
        }

        // A selected nested item is one indivisible tree. Reverse the exact
        // captured reference between the two lists in its move plan. If that
        // reference has disappeared, its lineage is unknown: an identical
        // same-id sibling or an item moved to another chest is not evidence
        // that it is safe to remove or recreate anything.
        private static bool RestoreNestedPersonalItemByExactIdentity(
            ChestMoveCapture pending,
            Item playerData,
            Func<bool> isCurrent)
        {
            NestedChestItemMovePlan plan = pending?.NestedMovePlan;
            Item selected = pending?.SelectedItem;
            if (pending == null || !pending.NestedItemMove || plan == null ||
                selected == null || !ReferenceEquals(plan.Item, selected) ||
                plan.ToChest != pending.RequestedToChest ||
                plan.Count <= 0 || plan.Count != pending.RequestedCount ||
                plan.Count != selected.value ||
                !IsCampaignChestItemTreeDocument(pending.ItemJson) ||
                playerData == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            Item personalRoot = plan.ToChest
                ? plan.SourceRoot
                : plan.DestinationRoot;
            Item chestRoot = plan.ToChest
                ? plan.DestinationRoot
                : plan.SourceRoot;
            if (!ReferenceEquals(personalRoot, playerData) ||
                !ReferenceEquals(chestRoot, pending.Chest?.data) ||
                !IsNativeCampaignChestItemTreeTarget(
                    pending.Chest, isCurrent) ||
                !TryCampaignTreeMatches(selected, pending.ItemJson, isCurrent) ||
                !IsNestedMoveOwnerListCurrent(
                    plan.SourceRoot, plan.SourceOwner,
                    plan.SourceList, isCurrent) ||
                !IsNestedMoveOwnerListCurrent(
                    plan.DestinationRoot, plan.DestinationOwner,
                    plan.DestinationList, isCurrent))
                return false;

            if (!TryFindExactReferenceIndex(
                    plan.SourceList, selected, isCurrent,
                    out int sourceIndex) ||
                !TryFindExactReferenceIndex(
                    plan.DestinationList, selected, isCurrent,
                    out int destinationIndex) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            if (sourceIndex >= 0 && destinationIndex >= 0)
                return false;
            if (sourceIndex < 0 && destinationIndex < 0)
                return false;
            if (sourceIndex >= 0)
            {
                // An exact prior reversal is idempotent; never remove a
                // same-id object just to make counts match.
                return TryCampaignTreeMatches(selected, pending.ItemJson, isCurrent) &&
                    IsNestedMoveOwnerListCurrent(
                        plan.SourceRoot, plan.SourceOwner,
                        plan.SourceList, isCurrent) &&
                    sourceIndex < plan.SourceList.Count &&
                    ReferenceEquals(plan.SourceList[sourceIndex], selected) &&
                    IsCurrentOrUnscoped(isCurrent);
            }

            int sourceCapacity = plan.SourceOwner?.inventory_size ?? 0;
            if (destinationIndex < 0 || plan.SourceIndex < 0 ||
                plan.SourceIndex > plan.SourceList.Count ||
                plan.SourceList.Count >= sourceCapacity ||
                !TryCampaignTreeMatches(selected, pending.ItemJson, isCurrent) ||
                !IsNestedMoveOwnerListCurrent(
                    plan.SourceRoot, plan.SourceOwner,
                    plan.SourceList, isCurrent) ||
                !IsNestedMoveOwnerListCurrent(
                    plan.DestinationRoot, plan.DestinationOwner,
                    plan.DestinationList, isCurrent) ||
                destinationIndex >= plan.DestinationList.Count ||
                !ReferenceEquals(plan.DestinationList[destinationIndex], selected) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            // No callback-capable operation runs between these final checks
            // and the paired list mutation. Return the same Item instance to
            // the exact captured source slot.
            plan.DestinationList.RemoveAt(destinationIndex);
            plan.SourceList.Insert(plan.SourceIndex, selected);
            return IsCurrentOrUnscoped(isCurrent) &&
                plan.SourceIndex < plan.SourceList.Count &&
                ReferenceEquals(plan.SourceList[plan.SourceIndex], selected) &&
                !plan.DestinationList.Contains(selected);
        }

        private static bool TryCampaignTreeMatches(
            Item item, string expectedJson, Func<bool> isCurrent)
        {
            return item != null && IsCurrentOrUnscoped(isCurrent) &&
                BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                    item, () => true, out string actualJson, out string _) &&
                string.Equals(actualJson, expectedJson, StringComparison.Ordinal) &&
                IsCurrentOrUnscoped(isCurrent);
        }

        private static bool IsNestedMoveOwnerListCurrent(
            Item root, Item owner, List<Item> items, Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || root == null ||
                owner == null || items == null)
                return false;
            bool ownerCurrent = ReferenceEquals(root, owner) ||
                ContainsItemReferenceGuarded(root, owner, 0, isCurrent);
            return ownerCurrent && IsCurrentOrUnscoped(isCurrent) &&
                (ReferenceEquals(owner.inventory, items) ||
                 ReferenceEquals(owner.secondary_inventory, items)) &&
                IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryFindExactReferenceIndex(
            List<Item> items, Item selected, Func<bool> isCurrent,
            out int index)
        {
            index = -1;
            if (items == null || selected == null ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                if (!ReferenceEquals(items[i], selected)) continue;
                if (index >= 0) return false;
                index = i;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static int GetCapturedPersonalItemCount(
            List<PersonalItemState> states,
            string itemId)
        {
            if (states == null || string.IsNullOrEmpty(itemId))
                return 0;
            long total = 0L;
            for (int i = 0; i < states.Count; i++)
            {
                PersonalItemState state = states[i];
                if (state != null && state.Value > 0 &&
                    string.Equals(state.ItemId, itemId, StringComparison.Ordinal))
                    total += state.Value;
            }
            return total >= int.MaxValue ? int.MaxValue : (int)total;
        }

        private static bool ReversePersonalItemDeltaGuarded(
            Item playerData,
            List<PersonalItemState> before,
            List<PersonalItemState> after,
            Func<bool> isCurrent)
        {
            // Fail closed: IsCurrentOrUnscoped treats a missing predicate as
            // unscoped, so the rollback itself must refuse one before any write.
            if (isCurrent == null)
                return false;
            for (int i = 0; i < before.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                PersonalItemState beforeState = before[i];
                PersonalItemState afterState = FindPersonalItemStateByReference(
                    after, beforeState.Reference);
                if (!TryFindCurrentPersonalItem(
                        playerData,
                        beforeState.Reference,
                        isCurrent,
                        out Item current,
                        out List<Item> currentOwner) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;

                if (afterState == null)
                {
                    if (current != null || HasRemovedPersonalAncestor(
                            beforeState, before, after))
                        continue;
                    if (!TryDeserializePersonalItemDocumentGuarded(
                            beforeState.Json,
                            isCurrent,
                            out Item restored,
                            out string _) || restored == null ||
                        !IsCurrentOrUnscoped(isCurrent))
                        return false;
                    Item parent = ResolveCurrentPersonalParentGuarded(
                        playerData, beforeState.ParentReference, isCurrent);
                    if (parent == null || !IsCurrentOrUnscoped(isCurrent))
                        return false;
                    List<Item> destination = beforeState.InSecondaryInventory
                        ? parent.secondary_inventory
                        : parent.inventory;
                    if (destination == null)
                    {
                        destination = new List<Item>();
                        if (beforeState.InSecondaryInventory)
                            parent.secondary_inventory = destination;
                        else
                            parent.inventory = destination;
                    }
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                    destination.Add(restored);
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                    continue;
                }

                if (current == null) continue;
                int valueDelta = afterState.Value - beforeState.Value;
                if (valueDelta != 0)
                {
                    long value = (long)current.value - valueDelta;
                    if (value <= 0L)
                    {
                        currentOwner?.Remove(current);
                    }
                    else
                    {
                        current.value = value > int.MaxValue
                            ? int.MaxValue
                            : (int)value;
                    }
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                }
                if (beforeState.EquippedAs != afterState.EquippedAs &&
                    current.equipped_as == afterState.EquippedAs)
                {
                    current.equipped_as = beforeState.EquippedAs;
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                }
            }

            for (int i = 0; i < after.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                PersonalItemState afterState = after[i];
                if (FindPersonalItemStateByReference(
                        before, afterState.Reference) != null ||
                    HasAddedPersonalAncestor(afterState, before, after))
                    continue;
                if (!TryFindCurrentPersonalItem(
                        playerData,
                        afterState.Reference,
                        isCurrent,
                        out Item current,
                        out List<Item> owner) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (current == null) continue;
                long value = (long)current.value - afterState.Value;
                if (value <= 0L)
                    owner?.Remove(current);
                else
                    current.value = value > int.MaxValue
                        ? int.MaxValue
                        : (int)value;
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool ReverseEquippedItemDeltaGuarded(
            GameSave save,
            string[] before,
            string[] after,
            string[] expectedArray,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(save?.equipped_items, expectedArray) ||
                expectedArray == null)
                return false;
            int slotCount = Math.Min(
                expectedArray.Length,
                Math.Min(before.Length, after.Length));
            for (int i = 0; i < slotCount; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(save.equipped_items, expectedArray))
                    return false;
                if (!string.Equals(before[i], after[i], StringComparison.Ordinal) &&
                    string.Equals(expectedArray[i], after[i], StringComparison.Ordinal))
                    expectedArray[i] = before[i];
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
            }
            return IsCurrentOrUnscoped(isCurrent) &&
                ReferenceEquals(save.equipped_items, expectedArray);
        }

        private static PersonalItemState FindPersonalItemStateByReference(
            List<PersonalItemState> states,
            Item reference)
        {
            if (states == null) return null;
            for (int i = 0; i < states.Count; i++)
                if (ReferenceEquals(states[i]?.Reference, reference))
                    return states[i];
            return null;
        }

        private static bool HasRemovedPersonalAncestor(
            PersonalItemState state,
            List<PersonalItemState> before,
            List<PersonalItemState> after)
        {
            Item parent = state?.ParentReference;
            for (int depth = 0; parent != null && depth <= 8; depth++)
            {
                PersonalItemState parentBefore =
                    FindPersonalItemStateByReference(before, parent);
                if (parentBefore == null) return false;
                if (FindPersonalItemStateByReference(after, parent) == null)
                    return true;
                parent = parentBefore.ParentReference;
            }
            return false;
        }

        private static bool HasAddedPersonalAncestor(
            PersonalItemState state,
            List<PersonalItemState> before,
            List<PersonalItemState> after)
        {
            Item parent = state?.ParentReference;
            for (int depth = 0; parent != null && depth <= 8; depth++)
            {
                PersonalItemState parentAfter =
                    FindPersonalItemStateByReference(after, parent);
                if (parentAfter == null) return false;
                if (FindPersonalItemStateByReference(before, parent) == null)
                    return true;
                parent = parentAfter.ParentReference;
            }
            return false;
        }

        private static bool TryFindCurrentPersonalItem(
            Item root,
            Item reference,
            Func<bool> isCurrent,
            out Item found,
            out List<Item> owner)
        {
            found = null;
            owner = null;
            var visited = new HashSet<Item>(PersonalItemReferenceComparer.Instance);
            return TryFindCurrentPersonalItemRecursive(
                root, reference, isCurrent, visited, 0, out found, out owner);
        }

        private static bool TryFindCurrentPersonalItemRecursive(
            Item parent,
            Item reference,
            Func<bool> isCurrent,
            HashSet<Item> visited,
            int depth,
            out Item found,
            out List<Item> owner)
        {
            found = null;
            owner = null;
            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            if (parent == null || depth > 12 || !visited.Add(parent))
                return true;

            List<Item> primary = parent.inventory;
            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            if (!TryFindInPersonalList(
                    primary, reference, isCurrent, visited, depth + 1,
                    out found, out owner) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(parent.inventory, primary))
                return false;
            if (found != null) return true;

            List<Item> secondary = parent.secondary_inventory;
            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            if (!TryFindInPersonalList(
                    secondary, reference, isCurrent, visited, depth + 1,
                    out found, out owner) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(parent.secondary_inventory, secondary))
                return false;
            return true;
        }

        private static bool TryFindInPersonalList(
            List<Item> items,
            Item reference,
            Func<bool> isCurrent,
            HashSet<Item> visited,
            int depth,
            out Item found,
            out List<Item> owner)
        {
            found = null;
            owner = null;
            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            if (items == null) return true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item child = items[i];
                if (ReferenceEquals(child, reference))
                {
                    found = child;
                    owner = items;
                    return true;
                }
                if (!TryFindCurrentPersonalItemRecursive(
                        child, reference, isCurrent, visited, depth,
                        out found, out owner) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (found != null) return true;
            }
            return true;
        }

        private static Item ResolveCurrentPersonalParentGuarded(
            Item root,
            Item capturedParent,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent)) return null;
            if (ReferenceEquals(root, capturedParent)) return root;
            return TryFindCurrentPersonalItem(
                    root, capturedParent, isCurrent,
                    out Item found, out List<Item> _) &&
                IsCurrentOrUnscoped(isCurrent)
                ? found
                : null;
        }

        private sealed class PersonalItemReferenceComparer :
            IEqualityComparer<Item>
        {
            internal static readonly PersonalItemReferenceComparer Instance =
                new PersonalItemReferenceComparer();
            public bool Equals(Item left, Item right) =>
                ReferenceEquals(left, right);
            public int GetHashCode(Item value) =>
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private void ClearPendingPersonalUse(
            PendingPersonalUse expected,
            string reason,
            OperationV3Lease lease = null)
        {
            if (expected == null ||
                !ReferenceEquals(pendingPersonalUse, expected) ||
                (lease != null && !IsOperationV3LeaseCurrent(lease)) ||
                !ReferenceEquals(pendingPersonalUse, expected) ||
                (lease != null && !IsOperationV3LeasePassiveCurrent(lease)) ||
                !ReferenceEquals(pendingPersonalUse, expected))
                return;

            if (approvedPersonalUseToken != null &&
                approvedPersonalUseToken.OperationId == expected.OperationId)
                approvedPersonalUseToken = null;
            pendingPersonalUse = null;
            if (lease == null || IsOperationV3LeasePassiveCurrent(lease))
            {
                CoopMod.Logger.LogInfo(
                    $"[InventorySync] Cleared personal item use " +
                    $"{expected.OperationId}: {reason}");
                if (lease == null || IsOperationV3LeasePassiveCurrent(lease))
                    RedrawInventoryUi();
            }
        }

        private static void ReportRetainedPersonalUse(
            PendingPersonalUse pending,
            string boundary,
            string reason)
        {
            if (pending == null)
                return;
            string diagnostic = (boundary ?? string.Empty) + ":" +
                (reason ?? string.Empty);
            if (string.Equals(
                    pending.LastRetainedFailure,
                    diagnostic,
                    StringComparison.Ordinal))
                return;
            pending.LastRetainedFailure = diagnostic;
            CoopMod.Logger.LogWarning(
                $"[InventorySync] Retained personal item use " +
                $"{pending.OperationId} at {boundary}: {reason}");
        }
    }
}
