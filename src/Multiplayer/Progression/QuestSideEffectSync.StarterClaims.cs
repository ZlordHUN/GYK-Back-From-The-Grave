using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        private const float IndividualStarterSourceComplete = 4f;
        private static bool deliveringStarterClaims;
        internal static bool IsHostOwnedStarterContainer(WorldGameObject chest) =>
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true && OnlineCoopManager.Instance.IsHost &&
            chest != null && StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(chest.custom_tag,
                out _, out _, out _);
        private static string StarterClaimKey(StoryCatalogPersonalRewardSource source, StoryCatalogPersonalItemGrant grant) =>
            source.conversionMarker + "_taken_" + grant.itemId;

        private static bool IsLegacyStarterSource(WorldGameObject chest, StoryCatalogPersonalRewardSource source)
        {
            float state = chest?.data?.GetParam(source.conversionMarker, 0f) ?? 0f;
            return state == 1f || state == 3f;
        }

        /// <summary>
        /// How many units of <paramref name="grant"/> the character whose data is
        /// <paramref name="personal"/> has claimed from the starter trunk, or -1
        /// when that cannot be read. Each player takes a full set of their own
        /// (user decision 12-06): the count is kept on the character, never on
        /// the trunk. A character that already holds a set from before (the
        /// aggregate receipt, or unit receipts) counts it as claimed; a source
        /// converted by the old one-set rule counts as fully claimed.
        /// </summary>
        private static int GetClaimedStarterCount(WorldGameObject chest, Item personal,
            StoryCatalogPersonalRewardSource source, StoryCatalogPersonalItemGrant grant)
        {
            if (source == null || grant == null || grant.count < 1 || grant.count > 64) return -1;
            if (chest?.data != null && IsLegacyStarterSource(chest, source)) return grant.count;
            if (personal == null) return -1;
            if (personal.GetParam(grant.receiptId, 0f) >= .5f) return grant.count;
            float value = personal.GetParam(StarterClaimKey(source, grant), 0f);
            if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f || value > grant.count ||
                value != (int)value)
                return -1;
            int claimed = (int)value;
            for (int unit = claimed + 1; unit <= grant.count; unit++)
            {
                if (personal.GetParam(StoryCatalogRuntime.GetStarterUnitReceiptId(grant, unit), 0f) >= .5f)
                    claimed = unit;
            }
            return claimed;
        }

        /// <summary>
        /// The starter items this game's character has already taken its whole
        /// share of from <paramref name="chest"/>, or null when there are none or
        /// the chest is not a starter trunk that still holds a set for each
        /// player. The trunk keeps its full set, so these show grayed in this
        /// player's trunk window.
        /// </summary>
        internal static HashSet<string> GetStarterItemsTakenHere(WorldGameObject chest)
        {
            try
            {
                if (chest?.data == null || OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true ||
                    !StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(chest.custom_tag,
                        out _, out StoryCatalogPersonalRewardSource source,
                        out StoryCatalogPersonalItemGrant[] grants) ||
                    source == null || grants == null || IsPersonalRewardSourceResolved(chest, source))
                    return null;
                Item personal = MainGame.me?.player?.data;
                if (personal == null) return null;
                var taken = new HashSet<string>(StringComparer.Ordinal);
                var left = new HashSet<string>(StringComparer.Ordinal);
                foreach (StoryCatalogPersonalItemGrant grant in grants)
                {
                    if (grant == null || string.IsNullOrEmpty(grant.itemId)) continue;
                    int claimed = GetClaimedStarterCount(chest, personal, source, grant);
                    if (claimed >= grant.count) taken.Add(grant.itemId);
                    else left.Add(grant.itemId);
                }
                taken.ExceptWith(left);
                return taken.Count > 0 ? taken : null;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[QuestSideEffectSync] Could not read the starter items taken here: " +
                    ex.Message);
                return null;
            }
        }

        internal static bool TryClaimPersonalRewardSource(
            WorldGameObject chest,
            Item selected,
            int count,
            out string reason,
            Func<bool> isCurrent = null,
            InventorySync.OperationV3Lease operationLease = null,
            InventorySync.LocalOperationInvocation localInvocation = null,
            Func<bool> isCurrentAfterMutation = null)
        {
            return TryClaimPersonalRewardSource(
                chest,
                selected,
                count,
                out reason,
                out bool _,
                isCurrent,
                operationLease,
                localInvocation,
                isCurrentAfterMutation);
        }

        /// <summary>
        /// This game's player takes starter items from the trunk for their own
        /// character. The trunk keeps its full set, so every player finds one
        /// there, and each character can take each item up to the set's count
        /// once (user decision 12-06: the trunk refills per player). Runs in the
        /// taking player's own game, host or member; nothing is sent, and no
        /// other character receives anything.
        /// </summary>
        internal static bool TryClaimPersonalRewardSource(
            WorldGameObject chest,
            Item selected,
            int count,
            out string reason,
            out bool mutationStarted,
            Func<bool> isCurrent = null,
            InventorySync.OperationV3Lease operationLease = null,
            InventorySync.LocalOperationInvocation localInvocation = null,
            Func<bool> isCurrentAfterMutation = null)
        {
            reason = "starter reward source is not ready";
            mutationStarted = false;
            bool claimMutationStarted = false;
            MainGame capturedGame = MainGame.me;
            GameSave campaign = capturedGame?.save;
            object worldRoot = capturedGame?.world_root;
            WorldGameObject capturedPlayer = capturedGame?.player;
            Item personal = capturedPlayer?.data;
            List<Item> personalInventory = personal?.inventory;
            List<Item> personalSecondary = personal?.secondary_inventory;
            Item container = chest?.data;
            var containerInventory = container?.inventory;
            var containerSecondary = container?.secondary_inventory;
            long chestUniqueId = chest?.unique_id ?? 0L;
            string chestCustomTag = chest?.custom_tag ?? string.Empty;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            InventorySync inventorySync = InventorySync.Instance;
            bool gameStartedAtEntry = MainGame.game_started;
            CutscenePersonalGrantMutationFence mutationFence = null;
            bool TargetCurrent()
            {
                Func<bool> continuation = claimMutationStarted &&
                    isCurrentAfterMutation != null
                    ? isCurrentAfterMutation
                    : isCurrent;
                return IsStarterClaimContinuationCurrent(continuation) &&
                    (localInvocation == null ||
                     inventorySync?.IsLocalOperationInvocationPassiveCurrent(localInvocation) == true) &&
                    (mutationFence == null ||
                     mutationFence.Matches(CaptureCutsceneMutationFence())) &&
                    gameStartedAtEntry && MainGame.game_started &&
                    ReferenceEquals(MainGame.me, capturedGame) &&
                    ReferenceEquals(MainGame.me?.save, campaign) &&
                    ReferenceEquals(MainGame.me?.world_root, worldRoot) &&
                    ReferenceEquals(MainGame.me?.player, capturedPlayer) &&
                    ReferenceEquals(OnlineCoopManager.Instance, coop) &&
                    ReferenceEquals(InventorySync.Instance, inventorySync) &&
                    coop?.IsOnlineCoopEnabled == true &&
                    inventorySync?.IsStateReceiverReady == true &&
                    ReferenceEquals(capturedPlayer?.data, personal) &&
                    ReferenceEquals(chest?.data, container) &&
                    (chest == null || chest.unique_id == chestUniqueId) &&
                    string.Equals(chest?.custom_tag, chestCustomTag, StringComparison.Ordinal) &&
                    ReferenceEquals(container?.inventory, containerInventory) &&
                    ReferenceEquals(container?.secondary_inventory, containerSecondary) &&
                    ReferenceEquals(personal?.inventory, personalInventory) &&
                    ReferenceEquals(personal?.secondary_inventory, personalSecondary);
            }
            if (capturedGame == null || campaign == null || worldRoot == null ||
                capturedPlayer == null || personal == null || container == null ||
                !gameStartedAtEntry ||
                selected == null || count <= 0 || coop?.IsOnlineCoopEnabled != true ||
                inventorySync?.IsStateReceiverReady != true ||
                !TargetCurrent())
                return false;

            if (!TryResolveLocalCampaignProjection(out WorldGameObject player) ||
                !TargetCurrent() || !ReferenceEquals(player, capturedPlayer))
                return false;

            if (!StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(
                    chestCustomTag, out string questId, out var source, out var grants) ||
                !TargetCurrent())
                return false;
            bool alreadyResolved = IsPersonalRewardSourceResolved(chest, source);
            if (!TargetCurrent() || alreadyResolved)
                return false;
            bool questSucceeded = campaign.quests?.IsQuestSucced(questId) == true;
            if (!TargetCurrent() || !questSucceeded)
                return false;
            bool selectedIsSeed = IsUntouchedSeedItem(selected);
            if (!TargetCurrent() || !selectedIsSeed)
                return false;

            StoryCatalogPersonalItemGrant chosen = null;
            foreach (var grant in grants)
            {
                if (grant?.itemId == selected.id) { chosen = grant; break; }
            }
            // The trunk always holds the whole set; a trunk that does not is
            // waiting for the host to put the set back.
            bool exactSeed = IsExactUntouchedSeed(container, grants);
            if (!TargetCurrent()) return false;
            if (chosen == null || !exactSeed)
            { reason = "starter source changed; select an available untouched item"; return false; }
            int claimed = GetClaimedStarterCount(chest, personal, source, chosen);
            if (!TargetCurrent() || claimed < 0) return false;
            if (count > chosen.count - claimed)
            {
                reason = claimed >= chosen.count
                    ? "this player already took their " + chosen.itemId
                    : "only " + (chosen.count - claimed) + " " + chosen.itemId + " left for this player";
                return false;
            }
            if (!IsCurrentStoryItemProjection(campaign, player, personal) ||
                !TargetCurrent()) return false;

            mutationFence = CaptureCutsceneMutationFence();
            if (!TargetCurrent()) return false;

            // The claim is this character's own; the trunk is left as it is.
            mutationStarted = true;
            claimMutationStarted = true;
            personal.SetParam(StarterClaimKey(source, chosen), claimed + count);
            if (!TargetCurrent()) return false;
            if (IsCurrentStoryItemProjection(campaign, player, personal) &&
                TargetCurrent())
            {
                // No campaign ledger event: its events are owed to every
                // character, and each player takes their own set here.
                ApplySucceededQuestPersonalItemGrants(questId, true, TargetCurrent,
                    null);
            }
            if (!TargetCurrent()) return false;
            CoopMod.Logger.LogInfo("[QuestSideEffectSync] Took " + count + " " + chosen.itemId +
                " from the starter trunk for this player");
            reason = string.Empty;
            return true;
        }

        private static bool IsStarterClaimContinuationCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null) return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        private static void ApplyClaimedStarterGrants(string questId, WorldGameObject player,
            StoryCatalogPersonalRewardSource source, StoryCatalogPersonalItemGrant[] grants,
            Func<bool> isCurrent = null,
            StoryGrantCutsceneFence starterClaimContext = null)
        {
            if (deliveringStarterClaims) return;
            deliveringStarterClaims = true;
            try
            {
                DeliverClaimedStarterGrants(questId, player, source, grants, isCurrent,
                    starterClaimContext);
            }
            finally { deliveringStarterClaims = false; }
        }

        private static void DeliverClaimedStarterGrants(string questId, WorldGameObject player,
            StoryCatalogPersonalRewardSource source, StoryCatalogPersonalItemGrant[] grants,
            Func<bool> isCurrent = null,
            StoryGrantCutsceneFence starterClaimContext = null)
        {
            var chest = FindPersonalRewardSourceContainer(source);
            if (chest?.data == null || !IsStarterClaimContinuationCurrent(isCurrent)) return;
            if (IsLegacyStarterSource(chest, source))
            { ApplyPersonalItemGrants(grants, "quest '" + questId + "'", true, isCurrent); return; }
            var campaign = MainGame.me?.save;
            var personal = player.data;
            foreach (var grant in grants)
            {
                if (!IsStarterClaimContinuationCurrent(isCurrent) ||
                    !IsCurrentStoryItemProjection(campaign, player, personal) ||
                    !IsStarterClaimContinuationCurrent(isCurrent)) return;
                int claimed = GetClaimedStarterCount(chest, personal, source, grant);
                if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                if (claimed < 0) return;
                // The legacy full allocation already gave this character the whole
                // grant; the unit events are still recorded for the campaign, and
                // the aggregate receipt adopts them instead of granting again.
                bool legacyFullAllocation = personal.GetParam(grant.receiptId, 0f) >= .5f;
                var claimedUnitGrants =
                    new List<StoryCatalogPersonalItemGrant>(claimed);
                for (int unit = 1; unit <= claimed; unit++)
                {
                    string receipt = StoryCatalogRuntime.GetStarterUnitReceiptId(grant, unit);
                    claimedUnitGrants.Add(new StoryCatalogPersonalItemGrant
                    {
                        itemId = grant.itemId,
                        count = 1,
                        receiptId = receipt
                    });
                }
                // Build every event for the claimed quantity before attempting any
                // delivery: capacity and read-back breaks must not lose later units.
                for (int unit = 1; unit <= claimed; unit++)
                {
                    string receipt = claimedUnitGrants[unit - 1].receiptId;
                    if (legacyFullAllocation) continue;
                    if (personal.GetParam(receipt, 0f) >= .5f) continue;
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    var item = new Item(grant.itemId, 1);
                    if (!personal.CanAddItem(item, true, true) || !IsCurrentStoryItemProjection(campaign, player, personal)) break;
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    int before = personal.GetTotalCount(grant.itemId, true);
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    try { player.AddToInventory(item); }
                    catch (Exception ex)
                    {
                        // Native callbacks can throw after the item was inserted.
                        // Read back exact custody before deciding to retry.
                        CoopMod.Logger.LogWarning("[QuestSideEffectSync] Starter delivery callback failed: " + ex.GetType().Name);
                    }
                    if (!IsStarterClaimContinuationCurrent(isCurrent) ||
                        !IsCurrentStoryItemProjection(campaign, player, personal) ||
                        !IsStarterClaimContinuationCurrent(isCurrent)) return;
                    if (personal.GetTotalCount(grant.itemId, true) <= before) break;
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    personal.SetParam(receipt, 1f);
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    TryEquipPersonalGrant(player, grant.itemId);
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                    JoinerProfileManager.NotifyPersonalInventoryChanged("starter collection " + grant.itemId);
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                }
                // A live claim records all claimed units after the legacy delivery,
                // so delivered units keep the native receipt and undelivered units
                // remain owed by the campaign ledger.
                if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                if (starterClaimContext != null && claimedUnitGrants.Count > 0)
                {
                    RecordStarterClaimLedger(questId, claimedUnitGrants,
                        starterClaimContext);
                    if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
                }
            }
        }

        static partial void RecordStarterClaimLedger(string questId,
            List<StoryCatalogPersonalItemGrant> grants,
            StoryGrantCutsceneFence starterClaimContext);

        private static void TryEquipPersonalGrant(WorldGameObject player, string itemId)
        {
            // Native chest withdrawal/drop collection equips only an empty slot.
            // Use the actual delivered inventory item, never a fabricated proxy.
            var personal = player?.data;
            if (personal?.inventory == null) return;
            foreach (var item in personal.inventory)
                if (item?.id == itemId)
                {
                    // An item whose durability drops by itself is never equipped here. The only
                    // equippable one in the shipped data is the blacksmith's broken_sword: it loses
                    // all its durability within a fraction of a second and stays unusable until the
                    // grindstone turns it into sword_0. Vanilla drops it at the player's feet, where
                    // it breaks before the pickup, and the pickup's equip (WorldGameObject.EquipItem)
                    // refuses a broken item. This delivered copy is still whole; it breaks in the bag
                    // a moment later.
                    ItemDefinition definition = item.definition;
                    if (definition != null && definition.has_durability && definition.durability_decrease > 0f)
                        return;
                    try { player.TryEquipPickupedDrop(item, false); }
                    catch (Exception ex) { CoopMod.Logger.LogWarning("[QuestSideEffectSync] Could not equip received tool: " + ex.GetType().Name); }
                    return;
                }
        }
    }
}
