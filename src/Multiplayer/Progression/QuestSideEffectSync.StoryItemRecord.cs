using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The story-item record side of the quest-item reconciliation. Two halves share this file because they
    // share its state and its rules: the projection follows the host's record of what the story holds
    // (see ReconcileStoryItemAccess), and the observer tells the host when this player's game saw the
    // story acquire or consume one of those items. The host's record is the only authority; nothing here
    // decides what the story holds.
    internal static partial class QuestSideEffectSync
    {
        // Bit 4 marks a token whose state comes from the host's record rather than from task milestones.
        private const int StoryRecordFlag = 4;

        // A removal from the inventory is reported only if the item is still gone after this long, so a
        // script that takes an item and gives it back, or a bag move, is never a consumption.
        private const float StoryObserverSettleSeconds = 0.75f;

        // How often the host looks for stored copies of one used-up record item again.
        private const float StoryRecordSweepSeconds = 60f;

        private const int StoryScanLimit = 8192;

        // The Held episode (the record's ordinal for the item) this session already satisfied for the
        // local character, by granting a copy or finding one. See IsStoryEpisodeSatisfied.
        private static readonly Dictionary<string, ulong> storyEpisodeSatisfied =
            new Dictionary<string, ulong>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> storyRecordSweptAt =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly HashSet<string> storyObservedAcquired =
            new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> storyObservedConsumedDue =
            new Dictionary<string, float>(StringComparer.Ordinal);

        private static void ResetStoryItemRecordSession()
        {
            storyEpisodeSatisfied.Clear();
            storyRecordSweptAt.Clear();
            storyObservedAcquired.Clear();
            storyObservedConsumedDue.Clear();
            StoryQuestItemRuntime.ResetSession();
        }

        /// <summary>A new record reached this process: project it at the next opportunity, not within the second.</summary>
        internal static void RequestStoryItemReconcile() => nextStoryItemReconcileAt = 0f;

        // ------------------------------------------------------------------
        // The projection

        /// <summary>
        /// Adds the host's record to the token states the reconciliation follows: a held item grants one
        /// copy, a used-up item removes every copy. Returns the ordinal of each item's current episode.
        /// An item the task milestones already rule keeps its rule: the record is never consulted for it.
        /// </summary>
        private static Dictionary<string, ulong> AddStoryRecordStates(Dictionary<string, int> states)
        {
            var ordinals = new Dictionary<string, ulong>(StringComparer.Ordinal);
            StoryQuestItemRecord record = StoryQuestItemView.Read();
            if (record == null) return ordinals;
            for (int i = 0; i < record.Count; i++)
            {
                StoryQuestItemEntry entry = record.GetEntry(i);
                if (!StoryQuestItemPolicy.IsRecordItem(entry.ItemId) || states.ContainsKey(entry.ItemId)) continue;
                states[entry.ItemId] = StoryRecordFlag |
                    (entry.State == StoryQuestItemState.Consumed ? 2 : 1);
                ordinals[entry.ItemId] = entry.Ordinal;
            }
            return ordinals;
        }

        /// <summary>
        /// A held record item is given to the local character once per episode of the story holding it,
        /// and only while the character has none. A copy the character moved to a chest is still its
        /// copy, so a stash is never replaced, and a copy it used up whose report has not reached the
        /// host yet is never given back; taking a second copy out of a chest is trimmed to one by the
        /// same pass. The memory is this session's: a new episode, or a new session, gives a fresh copy.
        /// </summary>
        private static bool IsStoryEpisodeSatisfied(string itemId, Dictionary<string, ulong> ordinals) =>
            ordinals.TryGetValue(itemId, out ulong ordinal) &&
            storyEpisodeSatisfied.TryGetValue(itemId, out ulong satisfied) && satisfied == ordinal;

        private static void MarkStoryEpisodeSatisfied(string itemId, Dictionary<string, ulong> ordinals)
        {
            if (ordinals.TryGetValue(itemId, out ulong ordinal)) storyEpisodeSatisfied[itemId] = ordinal;
        }

        // The host looks for stored copies of a used-up record item once a minute; a task-rule token keeps
        // its own cadence (the caller's ten seconds).
        private static bool IsStoryRecordSweepDue(string itemId, float now)
        {
            if (storyRecordSweptAt.TryGetValue(itemId, out float at) && now - at < StoryRecordSweepSeconds)
                return false;
            storyRecordSweptAt[itemId] = now;
            return true;
        }

        // ------------------------------------------------------------------
        // The observer

        private static bool IsStoryObserverReady() =>
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true &&
            InventorySync.Instance?.IsStateReceiverReady == true &&
            !MainGame.game_starting && MainGame.game_started && MainGame.me?.save != null;

        /// <summary>
        /// A reviewed quest item was added by a native game producer. For the host, the successful native
        /// mutation is captured against the exact local character, game, session, world and campaign now;
        /// members may report it for diagnostics/retry, but that report is not campaign authority.
        /// </summary>
        internal static void ObserveStoryItemAdded(Item owner, Item addedItem, MethodBase producer)
        {
            string itemId = addedItem?.id;
            if (owner == null || reconcilingStoryItems || !StoryQuestItemPolicy.IsRecordItem(itemId) ||
                !StoryItemObservation.IsVerifiedNativeProducer(producer, StoryQuestItemTransition.Acquired) ||
                !IsStoryObserverReady() ||
                !IsInLocalCharacterTree(owner) || !ContainsStoryReference(owner, addedItem))
                return;
            if (OnlineCoopManager.Instance?.IsHost == true)
            {
                if (StoryQuestItemRuntime.TryCaptureHostObservation(owner, addedItem, itemId,
                        StoryQuestItemTransition.Acquired, producer, out StoryQuestItemHostEvidence evidence))
                    StoryQuestItemHost.Observe(evidence, Time.realtimeSinceStartup);
                return;
            }
            storyObservedAcquired.Add(itemId);
            storyObservedConsumedDue.Remove(itemId);
        }

        /// <summary>
        /// A reviewed quest item was removed from an inventory by a producer of the story (a script node, an
        /// expression or a craft; never a chest or bag move, a trade or a discard). It counts as consumed
        /// only if it is still gone after the settle window.
        /// </summary>
        internal static void ObserveStoryItemRemoved(Item owner, string itemId, MethodBase producer)
        {
            if (owner == null || reconcilingStoryItems || !StoryQuestItemPolicy.IsRecordItem(itemId) ||
                !StoryItemObservation.IsVerifiedNativeProducer(producer, StoryQuestItemTransition.Consumed) ||
                !IsStoryObserverReady() ||
                !IsInLocalCharacterTree(owner))
                return;
            if (OnlineCoopManager.Instance?.IsHost == true)
            {
                if (StoryQuestItemRuntime.TryCaptureHostObservation(owner, null, itemId,
                        StoryQuestItemTransition.Consumed, producer, out StoryQuestItemHostEvidence evidence))
                    StoryQuestItemHost.Observe(evidence, Time.realtimeSinceStartup + StoryObserverSettleSeconds);
                return;
            }
            storyObservedAcquired.Remove(itemId);
            storyObservedConsumedDue[itemId] = Time.realtimeSinceStartup + StoryObserverSettleSeconds;
        }

        // Called every frame before the reconciliation's own throttle. Does nothing unless a hook noted
        // something, and verifies each note against the character's inventory before reporting it.
        private static void TickStoryItemObserver(float now)
        {
            if (storyObservedAcquired.Count == 0 && storyObservedConsumedDue.Count == 0) return;
            if (!IsStoryObserverReady() || reconcilingStoryItems ||
                !TryResolveLocalCampaignProjection(out WorldGameObject player) || player?.data == null)
                return;

            if (storyObservedAcquired.Count != 0)
            {
                string[] acquired = new string[storyObservedAcquired.Count];
                storyObservedAcquired.CopyTo(acquired);
                storyObservedAcquired.Clear();
                foreach (string itemId in acquired)
                    if (StoryInventoryHolds(player.data, itemId)) ReportStoryItem(itemId, StoryQuestItemTransition.Acquired);
            }

            if (storyObservedConsumedDue.Count != 0)
            {
                var due = new List<string>();
                foreach (KeyValuePair<string, float> pending in storyObservedConsumedDue)
                    if (now >= pending.Value) due.Add(pending.Key);
                foreach (string itemId in due)
                {
                    storyObservedConsumedDue.Remove(itemId);
                    if (!StoryInventoryHolds(player.data, itemId))
                        ReportStoryItem(itemId, StoryQuestItemTransition.Consumed);
                }
            }
        }

        // The record already says what the report would say: nothing to tell the host. An unknown item is
        // reported either way, because the host may know what this player's view does not yet.
        private static void ReportStoryItem(string itemId, StoryQuestItemTransition transition)
        {
            StoryQuestItemRecord view = StoryQuestItemView.Read();
            if (view != null && view.TryGetState(itemId, out StoryQuestItemState state) &&
                state == (transition == StoryQuestItemTransition.Acquired
                    ? StoryQuestItemState.Held : StoryQuestItemState.Consumed))
                return;
            if (OnlineCoopManager.Instance?.IsHost != true) StoryQuestItemRuntime.Report(itemId, transition);
        }

        /// <summary>
        /// Possession alone does not prove that the story produced an item. Legacy inventory contents are
        /// left unrecorded until a verified native producer or settlement event is observed.
        /// </summary>
        internal static int AdoptStoryItemsHeldByHost() => -1;

        // ------------------------------------------------------------------
        // Bounded reads of the character's inventory tree

        private static bool IsInLocalCharacterTree(Item owner) =>
            TryResolveLocalCampaignProjection(out WorldGameObject player) && player?.data != null &&
            ContainsStoryReference(player.data, owner);

        internal static bool IsCurrentStoryItemEvidenceOwner(Item owner, string itemId,
            StoryQuestItemTransition transition)
        {
            if (owner == null || !StoryQuestItemPolicy.IsRecordItem(itemId) || !IsStoryObserverReady() ||
                !IsInLocalCharacterTree(owner) ||
                !TryResolveLocalCampaignProjection(out WorldGameObject player) || player?.data == null)
                return false;
            return transition != StoryQuestItemTransition.Consumed || !StoryInventoryHolds(player.data, itemId);
        }

        private static bool ContainsStoryReference(Item root, Item target)
        {
            if (root == null || target == null) return false;
            var pending = new Stack<KeyValuePair<Item, int>>();
            var seen = new HashSet<Item>();
            pending.Push(new KeyValuePair<Item, int>(root, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                if (ReferenceEquals(entry.Key, target)) return true;
                if (entry.Value > 4 || !seen.Add(entry.Key) || seen.Count > StoryScanLimit) return false;
                foreach (List<Item> list in new[] { entry.Key.inventory, entry.Key.secondary_inventory })
                {
                    if (list == null || list.Count > 1024) continue;
                    foreach (Item child in list)
                        if (child != null) pending.Push(new KeyValuePair<Item, int>(child, entry.Value + 1));
                }
            }
            return false;
        }

        private static bool StoryInventoryHolds(Item root, string itemId)
        {
            if (root == null || string.IsNullOrEmpty(itemId)) return false;
            var pending = new Stack<KeyValuePair<Item, int>>();
            var seen = new HashSet<Item>();
            pending.Push(new KeyValuePair<Item, int>(root, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                if (entry.Value > 4 || !seen.Add(entry.Key) || seen.Count > StoryScanLimit) continue;
                if (entry.Value > 0 && entry.Key.id == itemId && entry.Key.value > 0) return true;
                foreach (List<Item> list in new[] { entry.Key.inventory, entry.Key.secondary_inventory })
                {
                    if (list == null || list.Count > 1024) continue;
                    foreach (Item child in list)
                        if (child != null) pending.Push(new KeyValuePair<Item, int>(child, entry.Value + 1));
                }
            }
            return false;
        }
    }
}
