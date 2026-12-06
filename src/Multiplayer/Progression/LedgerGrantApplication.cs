using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The decision around applying one campaign-ledger grant event to the local
    /// character. The event's reward is applied by the catalogue's own grant leaf,
    /// which keeps the character's per-grant receipt; this decides only whether the
    /// leaf runs and whether its result counts as a delivery.
    /// <para>
    /// A character that already holds the grant's receipt keeps what it has and the
    /// leaf is not run, so the legacy delivery path and the ledger path can never give
    /// one item twice. Otherwise the leaf runs once for exactly this grant, and the
    /// outcome is a success only when the character then holds the receipt with the
    /// fence still current; anything else (no room, a lost fence, a throw inside the
    /// leaf) is unresolved and never reported as delivered.
    /// </para>
    /// <para>
    /// Only a receipt proves delivery. Holding copies of the item never does, so a
    /// character that lacks every receipt of the event gets the full recorded count
    /// from the leaf however many copies it already holds.
    /// </para>
    /// </summary>
    internal static class LedgerGrantApplication
    {
        /// <summary>
        /// Applies one event. <paramref name="adoptingReceiptIds"/> are the other
        /// receipts whose presence means this reward was already delivered to the
        /// character under another description: the starter source's pre-unit
        /// aggregate receipt (a character that holds it received that reward under
        /// the legacy full allocation) and the other receipt of the one shared Gerry
        /// shovel. The event's own receipt is adopted from any of them and the leaf
        /// never runs.
        /// </summary>
        internal static bool TryApply(Item personal, string receiptId, string itemId, int count,
            Func<bool> isCurrent, Action<StoryCatalogPersonalItemGrant> applyLeaf,
            IReadOnlyList<string> adoptingReceiptIds = null)
        {
            if (personal == null || string.IsNullOrEmpty(receiptId) || string.IsNullOrEmpty(itemId) ||
                count < 1 || isCurrent == null || applyLeaf == null || !IsCurrent(isCurrent))
                return false;
            if (personal.GetParam(receiptId, 0f) >= 0.5f)
                return true;
            if (HoldsAnyReceipt(personal, adoptingReceiptIds))
            {
                if (!IsCurrent(isCurrent)) return false;
                personal.SetParam(receiptId, 1f);
                return IsCurrent(isCurrent);
            }

            applyLeaf(new StoryCatalogPersonalItemGrant
            {
                itemId = itemId,
                count = count,
                receiptId = receiptId
            });
            return IsCurrent(isCurrent) && personal.GetParam(receiptId, 0f) >= 0.5f;
        }

        /// <summary>
        /// True when the character holds at least one of the named receipts. Empty
        /// ids are ignored; a missing character or list holds none.
        /// </summary>
        internal static bool HoldsAnyReceipt(Item personal, IReadOnlyList<string> receiptIds)
        {
            if (personal == null || receiptIds == null) return false;
            for (int i = 0; i < receiptIds.Count; i++)
            {
                string id = receiptIds[i];
                if (!string.IsNullOrEmpty(id) && personal.GetParam(id, 0f) >= 0.5f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The other receipts whose presence means an event's reward was already
        /// delivered to this character, so the event's own receipt is taken over and
        /// no item is given: a starter unit's pre-unit aggregate receipt, and, for the
        /// one shared Gerry shovel, the other receipt of that shovel as far as it
        /// proves delivery (see <see cref="SharedGerryShovelGrantPolicy.TryGetProofReceipt"/>:
        /// the catalogued receipt counts for the adapter's event only while the
        /// character holds a shovel). An unrelated receipt has none.
        /// </summary>
        internal static IReadOnlyList<string> GetEquivalentReceipts(Item personal, string producerKey,
            string receiptId)
        {
            var equivalent = new List<string>(2);
            if (!string.IsNullOrEmpty(producerKey) &&
                StoryQuestItemPolicy.TryGetStarterAggregateReceiptId(receiptId,
                    out string aggregateReceiptId))
                equivalent.Add(aggregateReceiptId);
            if (SharedGerryShovelGrantPolicy.TryGetProofReceipt(receiptId,
                    () => HoldsItem(personal, SharedGerryShovelGrantPolicy.ItemId),
                    out string proofReceiptId))
                equivalent.Add(proofReceiptId);
            return equivalent;
        }

        /// <summary>
        /// True when the shared shovel's other receipt proves that this grant receipt's
        /// shovel was delivered (the legacy grant leaf's form of
        /// <see cref="GetEquivalentReceipts"/>, which has no producer key).
        /// </summary>
        internal static bool HoldsShovelProofReceipt(Item personal, string receiptId)
        {
            return personal != null &&
                SharedGerryShovelGrantPolicy.TryGetProofReceipt(receiptId,
                    () => HoldsItem(personal, SharedGerryShovelGrantPolicy.ItemId),
                    out string proofReceiptId) &&
                personal.GetParam(proofReceiptId, 0f) >= 0.5f;
        }

        /// <summary>
        /// True when the character holds the item in its inventory, its toolbelt (the
        /// secondary inventory, where an auto-equipped tool lives) or a bag, to the
        /// same depth <c>CombatSync</c> reads for the shovel adapter.
        /// </summary>
        internal static bool HoldsItem(Item personal, string itemId)
        {
            if (personal == null || string.IsNullOrEmpty(itemId)) return false;
            return HoldsItem(personal.inventory, itemId, 0) ||
                HoldsItem(personal.secondary_inventory, itemId, 0);
        }

        private static bool HoldsItem(List<Item> items, string itemId, int depth)
        {
            if (items == null || depth > 4) return false;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null) continue;
                if (item.value > 0 && string.Equals(item.id, itemId, StringComparison.Ordinal))
                    return true;
                if (HoldsItem(item.inventory, itemId, depth + 1) ||
                    HoldsItem(item.secondary_inventory, itemId, depth + 1))
                    return true;
            }
            return false;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Whether the running game was opened from a typed campaign checkpoint save, kept
    /// for the exact game, save and slot objects it was read for. Only a positive answer
    /// is kept: a legacy answer is cheap to read again, and a failed read must not make a
    /// typed game look legacy for the rest of its life.
    /// </summary>
    internal sealed class TypedCampaignAnswer
    {
        private object game;
        private object save;
        private object slot;

        /// <summary>The evidence rule: the slot has a discovery receipt that names a record.</summary>
        internal static bool IsTypedSlot(bool receiptFound, object receiptRecord)
        {
            return receiptFound && receiptRecord != null;
        }

        /// <summary>
        /// <paramref name="readEvidence"/> reads the slot's receipt and is asked only when
        /// the three identities are all present and not already known to be typed. A throw
        /// answers false and keeps nothing.
        /// </summary>
        internal bool Evaluate(object currentGame, object currentSave, object currentSlot,
            Func<bool> readEvidence)
        {
            if (currentGame == null || currentSave == null || currentSlot == null ||
                readEvidence == null)
                return false;
            if (ReferenceEquals(game, currentGame) && ReferenceEquals(save, currentSave) &&
                ReferenceEquals(slot, currentSlot))
                return true;
            bool typed;
            try { typed = readEvidence(); }
            catch (Exception) { return false; }
            if (!typed) return false;
            game = currentGame;
            save = currentSave;
            slot = currentSlot;
            return true;
        }

        internal void Reset()
        {
            game = null;
            save = null;
            slot = null;
        }
    }

    /// <summary>What one catalogued personal grant needs from one character.</summary>
    internal enum PersonalGrantAllocationOutcome
    {
        /// <summary>The character holds the grant's receipt: nothing to do.</summary>
        ReceiptHeld,
        /// <summary>
        /// A typed campaign and the character holds the other receipt of the same
        /// reward: the grant's own receipt is adopted and no item is given.
        /// </summary>
        AdoptAliasReceipt,
        /// <summary>The character is owed the grant: give items up to the required total.</summary>
        Allocate
    }

    /// <summary>
    /// The allocation rule of the catalogued personal item grants, apart from the
    /// game: whether a grant is still owed to a character and how many copies the
    /// character must hold once it has been given.
    /// <para>
    /// The catch-up amount (<c>Math.Max(held, count)</c>) counts copies the character
    /// already holds as part of the grant, which is right when the native script has
    /// just given it to this character or for a legacy profile that predates the
    /// receipts. The full amount (<c>held + count</c>) is the rule wherever holding
    /// copies must not count as delivery: a live transition, and every reconcile of a
    /// game opened from a typed campaign checkpoint, where only the receipt proves
    /// delivery.
    /// </para>
    /// </summary>
    internal static class PersonalGrantAllocationRule
    {
        /// <summary>
        /// <paramref name="aliasReceiptHeld"/> counts only in a typed campaign. A
        /// legacy character keeps today's rule: its own receipt, then the catch-up
        /// amount or the full amount the caller asked for.
        /// </summary>
        internal static PersonalGrantAllocationOutcome Decide(bool receiptHeld,
            bool aliasReceiptHeld, bool typedCampaign, bool fullAllocation, int held, int count,
            out int required)
        {
            required = 0;
            if (receiptHeld)
                return PersonalGrantAllocationOutcome.ReceiptHeld;
            if (typedCampaign && aliasReceiptHeld)
                return PersonalGrantAllocationOutcome.AdoptAliasReceipt;
            if (held < 0) held = 0;
            if (count < 0) count = 0;
            required = fullAllocation ? held + count : Math.Max(held, count);
            return PersonalGrantAllocationOutcome.Allocate;
        }
    }
}
