using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The legacy conversion route's native artifact-evidence provider. A legacy
    /// conversion has no native artifact route yet, so every artifact-bearing candidate
    /// is refused with this explicit reason. It never decodes a save and never reads
    /// WP-20's GKNW legacy-import witness.
    /// </summary>
    internal sealed class LegacyConversionArtifactEvidenceRefusal : ICompleteCheckpointNativeArtifactEvidenceProvider
    {
        internal const string Reason =
            "legacy conversion has no native artifact evidence route; artifact-bearing candidates are refused";

        public bool TryGetEvidence(CheckpointManifest manifest, ArtifactCustodyLedger ledger,
            byte[] exactNativeData, ulong savedHostSteamId,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> capsules,
            IReadOnlyList<CampaignCharacterRecordFrame> frames, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
            out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            out string refusal)
        {
            worldNodes = null;
            savedHostShadow = null;
            refusal = Reason;
            return false;
        }
    }
}
