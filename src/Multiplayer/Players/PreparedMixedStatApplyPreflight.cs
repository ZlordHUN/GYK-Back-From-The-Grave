using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared preflight for the mixed-state portion of a profile installation.
    /// This is called by the production ApplyPreparedStateToSavePlayer path
    /// before any native/player mutation and is source-linked by the lifecycle
    /// harness so typed admission cannot be masked by a test-only Apply body.
    /// </summary>
    internal static class PreparedMixedStatApplyPreflight
    {
        internal static bool TryPrepare(
            bool hasBuffState,
            int sourceFormatVersion,
            int currentFormatVersion,
            PersonalMixedStatResiduals savedResiduals,
            CampaignMixedStatValues campaignMixedStats,
            PreparedNativeMixedStatsCapture capture,
            GameSave save,
            Item player,
            TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody,
            out PersonalMixedStatResiduals installResiduals)
        {
            installResiduals = savedResiduals;
            if (save == null || player == null || currentFormatVersion <= 0)
                return false;

            if (hasBuffState)
            {
                if (campaignMixedStats == null ||
                    !campaignMixedStats.IsStillCurrent(false))
                    return false;

                // Formats 17 and below carry no owner residuals. Formats 18
                // and 19 are the retained residual layouts, and the current
                // format 20 carries the same owner state plus nested Item slots.
                // Only the profile reader's exact whitelist reaches this gate.
                if (sourceFormatVersion != currentFormatVersion &&
                    sourceFormatVersion != 18 && sourceFormatVersion != 19)
                {
                    // Older character records did not encode owner residuals.
                    // Only an exact native-save import can prove the legacy
                    // scalar meaning; a typed selected head is not a substitute.
                    if (campaignMixedStats.SourceKind !=
                        CampaignBodyCapacitySourceKind.NativeSaveImport)
                        return false;
                    installResiduals = PersonalMixedStatResiduals.CreateZero();
                }

                if (installResiduals == null)
                    return false;
            }

            if (capture != null)
            {
                CampaignBodyCapacitySource source =
                    campaignMixedStats?.BodyCapacity?.Source;
                CampaignBodyCapacitySource nativeImportSource =
                    source?.Kind == CampaignBodyCapacitySourceKind.NativeSaveImport
                        ? source
                        : null;
                if (!PreparedNativeMixedStatsApplyGate.IsExactCurrentForApply(
                        capture, save, player, nativeImportSource,
                        typedCheckpoint, activeWorldCustody))
                    return false;
            }

            return true;
        }
    }
}
