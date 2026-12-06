using System;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A format-18 host profile parsed by the real checkpoint profile reader
    /// while its native Attempt remained current. The capsule is immutable and
    /// sidecar-empty; this receipt proves only the bounded bootstrap profile
    /// predicate, not playable admission or permission to install/select it.
    /// </summary>
    internal sealed class NativeBootstrapH1FreshProfileAdmission
    {
        private readonly byte[] capsule;
        private readonly byte[] bodyDigest;
        private readonly object exactAttempt;
        private readonly object exactPayloadOwner;
        private readonly NativeBootstrapProfileBodyContent exactContent;

        private NativeBootstrapH1FreshProfileAdmission(ulong ownerSteamId,
            byte[] ownedCapsule, byte[] ownedBodyDigest, float x, float y, float z,
            NativeBootstrapProfileBodyContent exactContent,
            object ownedAttempt, object ownedPayloadOwner)
        {
            OwnerSteamId = ownerSteamId;
            capsule = (byte[])ownedCapsule.Clone();
            bodyDigest = (byte[])ownedBodyDigest.Clone();
            X = x;
            Y = y;
            Z = z;
            this.exactContent = exactContent;
            exactAttempt = ownedAttempt;
            exactPayloadOwner = ownedPayloadOwner;
        }

        internal ulong OwnerSteamId { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
        internal NativeBootstrapProfileBodyContent ExactContent => exactContent;
        internal byte[] CopyCapsule() => (byte[])capsule.Clone();
        internal byte[] CopyProfileBodyDigest() => (byte[])bodyDigest.Clone();
        internal bool MatchesExactCapsule(byte[] candidate) =>
            BytesEqual(candidate, capsule);

        internal bool IsBoundTo(object attempt, object payloadOwner) =>
            attempt != null && payloadOwner != null &&
            ReferenceEquals(exactAttempt, attempt) &&
            ReferenceEquals(exactPayloadOwner, payloadOwner);

        /// <summary>
        /// This production factory accepts only evidence minted by the exact
        /// manager/Attempt profile decode path. It repeats capsule, owner,
        /// version, sidecar, body, and digest binding before minting the
        /// immutable publication admission.
        /// </summary>
        internal static bool TryCreateAfterProfileAdmission(
            JoinerProfileManager.NativeBootstrapH1DecodedProfileEvidence evidence,
            object exactAttempt, object exactPayloadOwner,
            out NativeBootstrapH1FreshProfileAdmission admission)
        {
            admission = null;
            if (evidence == null || !evidence.IsBoundTo(exactAttempt,
                    exactPayloadOwner) || evidence.ExactContent == null ||
                evidence.ExactContent.OwnerSteamId == 0UL ||
                evidence.Capsule == null ||
                evidence.ExactContent.OwnerSteamId != evidence.OwnerSteamId ||
                !TryCreateValidated(evidence.ExactContent, evidence.Capsule,
                    evidence.OwnerSteamId, evidence.X, evidence.Y, evidence.Z,
                    exactAttempt, exactPayloadOwner, out admission))
                return false;
            return true;
        }

#if CHECKPOINT_DURABILITY_TEST_SEAM
        // The storage-only suite does not link JoinerProfileManager or execute
        // the native profile decoder. Keep its fabricated content receipt
        // factory out of product builds and do not treat it as profile proof.
        internal static bool TryCreateForStorageTests(
            NativeBootstrapProfileBodyContent exactContent, byte[] exactCapsule,
            ulong expectedOwner, float x, float y, float z,
            object testAttempt, object testPayloadOwner,
            out NativeBootstrapH1FreshProfileAdmission admission) =>
            TryCreateValidated(exactContent, exactCapsule, expectedOwner,
                x, y, z, testAttempt, testPayloadOwner, out admission);
#endif

        private static bool TryCreateValidated(
            NativeBootstrapProfileBodyContent exactContent, byte[] exactCapsule,
            ulong expectedOwner, float x, float y, float z,
            object exactAttempt, object exactPayloadOwner,
            out NativeBootstrapH1FreshProfileAdmission admission)
        {
            admission = null;
            if (exactAttempt == null || exactPayloadOwner == null ||
                exactContent == null || exactContent.OwnerSteamId == 0UL ||
                exactContent.OwnerSteamId != expectedOwner ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(exactContent.ProfileFormatVersion) ||
                exactCapsule == null ||
                !CampaignCharacterRecordCodec.TryDecodeOpaque(exactCapsule,
                    out CampaignCharacterRecordFrame frame, out _) ||
                frame.EncodingVersion != CampaignCharacterRecordCodec.CapsuleV2Version ||
                frame.SteamId != expectedOwner || frame.CharacterRevision != 1UL ||
                frame.ProfileFormatVersion != exactContent.ProfileFormatVersion ||
                frame.GrantReceipts == null || frame.GrantReceipts.Count != 0 ||
                frame.ArtifactProjections == null || frame.ArtifactProjections.Count != 0 ||
                !BytesEqual(frame.GetProfileBody(), exactContent.GetProfileBody()))
                return false;
            try
            {
                byte[] bodyDigest = exactContent.GetProfileBodyDigest();
                if (bodyDigest == null || bodyDigest.Length != 32 ||
                    !BytesEqual(bodyDigest, Hash(frame.GetProfileBody()))) return false;
                admission = new NativeBootstrapH1FreshProfileAdmission(expectedOwner,
                    exactCapsule, bodyDigest, x, y, z, exactContent,
                    exactAttempt, exactPayloadOwner);
                return true;
            }
            catch (Exception) { admission = null; return false; }
        }

        private static byte[] Hash(byte[] value)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
