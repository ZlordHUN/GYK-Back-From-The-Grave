using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The exact game-bound native artifact-evidence provider. It receives the
    /// staged checkpoint's manifest and its custody ledger, the exact staged
    /// GameSave bytes, the saved host, one immutable capsule snapshot and one
    /// admitted character frame per staged character (index-aligned), and must
    /// decode those exact bytes to supply the native world-item nodes and the
    /// saved-host shadow. It must never fabricate a node and must refuse when it
    /// cannot prove them. The standard admission binds the returned evidence to
    /// the staged descriptors and runs
    /// <see cref="ArtifactProjectionClosure.TryValidateContent"/> itself. When no
    /// provider is supplied, a checkpoint carrying any artifact evidence is
    /// refused explicitly: publication never assumes the native world is empty.
    /// </summary>
    internal interface ICompleteCheckpointNativeArtifactEvidenceProvider
    {
        bool TryGetEvidence(CheckpointManifest manifest, ArtifactCustodyLedger ledger,
            byte[] exactNativeData, ulong savedHostSteamId,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> capsules,
            IReadOnlyList<CampaignCharacterRecordFrame> frames, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
            out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            out string refusal);
    }
}
