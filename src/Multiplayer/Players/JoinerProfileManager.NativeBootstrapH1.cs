using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Decodes the exact retained fresh format-18 body through the existing
        /// native profile reader and mints the H1 profile receipt only when the
        /// parsed personal grant/inventory/toolbelt/overhead fields are empty.
        /// No profile bytes are rewritten or stripped to manufacture genesis.
        /// </summary>
        internal bool TryAdmitNativeBootstrapH1Profile(
            NativeCampaignBootstrapCoordinator.Attempt attempt,
            NativeCampaignBootstrapCoordinator.NativePayloadOwner payloadOwner,
            out NativeBootstrapH1FreshProfileAdmission admission,
            out string refusal)
        {
            admission = null;
            refusal = "the exact native fresh profile was not admitted for H1";
            NativeBootstrapProfileBodyContent exactContent =
                attempt?.FreshBootstrapProfileContent;
            if (!ReferenceEquals(Instance, this) || attempt == null ||
                payloadOwner == null || exactContent == null ||
                !attempt.IsNativeBootstrapH1Current(payloadOwner) ||
                exactContent.OwnerSteamId == 0UL ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(exactContent.ProfileFormatVersion))
                return false;

            Func<bool> current = () => ReferenceEquals(Instance, this) &&
                attempt.IsNativeBootstrapH1Current(payloadOwner) &&
                ReferenceEquals(attempt.FreshBootstrapProfileContent, exactContent);
            if (!current()) return false;

            byte[] body = exactContent.GetProfileBody();
            byte[] bodyDigest = exactContent.GetProfileBodyDigest();
            if (body == null || bodyDigest == null || bodyDigest.Length != 32 ||
                !CampaignCharacterArtifactProjectionSection.CreateEmpty(
                    exactContent.OwnerSteamId, 1UL, bodyDigest,
                    out CampaignCharacterArtifactProjectionSection artifactSection,
                    out _) || !current())
                return false;

            CampaignCharacterCapsuleGrantReceipts grantReceipts;
            try
            {
                grantReceipts = CampaignCharacterCapsuleGrantReceipts.CreateEmpty(
                    exactContent.OwnerSteamId, 1UL);
            }
            catch (Exception) { return false; }
            if (!CampaignCharacterRecordCodec.TryEncodeCapsuleV2(
                    exactContent.OwnerSteamId, 1UL,
                    exactContent.ProfileFormatVersion, body, grantReceipts,
                    artifactSection, out CampaignCharacterRecordFrame frame, out _) ||
                frame == null || !current())
                return false;

            byte[] capsule = frame.GetEncodedBytes();
            if (attempt.FreshProfileSourceSnapshot == null ||
                !NativeBootstrapH1DecodedProfileEvidence.TryCreateFromExactDecodedCapsule(
                    attempt, payloadOwner, exactContent, capsule,
                    attempt.FreshProfileSourceSnapshot?.Position ?? default(Vector3),
                    out NativeBootstrapH1DecodedProfileEvidence decodedEvidence) ||
                decodedEvidence == null || !current())
            {
                refusal = "the decoded fresh H1 profile contains a personal receipt, inventory, toolbelt, overhead payload, or invalid position";
                return false;
            }

            if (!NativeBootstrapH1FreshProfileAdmission.TryCreateAfterProfileAdmission(
                    decodedEvidence, attempt, payloadOwner,
                    out admission) || admission == null || !current())
            {
                admission = null;
                refusal = "the exact decoded H1 capsule no longer matched the retained profile body";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

    }
}
