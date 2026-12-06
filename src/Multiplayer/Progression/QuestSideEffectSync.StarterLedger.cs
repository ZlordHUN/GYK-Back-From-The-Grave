using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        static partial void RecordStarterClaimLedger(string questId,
            List<StoryCatalogPersonalItemGrant> grants,
            StoryGrantCutsceneFence starterClaimContext)
            => StoryGrantLedger.OnStarterClaimed(questId, grants,
                starterClaimContext);
    }
}
