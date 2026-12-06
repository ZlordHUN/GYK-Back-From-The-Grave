using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        internal static bool TryReadTypedCapsule(byte[] encodedCapsule,
            ulong expectedSteamId, Func<bool> isCurrent,
            out CampaignCharacterRecordFrame frame,
            out CheckpointCharacterPosition position,
            out PersonalMixedStatResiduals residuals,
            out bool hasExactResiduals,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            position = null;
            residuals = null;
            hasExactResiduals = false;
            if (!JoinerProfile.TryDeserializeCheckpointCharacter(encodedCapsule,
                    expectedSteamId, isCurrent, out JoinerProfile parsed, out failure))
                return false;
            if (parsed == null || parsed.SourceCapsuleCustody == null ||
                parsed.SourceCapsuleCustody.OwnerSteamId != expectedSteamId ||
                parsed.CapsuleCharacterSteamId != expectedSteamId ||
                !parsed.TryGetCheckpointPosition(out float x, out float y, out float z))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                return false;
            }
            frame = parsed.SourceCapsuleCustody.Frame;
            position = new CheckpointCharacterPosition(expectedSteamId, false, x, y, z);
            if (CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(parsed.CapsuleSourceFormatVersion))
            {
                if (parsed.CapsuleMixedStatResiduals == null)
                {
                    frame = null;
                    position = null;
                    failure = CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                residuals = parsed.CapsuleMixedStatResiduals;
                hasExactResiduals = true;
            }
            failure = CampaignCharacterRecordFailure.None;
            return frame != null;
        }
    }
}
