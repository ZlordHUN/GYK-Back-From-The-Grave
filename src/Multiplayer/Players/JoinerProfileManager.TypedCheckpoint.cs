using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private sealed partial class JoinerProfile
        {
            internal bool ApplyToSavePlayer(Item data, GameSave save,
                CharacterProfileInstallContext context,
                CampaignMixedStatValues campaignMixedStats,
                PreparedNativeMixedStatsCapture typedCapture,
                TypedCheckpointCustody typedCheckpoint,
                object activeWorldCustody)
            {
                if (typedCapture == null || typedCheckpoint == null ||
                    activeWorldCustody == null ||
                    !PreparedNativeMixedStatsApplyGate.IsExactCurrentForApply(
                        typedCapture, save, data, null, typedCheckpoint,
                        activeWorldCustody))
                    return false;
                return ApplyToSavePlayerCore(data, save, context,
                    campaignMixedStats, typedCapture, typedCheckpoint,
                    activeWorldCustody);
            }
        }
    }
}
