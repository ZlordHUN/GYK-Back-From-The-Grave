namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The one shared progression tool the co-op adapter grants every campaign
    /// character: the Gerry cemetery shovel. The campaign grant ledger records one
    /// immutable event for it, and the event's occurrence key is the same native
    /// per-character receipt the adapter already writes. A character that received,
    /// adopted or consumed the shovel therefore never gets a second copy: the ledger
    /// adopts the held receipt, and the adapter adopts a held item.
    /// <para>
    /// The values are constants only. Recording and delivery stay in
    /// <see cref="StoryGrantLedger"/> and the native grant stays in the drop adapter.
    /// </para>
    /// <para>
    /// The same single shovel has a second catalogued description: the success of
    /// the cemetery quest grants <c>shovel_0</c> once to every character under the
    /// receipt <see cref="CatalogReceiptId"/>. Both come from one event of Gerry's
    /// <c>tutor_cemetery</c> script (the same script sets the cemetery wait to 0,
    /// which succeeds that quest, and drops one <c>shovel_0</c> on the ground), so a
    /// character that holds either receipt already received or was owed the shovel.
    /// In a typed campaign, where holding a copy is not delivery evidence, the
    /// receipts adopt each other instead of granting a second copy, but only as far
    /// as <see cref="TryGetProofReceipt"/> allows: the catalogued receipt is written
    /// without an item on the character that ends the quest, so it proves the
    /// adapter's grant only together with a shovel the character holds.
    /// </para>
    /// </summary>
    internal static class SharedGerryShovelGrantPolicy
    {
        internal const string ItemId = "shovel_0";
        internal const string ReceiptId = "coop_shared_gerry_shovel";

        /// <summary>
        /// The campaign event producer key. The shared shovel is produced by a world
        /// drop collection rather than a catalogue quest or cutscene, so its
        /// occurrence is always reached once the campaign recorded it.
        /// </summary>
        internal const string ProducerKey = "shared_gerry_shovel";

        internal const int Count = 1;

        /// <summary>
        /// The catalogued per-character receipt of the cemetery quest's shovel grant
        /// (the quest is the one whose success trigger is the cemetery wait reaching 0).
        /// </summary>
        internal const string CatalogReceiptId =
            "gykmp_story_grant_prologue_first_cemetery_shovel";

        /// <summary>
        /// The other receipt of the one shared shovel: the adapter's receipt maps to
        /// the catalogued quest grant's receipt and back. Exact ids only; no prefix
        /// and no other receipt has an alias.
        /// </summary>
        internal static bool TryGetAliasReceipt(string receiptId, out string aliasReceiptId)
        {
            aliasReceiptId = null;
            if (string.Equals(receiptId, ReceiptId, System.StringComparison.Ordinal))
                aliasReceiptId = CatalogReceiptId;
            else if (string.Equals(receiptId, CatalogReceiptId,
                System.StringComparison.Ordinal))
                aliasReceiptId = ReceiptId;
            return aliasReceiptId != null;
        }

        /// <summary>
        /// The receipt whose presence proves that this receipt's reward was already
        /// delivered, or false when the other receipt proves nothing. The two receipts
        /// are not equally strong:
        /// <list type="bullet">
        /// <item>
        /// <see cref="ReceiptId"/> is written only while the character holds a shovel
        /// (a pickup, the adapter's grant after a successful add, or the adapter
        /// adopting a held one), so it proves the catalogued grant at once.
        /// </item>
        /// <item>
        /// <see cref="CatalogReceiptId"/> is written by the character whose own game
        /// ends the cemetery quest with no item, because the native reward is a ground
        /// drop that someone else may collect. It proves the adapter's grant only while
        /// the character also holds a shovel (<paramref name="holdsShovel"/>); without
        /// one the shovel is still owed, so adopting would lose it.
        /// </item>
        /// </list>
        /// <paramref name="holdsShovel"/> is asked only when it matters.
        /// </summary>
        internal static bool TryGetProofReceipt(string receiptId, System.Func<bool> holdsShovel,
            out string proofReceiptId)
        {
            proofReceiptId = null;
            if (string.Equals(receiptId, CatalogReceiptId, System.StringComparison.Ordinal))
                proofReceiptId = ReceiptId;
            else if (string.Equals(receiptId, ReceiptId, System.StringComparison.Ordinal) &&
                holdsShovel != null && holdsShovel())
                proofReceiptId = CatalogReceiptId;
            return proofReceiptId != null;
        }
    }
}
