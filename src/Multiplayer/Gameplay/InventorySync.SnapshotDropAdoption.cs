using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using InventoryDropEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.DropEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Kept in a narrow partial, next to its pure rule, so the boundary
        // suite executes the same selection as the full-snapshot apply.
        // No write to registration, position or zone happens here: a drop is
        // only read. The one read that is not free of writes is the document's
        // (HoldsSnapshotDropDocument runs the native serializer, which updates
        // its derived cache fields on the drop's Item). ApplyDrops rechecks the
        // one drop it is handed at its own write site.

        /// <summary>
        /// The first local drop, in list order, that is proven to be the saved
        /// record a full-snapshot row names, or null when none is.
        /// <paramref name="isCandidate"/> only says which drops may stand for
        /// the row at all (see FindMatchingExistingDrop); which one is proven
        /// to be the row's record is decided here. Two drops that both pass
        /// are the same record at the same place, so neither list order nor
        /// the order of the rows can pair a row with a drop that is not its
        /// record.
        /// </summary>
        private static DropResGameObject FindProvenExistingDrop(
            List<DropResGameObject> existingDrops,
            Func<DropResGameObject, bool> isCandidate,
            InventoryDropEntry entry)
        {
            for (int i = 0; i < existingDrops.Count; i++)
            {
                DropResGameObject candidate = existingDrops[i];
                if (!isCandidate(candidate)) continue;

                SnapshotDropTakeFacts facts = ReadSnapshotDropTakeFacts(
                    candidate, CombatSync.Instance?.GetKnownDropNetId(candidate), entry);
                if (SnapshotDropTakeRule.Decide(facts,
                        () => HoldsSnapshotDropDocument(candidate.res, entry.ItemJson)) ==
                    SnapshotDropTakeVerdict.Exact)
                    return candidate;
            }

            return null;
        }

        // Where the drop stands, which name owns it, and whether the row has a
        // name at all. Reads only.
        private static SnapshotDropTakeFacts ReadSnapshotDropTakeFacts(
            DropResGameObject candidate,
            string knownNetId,
            InventoryDropEntry entry)
        {
            return new SnapshotDropTakeFacts
            {
                RowNamesAnId = !string.IsNullOrEmpty(entry.NetId),
                BoundUnderAnotherName = SnapshotDropTakeRule.IsBoundUnderAnotherName(
                    knownNetId, entry.NetId),
                AtRowPosition = SameExactVector3Bits(
                    candidate.transform.position, ToUnityVector3(entry.Position)),
                InRowZone = string.Equals(
                    candidate.zone_id ?? string.Empty, entry.ZoneId ?? string.Empty,
                    StringComparison.Ordinal)
            };
        }

        // The drop's own document, serialized exactly as the sender serialized
        // the row. An item the native item JSON cannot carry (a drop withheld
        // from every table) is refused by the serializer, so it is never
        // proven. The serializer touches only its derived serialization
        // caches, never the item's state.
        private static bool HoldsSnapshotDropDocument(Item item, string itemJson) =>
            itemJson != null &&
            NativeItemStateBoundary.TrySerialize(
                item, ItemOwnershipContext.CampaignWorldState, out string json, out _) &&
            string.Equals(json, itemJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where one local drop stands next to the full-snapshot row it may be
    /// adopted for. The row's document is read separately and only of a drop
    /// that already stands at the row's place.
    /// </summary>
    internal struct SnapshotDropTakeFacts
    {
        /// <summary>
        /// The row names an id. A row that names none has nothing to bind a
        /// drop to and proves nothing, so it adopts no drop at all.
        /// </summary>
        internal bool RowNamesAnId;

        /// <summary>
        /// The drop is registered under a name and the row names another one.
        /// That drop is the other name's.
        /// </summary>
        internal bool BoundUnderAnotherName;

        /// <summary>
        /// The drop's position equals the row's bit for bit, not merely within
        /// the epsilon Unity's Vector3 equality allows.
        /// </summary>
        internal bool AtRowPosition;

        /// <summary>The drop's zone equals the row's.</summary>
        internal bool InRowZone;
    }

    /// <summary>Whether one local drop may be adopted for a full-snapshot row.</summary>
    internal enum SnapshotDropTakeVerdict : byte
    {
        /// <summary>
        /// Not proven to be the row's record. The row creates its own replica
        /// and the drop is left alone. The zero value, so facts that were never
        /// read never adopt.
        /// </summary>
        Refuse = 0,

        /// <summary>The drop is the saved record the row names: adopt it.</summary>
        Exact = 1
    }

    /// <summary>
    /// Pure rule for the existing drop a full-snapshot row may adopt when no
    /// drop is bound under the row's name. A saved drop record is a position,
    /// a zone and an item document, and a drop is adopted only when it is that
    /// record exactly: it lies at the row's position, in its zone, and holds
    /// the row's document. The nearest drop of the same kind is a different
    /// drop. Two alchemy bags of one kind and count can hold gold and silver,
    /// so kind and count say nothing about which one the row names, and a
    /// single row would otherwise take whichever bag is nearest while a later
    /// row finds it already taken. A drop another name is bound to is that
    /// name's drop and is never taken, whatever and wherever it is. A row that
    /// names no id adopts nothing: there is no name to bind a drop to, and the
    /// name test is off for it, so it could otherwise take a drop that is
    /// another name's.
    /// </summary>
    internal static class SnapshotDropTakeRule
    {
        // The same test the candidate filter in InventorySync.cs makes, so the
        // rule holds on its own: a drop is another name's when it and the row
        // both name an id and the ids differ.
        internal static bool IsBoundUnderAnotherName(string knownNetId, string incomingNetId) =>
            !string.IsNullOrEmpty(incomingNetId) && !string.IsNullOrEmpty(knownNetId) &&
            !string.Equals(incomingNetId, knownNetId, StringComparison.Ordinal);

        /// <summary>
        /// <paramref name="sameDocument"/> reads the drop's own document. It is
        /// asked only of a drop that already stands at the row's place, so a
        /// drop elsewhere is never serialized.
        /// </summary>
        internal static SnapshotDropTakeVerdict Decide(
            SnapshotDropTakeFacts facts,
            Func<bool> sameDocument)
        {
            if (!facts.RowNamesAnId ||
                facts.BoundUnderAnotherName || !facts.AtRowPosition || !facts.InRowZone)
                return SnapshotDropTakeVerdict.Refuse;
            return sameDocument()
                ? SnapshotDropTakeVerdict.Exact
                : SnapshotDropTakeVerdict.Refuse;
        }
    }
}
