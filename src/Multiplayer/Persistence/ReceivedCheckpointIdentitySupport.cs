using System;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Immutable identity support bound to one Offer admitted by the receiver's
    /// real opcode-124 path. This is content custody only; it grants no session,
    /// load, actor, or gameplay authority.
    /// </summary>
    internal sealed class ReceivedCheckpointIdentitySupport
    {
        private readonly SaveTransferManager.AuthenticatedOfferAdmission admission;
        private readonly byte[] encodedSupport;
        private readonly byte[] supportDigest;
        private readonly byte[] encodedWitness;
        private readonly byte[] witnessDigest;
        private readonly byte[] containerDigest;
        private readonly byte[] legacyOriginBytes;
        private readonly byte[] fingerprint;

        private ReceivedCheckpointIdentitySupport(
            SaveTransferManager.AuthenticatedOfferAdmission ownedAdmission,
            byte[] ownedSupport, byte[] ownedSupportDigest,
            byte[] ownedWitness, byte[] ownedWitnessDigest,
            byte[] ownedContainerDigest, byte[] ownedLegacyOriginBytes,
            byte[] ownedFingerprint)
        {
            admission = ownedAdmission;
            Reference = ownedAdmission.Reference;
            TransferId = ownedAdmission.TransferId;
            ContainerLength = checked((long)ownedAdmission.ContainerLength);
            NativeSaveFolder = ownedAdmission.NativeSaveFolder;
            encodedSupport = (byte[])ownedSupport.Clone();
            supportDigest = (byte[])ownedSupportDigest.Clone();
            encodedWitness = (byte[])ownedWitness.Clone();
            witnessDigest = (byte[])ownedWitnessDigest.Clone();
            containerDigest = (byte[])ownedContainerDigest.Clone();
            legacyOriginBytes = ownedLegacyOriginBytes == null ? null
                : (byte[])ownedLegacyOriginBytes.Clone();
            fingerprint = (byte[])ownedFingerprint.Clone();
        }

        internal CampaignRevisionReference Reference { get; }
        internal Guid TransferId { get; }
        internal long ContainerLength { get; }
        internal string NativeSaveFolder { get; }
        internal ulong LobbyId => admission.LobbyId;
        internal ulong HostSteamId => admission.HostSteamId;
        internal ulong SessionEpoch => admission.SessionEpoch;
        internal ulong WorldGenerationId => admission.WorldGenerationId;
        internal ulong LoadId => admission.LoadId;
        internal ulong ReceiverSteamId => admission.ReceiverSteamId;

        internal byte[] GetEncodedSupport() => (byte[])encodedSupport.Clone();
        internal byte[] GetSupportDigest() => (byte[])supportDigest.Clone();
        internal byte[] GetEncodedWitness() => (byte[])encodedWitness.Clone();
        internal byte[] GetWitnessDigest() => (byte[])witnessDigest.Clone();
        internal byte[] GetContainerDigest() => (byte[])containerDigest.Clone();
        /// <summary>The optional schema-4 opaque portable origin frame, or null.
        /// It is delivered to the world-entry origin reader, which alone decodes
        /// and proves claim/campaign/ancestry before any enrollment decision.</summary>
        internal byte[] GetLegacyOriginBytes()
            => legacyOriginBytes == null ? null : (byte[])legacyOriginBytes.Clone();
        internal byte[] GetFingerprint() => (byte[])fingerprint.Clone();

        internal bool IsBoundTo(SaveTransferManager.AuthenticatedOfferAdmission value)
            => ReferenceEquals(admission, value);

        internal bool HasSameContent(ReceivedCheckpointIdentitySupport other)
            => other != null && Reference != null && Reference.Equals(other.Reference) &&
                ContainerLength == other.ContainerLength &&
                BytesEqual(fingerprint, other.fingerprint);

        /// <summary>
        /// Copies and revalidates the small pure values from the closed admission.
        /// The admission itself can only be constructed by SaveTransferManager after
        /// the real receiver Offer handler checks its exact pending request row.
        /// </summary>
        internal static bool TryBind(
            SaveTransferManager.AuthenticatedOfferAdmission ownedAdmission,
            out ReceivedCheckpointIdentitySupport support)
        {
            support = null;
            if (ownedAdmission == null || ownedAdmission.TransferId == Guid.Empty ||
                ownedAdmission.LobbyId == 0 || ownedAdmission.HostSteamId == 0 ||
                ownedAdmission.SessionEpoch == 0 || ownedAdmission.WorldGenerationId == 0 ||
                ownedAdmission.LoadId == 0 || ownedAdmission.ReceiverSteamId == 0 ||
                ownedAdmission.Reference == null ||
                ownedAdmission.CampaignId == Guid.Empty ||
                string.IsNullOrWhiteSpace(ownedAdmission.NativeSaveFolder) ||
                ownedAdmission.Reference.CampaignId != ownedAdmission.CampaignId ||
                ownedAdmission.ContainerLength == 0 ||
                ownedAdmission.ContainerLength >
                    (ulong)CheckpointTransferReservationStore.MaximumContainerBytes)
                return false;

            try
            {
                byte[] encodedSupport = ownedAdmission.GetIdentitySupportBytes();
                byte[] expectedSupportDigest = ownedAdmission.GetIdentitySupportDigest();
                byte[] encodedWitness = ownedAdmission.GetWitnessBytes();
                byte[] expectedWitnessDigest = ownedAdmission.GetWitnessDigest();
                byte[] expectedContainerDigest = ownedAdmission.GetContainerDigest();
                byte[] legacyOrigin = ownedAdmission.GetLegacyOriginBytes();
                byte[] fingerprint = ownedAdmission.GetFingerprint();
                if (encodedSupport == null || encodedSupport.Length == 0 ||
                    encodedSupport.Length > CheckpointCampaignIdentitySupportCodec.MaximumEncodedBytes ||
                    expectedSupportDigest == null || expectedSupportDigest.Length != 32 ||
                    encodedWitness == null || encodedWitness.Length == 0 ||
                    encodedWitness.Length > CheckpointTransitionWitnessCodec.MaximumEncodedBytes ||
                    expectedWitnessDigest == null || expectedWitnessDigest.Length != 32 ||
                    expectedContainerDigest == null || expectedContainerDigest.Length != 32 ||
                    legacyOrigin != null && !IsLegacyOriginShaped(legacyOrigin) ||
                    fingerprint == null || fingerprint.Length != 32 ||
                    !CheckpointCampaignIdentitySupportCodec.TryDecode(encodedSupport,
                        out CampaignRevisionReference supportReference,
                        out Guid[] supportedCampaigns, out _) ||
                    !ownedAdmission.Reference.Equals(supportReference) ||
                    supportedCampaigns == null || supportedCampaigns.Length == 0 ||
                    !CheckpointCampaignIdentitySupportCodec.TryEncode(
                        ownedAdmission.Reference, supportedCampaigns,
                        out byte[] canonicalSupport) ||
                    !BytesEqual(encodedSupport, canonicalSupport) ||
                    !CheckpointTransitionWitnessCodec.TryDecode(encodedWitness,
                        out CheckpointTransitionWitness witness, out _) ||
                    witness == null ||
                    !ownedAdmission.Reference.Equals(witness.ChildReference) ||
                    !CheckpointTransitionWitnessCodec.TryEncode(witness,
                        out byte[] canonicalWitness, out _) ||
                    !BytesEqual(encodedWitness, canonicalWitness) ||
                    !BytesEqual(Hash(encodedSupport), expectedSupportDigest) ||
                    !BytesEqual(Hash(encodedWitness), expectedWitnessDigest))
                    return false;

                support = new ReceivedCheckpointIdentitySupport(ownedAdmission,
                    encodedSupport, expectedSupportDigest, encodedWitness,
                    expectedWitnessDigest, expectedContainerDigest, legacyOrigin,
                    fingerprint);
                return true;
            }
            catch (Exception)
            {
                support = null;
                return false;
            }
        }

        internal static bool TryComputeContainerDigest(CheckpointStagedCandidate candidate,
            out byte[] digest)
        {
            digest = null;
            if (candidate == null) return false;
            try
            {
                using (Stream stream = candidate.OpenContainerRead())
                using (SHA256 sha = SHA256.Create())
                {
                    digest = sha.ComputeHash(stream);
                    return digest != null && digest.Length == 32;
                }
            }
            catch (Exception)
            {
                digest = null;
                return false;
            }
        }

        private static bool IsLegacyOriginShaped(byte[] origin)
            => origin != null && origin.Length >= 5 && origin.Length <= 4096 &&
                origin[0] == (byte)'G' && origin[1] == (byte)'K' &&
                origin[2] == (byte)'L' && origin[3] == (byte)'O' &&
                origin[4] == 1;

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }
    }
}
