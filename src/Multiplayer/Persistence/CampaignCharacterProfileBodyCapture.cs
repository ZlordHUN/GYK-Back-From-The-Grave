using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Immutable, bounded native-profile body content captured for one owner
    /// and character revision. This snapshot permits exact passive sidecar
    /// construction; it is not a campaign ledger, selected-checkpoint proof,
    /// install permit, or mutation authority.
    /// </summary>
    public sealed class CampaignCharacterProfileBodyCapture
    {
        private readonly byte[] body;
        private readonly byte[] digest;

        internal CampaignCharacterProfileBodyCapture(ulong ownerSteamId,
            ulong characterRevision, ushort profileFormatVersion,
            byte[] ownedBody, byte[] ownedDigest)
        {
            OwnerSteamId = ownerSteamId;
            CharacterRevision = characterRevision;
            ProfileFormatVersion = profileFormatVersion;
            body = ownedBody;
            digest = ownedDigest;
        }

        public ulong OwnerSteamId { get; }
        public ulong CharacterRevision { get; }
        public ushort ProfileFormatVersion { get; }
        public int BodyLength => body.Length;
        public byte[] GetProfileBody() => (byte[])body.Clone();
        public byte[] GetProfileBodyDigest() => (byte[])digest.Clone();

        public static bool TryCreateContent(ulong ownerSteamId,
            ulong characterRevision, ushort profileFormatVersion,
            byte[] exactProfileBody,
            out CampaignCharacterProfileBodyCapture capture)
        {
            capture = null;
            if (ownerSteamId == 0UL || characterRevision == 0UL ||
                !CampaignCharacterRecordCodec.IsSupportedProfileFormatVersion(
                    profileFormatVersion) ||
                exactProfileBody == null || exactProfileBody.Length == 0 ||
                exactProfileBody.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                return false;
            try
            {
                byte[] frozenBody = (byte[])exactProfileBody.Clone();
                byte[] bodyDigest;
                using (SHA256 algorithm = SHA256.Create())
                    bodyDigest = algorithm.ComputeHash(frozenBody);
                capture = new CampaignCharacterProfileBodyCapture(ownerSteamId,
                    characterRevision, profileFormatVersion, frozenBody, bodyDigest);
                return true;
            }
            catch (Exception)
            {
                capture = null;
                return false;
            }
        }
    }
}
