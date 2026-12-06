using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public sealed partial class CampaignCharacterOwnerHistory
    {
        internal bool MatchesOriginClaim(LegacyConversionClaim claim)
        {
            if (claim == null || claim.HostSteamId != OwnerSteamId) return false;
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create())
                digest = algorithm.ComputeHash(claim.GetEncodedBytes());
            byte[] retained = GetOriginClaimSha256();
            int difference = 0;
            for (int i = 0; i < retained.Length; i++) difference |= retained[i] ^ digest[i];
            return difference == 0;
        }

        /// <summary>
        /// Mints history only while the exact native-import load witness is
        /// current and bound to the claimed source. Decoding a stored history
        /// never calls this method and never needs the source claim to be present.
        /// </summary>
        internal static bool TryCreateForAdmittedImport(
            LegacyConversionClaim claim,
            LegacyNativeImportWitness admittedWitness,
            ulong ownerSteamId,
            IReadOnlyList<string> completedIds,
            IReadOnlyList<int> completionCounters,
            IReadOnlyList<string> completedFullyIds,
            float maxVersion,
            out CampaignCharacterOwnerHistory history,
            out CampaignCharacterOwnerHistoryFailure failure)
        {
            history = null;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidOwner;
            if (claim == null || ownerSteamId == 0UL || claim.HostSteamId != ownerSteamId ||
                admittedWitness == null || admittedWitness.LocalOwner != ownerSteamId)
                return false;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidClaimDigest;
            if (!admittedWitness.IsRequiredCurrentEvidence ||
                !admittedWitness.MatchesClaim(claim) || !admittedWitness.IsCurrent())
                return false;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidMaxVersion;
            if (float.IsNaN(maxVersion) || float.IsInfinity(maxVersion)) return false;

            string[] frozenIds;
            int[] frozenCounters;
            string[] frozenFully;
            try
            {
                if (completedIds == null || completionCounters == null || completedFullyIds == null)
                {
                    failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
                    return false;
                }
                int idsCount = completedIds.Count;
                int countersCount = completionCounters.Count;
                int fullyCount = completedFullyIds.Count;
                if (idsCount < 0 || idsCount > MaximumVectorEntries ||
                    countersCount != idsCount || fullyCount < 0 || fullyCount > MaximumVectorEntries)
                {
                    failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
                    return false;
                }
                frozenIds = new string[idsCount];
                frozenCounters = new int[countersCount];
                frozenFully = new string[fullyCount];
                for (int i = 0; i < idsCount; i++)
                {
                    frozenIds[i] = completedIds[i];
                    frozenCounters[i] = completionCounters[i];
                }
                for (int i = 0; i < fullyCount; i++) frozenFully[i] = completedFullyIds[i];
            }
            catch (Exception)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
                return false;
            }
            if (!admittedWitness.IsCurrent())
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidClaimDigest;
                return false;
            }

            uint maxVersionBits = BitConverter.ToUInt32(BitConverter.GetBytes(maxVersion), 0);
            byte[] claimDigest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    claimDigest = algorithm.ComputeHash(claim.GetEncodedBytes());
            }
            catch (Exception)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidClaimDigest;
                return false;
            }
            if (!Validate(ownerSteamId, claimDigest, maxVersionBits,
                    frozenIds, frozenCounters, frozenFully, out failure)) return false;
            if (!CampaignCharacterOwnerHistoryCodec.TryEncodeFields(ownerSteamId,
                    claimDigest, maxVersionBits, frozenIds, frozenCounters, frozenFully,
                    out byte[] encoded, out failure)) return false;
            history = new CampaignCharacterOwnerHistory(ownerSteamId, claimDigest,
                maxVersionBits, frozenIds, frozenCounters, frozenFully, encoded);
            failure = CampaignCharacterOwnerHistoryFailure.None;
            return true;
        }
    }
}
