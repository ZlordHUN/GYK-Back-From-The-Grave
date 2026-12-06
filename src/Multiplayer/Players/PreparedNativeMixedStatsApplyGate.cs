using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Exact shared profile-apply gate for a prepared mixed-stat capture.
    /// Native imports and selected typed checkpoints have deliberately distinct
    /// provenance checks; neither route can stand in for the other.
    /// </summary>
    internal static class PreparedNativeMixedStatsApplyGate
    {
        internal static bool IsExactCurrentForApply(
            PreparedNativeMixedStatsCapture capture,
            GameSave save,
            Item player,
            CampaignBodyCapacitySource nativeImportSource,
            TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody)
        {
            if (capture == null || save == null || player == null) return false;
            if (typedCheckpoint != null || activeWorldCustody != null)
            {
                return typedCheckpoint != null && activeWorldCustody != null &&
                    nativeImportSource == null &&
                    capture.IsExactTypedCheckpointFor(save, player,
                        typedCheckpoint, activeWorldCustody) &&
                    capture.IsStillCurrent(false);
            }

            return nativeImportSource != null &&
                capture.IsExactNativeImportFor(save, player, nativeImportSource) &&
                capture.IsStillCurrent(false);
        }
    }
}
