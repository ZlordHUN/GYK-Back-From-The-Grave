using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Immutable native profile body content frozen before quest initialization.
    /// It deliberately carries no character revision, checkpoint membership,
    /// ledger sidecars, install permit, or mutation authority.
    /// </summary>
    internal sealed class NativeBootstrapProfileBodyContent
    {
        private readonly byte[] body;
        private readonly byte[] digest;

        private NativeBootstrapProfileBodyContent(
            ulong ownerSteamId,
            ushort profileFormatVersion,
            byte[] ownedBody,
            byte[] ownedDigest)
        {
            OwnerSteamId = ownerSteamId;
            ProfileFormatVersion = profileFormatVersion;
            body = ownedBody;
            digest = ownedDigest;
        }

        internal ulong OwnerSteamId { get; }
        internal ushort ProfileFormatVersion { get; }
        internal int BodyLength => body.Length;
        internal byte[] GetProfileBody() => (byte[])body.Clone();
        internal byte[] GetProfileBodyDigest() => (byte[])digest.Clone();

        internal static bool TryCreateContent(
            ulong ownerSteamId,
            ushort profileFormatVersion,
            byte[] exactProfileBody,
            out NativeBootstrapProfileBodyContent content)
        {
            content = null;
            if (ownerSteamId == 0UL ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(profileFormatVersion) ||
                exactProfileBody == null || exactProfileBody.Length == 0 ||
                exactProfileBody.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                return false;
            try
            {
                byte[] frozenBody = (byte[])exactProfileBody.Clone();
                byte[] bodyDigest;
                using (SHA256 algorithm = SHA256.Create())
                    bodyDigest = algorithm.ComputeHash(frozenBody);
                content = new NativeBootstrapProfileBodyContent(
                    ownerSteamId, profileFormatVersion, frozenBody, bodyDigest);
                return true;
            }
            catch (Exception)
            {
                content = null;
                return false;
            }
        }
    }
}
