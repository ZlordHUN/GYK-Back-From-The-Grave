using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Shared runtime gate for the mixed native save root. Inspect the actual
    /// instance type, not just the tracked decompilation: inherited or newly
    /// introduced members must be classified before capture or installation.
    /// This proves root member coverage, not the contents of every nested save.
    /// </summary>
    public static class CampaignSaveFieldBoundary
    {
        public static bool EnsureCoverage()
        {
            return EnsureCoverage(typeof(GameSave));
        }

        public static bool EnsureCoverage(GameSave save)
        {
            return save != null && EnsureCoverage(save.GetType());
        }

        public static bool EnsureCoverage(Type saveType)
        {
            return saveType != null && typeof(GameSave).IsAssignableFrom(saveType) &&
                   StateFieldRecordGuard.EnsureCoverage(
                       StateFieldManifest.CampaignSavePayloadId, saveType);
        }
    }
}
