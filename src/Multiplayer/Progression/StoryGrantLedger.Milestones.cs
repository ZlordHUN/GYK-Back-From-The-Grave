using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class StoryGrantLedger
    {
        /// <summary>
        /// Capture the campaign a live milestone transition is about to mutate.
        /// The caller takes this before native personal-item callbacks; a later
        /// callback may replace the session or save, in which case the captured
        /// fence refuses to append to the successor campaign.
        /// </summary>
        internal static StoryGrantCutsceneFence CaptureMilestoneContext()
        {
            try
            {
                if (!TryBind(out Binding bound) ||
                    bound.Role != ActorOperationSessionRole.Host ||
                    !TryCreateCurrentCutsceneFence(bound,
                        out StoryGrantCutsceneFence fence))
                    return null;
                return fence;
            }
            catch (Exception ex)
            {
                Note("milestone capture", ex);
                return null;
            }
        }

        /// <summary>A task milestone was reached by a live transition.</summary>
        internal static void OnMilestoneReached(
            StoryCatalogTaskMilestone milestone,
            StoryGrantCutsceneFence captured)
        {
            if (milestone == null || string.IsNullOrEmpty(milestone.milestoneId) ||
                captured == null || working)
                return;
            try
            {
                if (TryGetCapturedBinding(captured, out Binding bound) &&
                    bound.Role == ActorOperationSessionRole.Host)
                    Record(bound, milestone.milestoneId,
                        milestone.personalItemGrants, captured);
            }
            catch (Exception ex) { Note("milestone", ex); }
        }
    }
}
