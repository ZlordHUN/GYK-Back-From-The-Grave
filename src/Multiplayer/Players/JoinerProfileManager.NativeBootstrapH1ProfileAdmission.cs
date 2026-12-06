using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Opaque evidence minted only inside the real profile manager after
        /// decoding this Attempt's exact format-18 body. Its private constructor
        /// prevents a raw body/capsule/digest from claiming native freshness.
        /// </summary>
        internal sealed class NativeBootstrapH1DecodedProfileEvidence
        {
            private readonly NativeCampaignBootstrapCoordinator.Attempt attempt;
            private readonly NativeCampaignBootstrapCoordinator.NativePayloadOwner payloadOwner;
            private readonly NativeBootstrapProfileBodyContent exactContent;
            private readonly byte[] capsule;

            private NativeBootstrapH1DecodedProfileEvidence(
                NativeCampaignBootstrapCoordinator.Attempt ownedAttempt,
                NativeCampaignBootstrapCoordinator.NativePayloadOwner ownedPayloadOwner,
                NativeBootstrapProfileBodyContent ownedContent,
                byte[] ownedCapsule, ulong ownerSteamId, float x, float y, float z)
            {
                attempt = ownedAttempt;
                payloadOwner = ownedPayloadOwner;
                exactContent = ownedContent;
                capsule = (byte[])ownedCapsule.Clone();
                OwnerSteamId = ownerSteamId;
                X = x;
                Y = y;
                Z = z;
            }

            internal static bool TryCreateFromExactDecodedCapsule(
                NativeCampaignBootstrapCoordinator.Attempt attempt,
                NativeCampaignBootstrapCoordinator.NativePayloadOwner payloadOwner,
                NativeBootstrapProfileBodyContent exactContent,
                byte[] exactCapsule, Vector3 expectedPosition,
                out NativeBootstrapH1DecodedProfileEvidence evidence)
            {
                evidence = null;
                if (attempt == null || payloadOwner == null || exactContent == null ||
                    exactCapsule == null ||
                    !ReferenceEquals(attempt.FreshBootstrapProfileContent, exactContent) ||
                    exactContent.OwnerSteamId == 0UL ||
                    !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(exactContent.ProfileFormatVersion))
                    return false;

                Func<bool> current = () => ReferenceEquals(
                    attempt.FreshBootstrapProfileContent, exactContent) &&
                    attempt.IsNativeBootstrapH1Current(payloadOwner);
                if (!current() || !JoinerProfile.TryDeserializeCheckpointCharacter(
                        exactCapsule, exactContent.OwnerSteamId, current,
                        out JoinerProfile decoded, out _) || decoded == null ||
                    !current() || !JoinerProfile.TryGetFreshH1ProfileFacts(decoded,
                        exactContent.OwnerSteamId, expectedPosition,
                        out float x, out float y, out float z) || !current())
                    return false;

                evidence = new NativeBootstrapH1DecodedProfileEvidence(attempt,
                    payloadOwner, exactContent, exactCapsule,
                    exactContent.OwnerSteamId, x, y, z);
                if (current()) return true;
                evidence = null;
                return false;
            }
            internal ulong OwnerSteamId { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            internal NativeBootstrapProfileBodyContent ExactContent => exactContent;
            internal byte[] Capsule => (byte[])capsule.Clone();
            internal bool IsBoundTo(object expectedAttempt, object expectedPayloadOwner) =>
                expectedAttempt != null && expectedPayloadOwner != null &&
                ReferenceEquals(attempt, expectedAttempt) &&
                ReferenceEquals(payloadOwner, expectedPayloadOwner) && exactContent != null &&
                ReferenceEquals(attempt.FreshBootstrapProfileContent, exactContent);
        }

        private sealed partial class JoinerProfile
        {
            internal static bool TryGetFreshH1ProfileFacts(JoinerProfile decoded,
                ulong expectedOwner, Vector3 expectedPosition,
                out float x, out float y, out float z)
            {
                x = y = z = 0f;
                if (decoded == null || expectedOwner == 0UL ||
                    !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(decoded.sourceFormatVersion) ||
                    decoded.characterSteamId != expectedOwner ||
                    decoded.characterLineage != null ||
                    decoded.personalGrantReceipts == null || decoded.personalGrantReceipts.Count != 0 ||
                    decoded.inventoryItems == null || decoded.inventoryItems.Count != 0 ||
                    decoded.toolbeltItems == null || decoded.toolbeltItems.Count != 0 ||
                    !string.IsNullOrEmpty(decoded.overheadItemJson) ||
                    !decoded.TryGetCheckpointPosition(out x, out y, out z) ||
                    !SameFloatBits(expectedPosition.x, x) ||
                    !SameFloatBits(expectedPosition.y, y) ||
                    !SameFloatBits(expectedPosition.z, z))
                {
                    x = y = z = 0f;
                    return false;
                }
                return true;
            }
        }
    }
}
