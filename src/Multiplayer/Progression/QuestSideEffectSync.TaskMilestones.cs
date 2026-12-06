using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        /// <summary>
        /// Applies personal grants for one active task milestone. A live
        /// transition captures its campaign ledger fence before inventory work,
        /// then carries the caller's retained continuation through the delivery
        /// and record helpers.
        /// <para>
        /// <paramref name="liveTransition"/> says this call is a new transition (the
        /// local node or a remote task event), not a reconcile of a state that
        /// already stands. It decides only whether the campaign ledger records the
        /// milestone. The allocation is decided separately: a live transition gives
        /// the full count, and so does the reconcile of a typed campaign, where only
        /// the receipt proves delivery; a legacy save's reconcile tops up only to the
        /// catch-up amount.
        /// </para>
        /// </summary>
        public static void ApplyTaskMilestonePersonalItemGrants(
            StoryCatalogTaskMilestone milestone,
            bool liveTransition,
            bool recordReceiptsOnly,
            Func<bool> isCurrent)
        {
            // Fail closed: a milestone grant without its session check is refused.
            if (milestone == null || isCurrent == null)
                return;

            StoryCatalogPersonalItemGrant[] grants =
                milestone.personalItemGrants ??
                new StoryCatalogPersonalItemGrant[0];
            string source = $"task milestone '{milestone.milestoneId}'";

            // Capture before AddToInventory and receipt callbacks: if one changes
            // the actor, save or campaign, OnMilestoneReached must retain this
            // exact fence instead of binding to whatever is current afterward.
            bool recordToLedger = recordReceiptsOnly || liveTransition;
            StoryGrantCutsceneFence ledgerContext = recordToLedger
                ? StoryGrantLedger.CaptureMilestoneContext()
                : null;
            if (!IsMilestoneContinuationCurrent(isCurrent))
                return;

            if (recordReceiptsOnly)
                RecordPersonalItemGrantReceipts(grants, source, isCurrent);
            else
                ApplyPersonalItemGrants(
                    grants,
                    source,
                    liveTransition || IsTypedCampaignGame(),
                    isCurrent);

            if (!IsMilestoneContinuationCurrent(isCurrent))
                return;

            // A standing state is reconciliation, not a new campaign event.
            // The live paths pass the captured context through to the ledger.
            if (recordToLedger)
                StoryGrantLedger.OnMilestoneReached(milestone, ledgerContext);
        }

        private static bool IsMilestoneContinuationCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null)
                return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
