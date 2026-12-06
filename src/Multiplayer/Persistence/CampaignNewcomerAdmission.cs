using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One never-enrolled roster member's fresh format-18 revision-1 capsule
    /// for an existing campaign. It binds the newcomer, the exact newcomer
    /// enrollment and base head it was admitted against, and the opaque
    /// enrollment owner that admitted it. It is content-only: it grants no
    /// transport, install, selection, or gameplay authority.
    /// <para>
    /// The production factory accepts only profile-manager evidence that the
    /// uploaded body equalled the body the host re-derived at the position its
    /// caller supplied, so the body encodes exactly that position. Neither the
    /// evidence nor this admission reads the base head. The publisher checks
    /// the position again against the start point of its facts and refuses
    /// any other.
    /// </para>
    /// </summary>
    internal sealed class CampaignNewcomerAdmission : INativeBootstrapEntrantAdmission
    {
        private readonly byte[] capsule;
        private readonly byte[] bodyDigest;
        private readonly object exactOwner;

        private CampaignNewcomerAdmission(ulong ownerSteamId, Guid enrollmentId,
            CampaignRevisionReference baseHead, byte[] ownedCapsule,
            byte[] ownedBodyDigest, float x, float y, float z, object ownedOwner)
        {
            OwnerSteamId = ownerSteamId;
            EnrollmentId = enrollmentId;
            BaseHead = baseHead;
            capsule = (byte[])ownedCapsule.Clone();
            bodyDigest = (byte[])ownedBodyDigest.Clone();
            X = x;
            Y = y;
            Z = z;
            exactOwner = ownedOwner;
        }

        public ulong OwnerSteamId { get; }
        internal Guid EnrollmentId { get; }
        internal CampaignRevisionReference BaseHead { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
        internal byte[] CopyCapsule() => (byte[])capsule.Clone();
        internal byte[] CopyProfileBodyDigest() => (byte[])bodyDigest.Clone();

        public bool IsBoundTo(object owner, Guid expectedEnrollmentId,
            CampaignRevisionReference expectedBaseHead) =>
            owner != null && ReferenceEquals(exactOwner, owner) &&
            expectedEnrollmentId != Guid.Empty && EnrollmentId == expectedEnrollmentId &&
            expectedBaseHead != null && BaseHead != null &&
            BaseHead.Equals(expectedBaseHead);

        /// <summary>
        /// The production factory accepts only evidence the profile manager
        /// minted after the uploaded body equalled the host-derived canonical
        /// fresh body at the caller-supplied position, which the body therefore
        /// encodes exactly. It repeats the structural capsule checks and binds
        /// the exact admitting owner.
        /// </summary>
        internal static bool TryCreateAfterProfileAdmission(
            JoinerProfileManager.CampaignNewcomerDecodedEvidence evidence,
            object exactOwner, out CampaignNewcomerAdmission admission)
        {
            admission = null;
            if (evidence == null || exactOwner == null || !evidence.IsBoundTo(exactOwner))
                return false;
            return TryCreateValidated(evidence.OwnerSteamId, evidence.EnrollmentId,
                evidence.BaseHead, evidence.Capsule, evidence.X, evidence.Y, evidence.Z,
                exactOwner, out admission);
        }

#if CHECKPOINT_DURABILITY_TEST_SEAM
        // The storage-only suite does not link JoinerProfileManager or execute
        // the profile decoder. Keep this fabricated receipt factory out of
        // product builds and never treat it as fresh-profile proof.
        internal static bool TryCreateForStorageTests(ulong expectedOwner,
            Guid enrollmentId, CampaignRevisionReference baseHead,
            byte[] exactCapsule, float x, float y, float z, object owner,
            out CampaignNewcomerAdmission admission) =>
            TryCreateValidated(expectedOwner, enrollmentId, baseHead,
                exactCapsule, x, y, z, owner, out admission);
#endif

        /// <summary>
        /// Shared structural admission for every factory: an exact v2 capsule at
        /// revision 1 for the claimed newcomer, format 18, empty grant and
        /// artifact sidecars, and the supplied body digest. Profile semantics
        /// (fresh defaults, position, cosmetics) belong to the caller that
        /// decoded the body; this check never substitutes for that decode.
        /// </summary>
        private static bool TryCreateValidated(ulong expectedOwner,
            Guid enrollmentId, CampaignRevisionReference baseHead,
            byte[] exactCapsule, float x, float y, float z, object owner,
            out CampaignNewcomerAdmission admission)
        {
            admission = null;
            if (expectedOwner == 0UL || enrollmentId == Guid.Empty ||
                baseHead == null || baseHead.Revision == 0UL ||
                baseHead.Revision == ulong.MaxValue || owner == null ||
                exactCapsule == null || exactCapsule.Length == 0 ||
                !IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return false;
            try
            {
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(exactCapsule,
                        out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                    frame.EncodingVersion != CampaignCharacterRecordCodec.CapsuleV2Version ||
                    frame.SteamId != expectedOwner || frame.CharacterRevision != 1UL ||
                    !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(frame.ProfileFormatVersion) ||
                    frame.GrantReceipts == null || frame.GrantReceipts.Count != 0 ||
                    frame.ArtifactProjections == null || frame.ArtifactProjections.Count != 0)
                    return false;
                byte[] body = frame.GetProfileBody();
                if (body == null || body.Length == 0) return false;
                admission = new CampaignNewcomerAdmission(expectedOwner, enrollmentId,
                    baseHead, exactCapsule, Hash(body), x, y, z, owner);
                return true;
            }
            catch (Exception)
            {
                admission = null;
                return false;
            }
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static byte[] Hash(byte[] value)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }
    }
}
