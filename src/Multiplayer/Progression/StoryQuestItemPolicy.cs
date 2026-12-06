using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The reviewed quest-item candidates the host's story record is allowed to contain: the 59 rows of
    /// <c>scripts/story-quest-items.json</c> whose policy says <c>covered</c> by <c>host_record</c>. This
    /// eligibility table is not gameplay authority. A member report naming one of these ids cannot change
    /// shared state without host-owned producer or settlement evidence. The table is the runtime's copy of
    /// that pinned policy: <c>CatalogOwnershipTests</c> fails when the two differ, and
    /// <c>scripts/audit-story-quest-items.py</c> fails when a row stops qualifying.
    /// <para>
    /// The class is exclusive. A candidate is never a personal reward (the personal grant ledger refuses
    /// it), never a unique-custody artifact, and never a task-rule token such as <c>bs_letter</c>, which
    /// keeps its own reconciliation. Client-side acquisition or consumption coverage remains limited to
    /// events the host can verify independently; possession and lobby membership do not fill that gap.
    /// </para>
    /// </summary>
    internal static class StoryQuestItemPolicy
    {
        internal const int RecordItemCount = 59;

        // Ordinal order, so a lookup is a binary search and the table is canonical.
        private static readonly string[] recordItems =
        {
            "accepted_invitation", "actors_song", "alice_paper", "aphorisms", "aristocrat_paper",
            "ash_on_shawl", "bank_check", "battle_horseshoes", "bishop_license", "book_of_receipts",
            "building_permission", "calculation_for_mill_fix", "dark_gold_cloak", "donkey_lock_wool",
            "endless_book", "envy_charged_shard", "eternal_burning_coil", "first_letter", "fork_salty",
            "gerry_tooth", "gluttony_charged_shard", "huge_carrot", "hunters_medallion", "lost_book_part",
            "lust_charged_shard", "magic_pumpkin", "merchant_traide_license", "mirror_of_pride",
            "necklace", "necronomicon", "note_from_unknown_1", "note_from_unknown_2",
            "note_from_unknown_3", "note_with_rumors", "ode_for_bishop", "picnic_basket",
            "pride_charged_shard", "ques_key_cultist", "quest_cultit_book", "quest_instruction_snake",
            "quest_key_astrologer", "restoration_instrument", "revolutionary_banner",
            "rightful_citizen_paper", "sauce_for_meal", "scroll_garden_prop", "scroll_ghoul",
            "scroll_graveyard_prop", "second_letter", "sextant", "skeleton_leg", "sloth_charged_shard",
            "souls_zone_key", "stamp", "third_letter", "town_pass", "unicorn_horn", "vampire_sunscreen",
            "wrath_charged_shard"
        };

        internal static IReadOnlyList<string> RecordItems => recordItems;

        /// <summary>True for an item id the host record may hold. Unknown, empty and null ids are not.</summary>
        internal static bool IsRecordItem(string itemId)
        {
            return !string.IsNullOrEmpty(itemId) &&
                Array.BinarySearch(recordItems, itemId, StringComparer.Ordinal) >= 0;
        }

        /// <summary>
        /// True for an item a campaign personal-grant event may carry: a real
        /// identifier that is neither shared story state owned by the host's story
        /// record nor a unique story token. A grant of either is never a personal
        /// reward, so the producer refuses it instead of fanning it out.
        /// </summary>
        internal static bool IsPersonalGrantItem(string itemId)
        {
            return !string.IsNullOrEmpty(itemId) && !IsRecordItem(itemId) &&
                !StoryCatalogRuntime.IsSharedStoryToken(itemId);
        }

        internal const string StarterUnitReceiptMarker = "_unit_";
        internal const string StarterUnitReceiptSuffix = "_v2";

        /// <summary>
        /// The aggregate receipt a starter unit receipt belongs to. The format is
        /// owned here so the producer and the legacy allocation cannot disagree.
        /// </summary>
        internal static bool TryGetStarterAggregateReceiptId(string unitReceiptId,
            out string aggregateReceiptId)
        {
            aggregateReceiptId = null;
            if (string.IsNullOrEmpty(unitReceiptId) ||
                !unitReceiptId.EndsWith(StarterUnitReceiptSuffix, StringComparison.Ordinal))
                return false;
            int marker = unitReceiptId.LastIndexOf(StarterUnitReceiptMarker,
                StringComparison.Ordinal);
            if (marker <= 0) return false;
            int unitStart = marker + StarterUnitReceiptMarker.Length;
            int unitLength = unitReceiptId.Length - StarterUnitReceiptSuffix.Length - unitStart;
            if (unitLength < 1) return false;
            int unit = 0;
            for (int i = 0; i < unitLength; i++)
            {
                char c = unitReceiptId[unitStart + i];
                if (c < '0' || c > '9') return false;
                if (unit > 999) return false;
                unit = unit * 10 + (c - '0');
            }
            if (unit < 1) return false;
            aggregateReceiptId = unitReceiptId.Substring(0, marker);
            return aggregateReceiptId.Length > 0;
        }
    }
}
