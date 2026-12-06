using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Host side of a newcomer enrollment into an existing campaign. It
        /// admits one uploaded newcomer body only when that body is
        /// byte-identical to the canonical fresh body this host derives from:
        /// <list type="bullet">
        /// <item>its own live native fresh recipe;</item>
        /// <item>the newcomer's Steam ID;</item>
        /// <item>the position the caller supplies, which must be the start
        /// point of the newcomer facts (this method does not read the head or
        /// the facts; the publisher checks the position again against the
        /// facts' start point);</item>
        /// <item>the appearance decoded from the upload.</item>
        /// </list>
        /// The newcomer controls only its appearance. Unlike H2 there is no
        /// committed fresh host body to verify the recipe against: a newcomer
        /// joins under the current native fresh defaults, which its own
        /// installation must reproduce bit for bit. The caller must already
        /// have bound <paramref name="newcomerSteamId"/> to the authenticated
        /// sender and its exact enrollment slot.
        /// </summary>
        internal bool TryAdmitCampaignNewcomerProfile(NativeFreshPersonalRecipe hostRecipe,
            ulong hostSteamId, object exactOwner, ulong newcomerSteamId, Guid enrollmentId,
            CampaignRevisionReference baseHead, float x, float y, float z,
            byte[] uploadedBody, Func<bool> current,
            out CampaignNewcomerAdmission admission, out string refusal)
        {
            admission = null;
            Func<bool> live = () => ReferenceEquals(Instance, this) &&
                current != null && current();
            if (!CampaignNewcomerDecodedEvidence.TryCreateFromUploadedBody(this, hostRecipe,
                    hostSteamId, exactOwner, newcomerSteamId, enrollmentId, baseHead, x, y, z,
                    uploadedBody, live, out CampaignNewcomerDecodedEvidence evidence,
                    out refusal) || evidence == null)
                return false;
            if (!CampaignNewcomerAdmission.TryCreateAfterProfileAdmission(evidence,
                    exactOwner, out CampaignNewcomerAdmission admitted) ||
                admitted == null || !live() || !hostRecipe.IsCurrent())
            {
                refusal = "the admitted newcomer capsule could not be bound to its exact enrollment owner";
                return false;
            }
            admission = admitted;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Opaque evidence that only the complete strict check below can mint:
        /// <list type="bullet">
        /// <item>a bounded upload;</item>
        /// <item>a canonical decode under the exact newcomer identity;</item>
        /// <item>a fresh decoded shape;</item>
        /// <item>host re-derivation from its own live recipe at the
        /// caller-supplied position;</item>
        /// <item>byte equality.</item>
        /// </list>
        /// It binds the newcomer, the exact enrollment and base head, the
        /// position its body encodes, and the admitting owner. It is not
        /// transport, install, or gameplay authority.
        /// </summary>
        internal sealed class CampaignNewcomerDecodedEvidence
        {
            private readonly object owner;
            private readonly byte[] capsule;

            private CampaignNewcomerDecodedEvidence(object exactOwner, ulong ownerSteamId,
                Guid enrollmentId, CampaignRevisionReference baseHead, byte[] exactCapsule,
                float x, float y, float z)
            {
                owner = exactOwner;
                OwnerSteamId = ownerSteamId;
                EnrollmentId = enrollmentId;
                BaseHead = baseHead;
                capsule = (byte[])exactCapsule.Clone();
                X = x;
                Y = y;
                Z = z;
            }

            internal ulong OwnerSteamId { get; }
            internal Guid EnrollmentId { get; }
            internal CampaignRevisionReference BaseHead { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            internal byte[] Capsule => (byte[])capsule.Clone();
            internal bool IsBoundTo(object expectedOwner) =>
                expectedOwner != null && ReferenceEquals(owner, expectedOwner);

            internal static bool TryCreateFromUploadedBody(
                JoinerProfileManager exactManager, NativeFreshPersonalRecipe hostRecipe,
                ulong hostSteamId, object exactOwner, ulong newcomerSteamId,
                Guid enrollmentId, CampaignRevisionReference baseHead,
                float x, float y, float z, byte[] uploadedBody, Func<bool> current,
                out CampaignNewcomerDecodedEvidence evidence, out string refusal)
            {
                evidence = null;
                refusal = "the newcomer fresh profile was not admitted";
                bool Live() => exactManager != null &&
                    ReferenceEquals(Instance, exactManager) && current != null &&
                    current() && hostRecipe != null && hostRecipe.IsCurrent();
                // Bound the upload before cloning, decoding, or any callback.
                if (exactOwner == null || newcomerSteamId == 0UL || hostSteamId == 0UL ||
                    newcomerSteamId == hostSteamId || enrollmentId == Guid.Empty ||
                    baseHead == null || baseHead.Revision < 2UL ||
                    baseHead.Revision == ulong.MaxValue ||
                    !IsFinitePosition(x) || !IsFinitePosition(y) || !IsFinitePosition(z) ||
                    uploadedBody == null || uploadedBody.Length == 0 ||
                    uploadedBody.Length > MaximumNativeBootstrapEntrantBodyBytes || !Live())
                    return false;

                byte[] body;
                try { body = (byte[])uploadedBody.Clone(); }
                catch (Exception) { return false; }

                CampaignCharacterRecordFailure failure =
                    CampaignCharacterRecordFailure.InvalidProfileBody;
                JoinerProfile decoded = null;
                if (!TryFrameEntrantCapsule(newcomerSteamId, body, out byte[] frozenCapsule) ||
                    !JoinerProfile.TryDeserializeCheckpointCharacter(frozenCapsule,
                        newcomerSteamId, Live, out decoded, out failure) ||
                    decoded == null || !Live())
                {
                    refusal = "the uploaded newcomer body failed canonical checkpoint decoding: " +
                        failure;
                    return false;
                }

                CharacterCosmeticsState appearance = decoded.EntrantDecodedAppearance;
                if (appearance == null || !decoded.IsDecodedFreshEntrantShape(newcomerSteamId))
                {
                    refusal = "the uploaded newcomer body is not a fresh revision-one character";
                    return false;
                }

                if (!JoinerProfile.TryCreateNativeBootstrapEntrantFresh(hostRecipe,
                        newcomerSteamId, x, y, z, appearance, Live,
                        out JoinerProfile expected, out refusal) || expected == null ||
                    !expected.TryFreezeNativeBootstrapEntrantProfileBody(newcomerSteamId,
                        Live, out byte[] expectedBody, out _) || !Live())
                {
                    if (string.IsNullOrEmpty(refusal))
                        refusal = "the host could not derive the expected newcomer fresh body";
                    return false;
                }

                if (!BytesEqualConstant(body, expectedBody))
                {
                    refusal = "the uploaded newcomer body differs from the exact native fresh defaults or the supplied position";
                    return false;
                }

                evidence = new CampaignNewcomerDecodedEvidence(exactOwner, newcomerSteamId,
                    enrollmentId, baseHead, frozenCapsule, x, y, z);
                if (Live())
                {
                    refusal = string.Empty;
                    return true;
                }
                evidence = null;
                refusal = "the newcomer admission owner changed while minting evidence";
                return false;
            }

            private static bool IsFinitePosition(float value) =>
                !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
