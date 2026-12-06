using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One entrant's fresh format-18 revision-1 capsule after strict profile
    /// admission. It binds the entrant, the exact bootstrap and H1 reference, and
    /// the opaque enrollment owner that admitted it. It is content-only: it grants
    /// no transport, install, selection, or gameplay authority.
    /// </summary>
    internal sealed class NativeBootstrapH2EntrantAdmission :
        INativeBootstrapEntrantAdmission
    {
        private readonly byte[] capsule;
        private readonly byte[] bodyDigest;
        private readonly object exactOwner;

        private NativeBootstrapH2EntrantAdmission(ulong ownerSteamId,
            Guid bootstrapId, CampaignRevisionReference h1Reference,
            byte[] ownedCapsule, byte[] ownedBodyDigest, float x, float y, float z,
            object ownedOwner)
        {
            OwnerSteamId = ownerSteamId;
            BootstrapId = bootstrapId;
            H1Reference = h1Reference;
            capsule = (byte[])ownedCapsule.Clone();
            bodyDigest = (byte[])ownedBodyDigest.Clone();
            X = x;
            Y = y;
            Z = z;
            exactOwner = ownedOwner;
        }

        public ulong OwnerSteamId { get; }
        internal Guid BootstrapId { get; }
        internal CampaignRevisionReference H1Reference { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
        internal byte[] CopyCapsule() => (byte[])capsule.Clone();
        internal byte[] CopyProfileBodyDigest() => (byte[])bodyDigest.Clone();

        public bool IsBoundTo(object owner, Guid expectedBootstrapId,
            CampaignRevisionReference expectedH1Reference) =>
            owner != null && ReferenceEquals(exactOwner, owner) &&
            expectedBootstrapId != Guid.Empty && BootstrapId == expectedBootstrapId &&
            expectedH1Reference != null && H1Reference != null &&
            H1Reference.Equals(expectedH1Reference);

        /// <summary>
        /// The production factory accepts only evidence minted by the profile
        /// manager after the uploaded body equalled the host-derived canonical
        /// fresh body. It repeats the structural capsule checks and binds the
        /// exact admitting owner.
        /// </summary>
        internal static bool TryCreateAfterProfileAdmission(
            JoinerProfileManager.NativeBootstrapH2DecodedEntrantEvidence evidence,
            object exactOwner, out NativeBootstrapH2EntrantAdmission admission)
        {
            admission = null;
            if (evidence == null || exactOwner == null || !evidence.IsBoundTo(exactOwner))
                return false;
            return TryCreateValidated(evidence.OwnerSteamId, evidence.BootstrapId,
                evidence.H1Reference, evidence.Capsule, evidence.X, evidence.Y,
                evidence.Z, exactOwner, out admission);
        }

#if CHECKPOINT_DURABILITY_TEST_SEAM
        // The storage-only suite does not link JoinerProfileManager or execute
        // the profile decoder. Keep this fabricated receipt factory out of
        // product builds and never treat it as fresh-profile proof.
        internal static bool TryCreateForStorageTests(ulong expectedOwner,
            Guid bootstrapId, CampaignRevisionReference h1Reference,
            byte[] exactCapsule, float x, float y, float z, object owner,
            out NativeBootstrapH2EntrantAdmission admission) =>
            TryCreateValidated(expectedOwner, bootstrapId, h1Reference,
                exactCapsule, x, y, z, owner, out admission);
#endif

        /// <summary>
        /// Shared structural admission for every factory: an exact v2 capsule at
        /// revision 1 for the claimed entrant, format 18, empty grant and
        /// artifact sidecars, and the supplied body digest. Profile semantics
        /// (fresh defaults, position, cosmetics) belong to the caller that
        /// decoded the body; this check never substitutes for that decode.
        /// </summary>
        private static bool TryCreateValidated(ulong expectedOwner,
            Guid bootstrapId, CampaignRevisionReference h1Reference,
            byte[] exactCapsule, float x, float y, float z, object owner,
            out NativeBootstrapH2EntrantAdmission admission)
        {
            admission = null;
            if (expectedOwner == 0UL || bootstrapId == Guid.Empty ||
                h1Reference == null || h1Reference.Revision != 1UL || owner == null ||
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
                byte[] digest = Hash(body);
                admission = new NativeBootstrapH2EntrantAdmission(expectedOwner,
                    bootstrapId, h1Reference, exactCapsule, digest, x, y, z, owner);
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
