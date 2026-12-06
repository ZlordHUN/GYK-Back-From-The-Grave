using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum PlayerCampaignBaselineApplyResult
    {
        Deferred,
        Applied,
        Stale
    }

    /// <summary>
    /// Readiness application policy shared by the native adapter and its
    /// boundary-double harness. Identity facts are freshly captured by the
    /// caller; callbacks then pin the native roots across installation/readback.
    /// </summary>
    internal static class PlayerCampaignBaselineApply
    {
        internal static PlayerCampaignBaselineApplyResult TryApply(
            PlayerCampaignBaselineSnapshot snapshot,
            ulong outerSequence,
            ulong localActorSteamId,
            ulong hostSteamId,
            ulong authenticatedSenderSteamId,
            bool currentClientSessionBound,
            bool exactReadyRequest,
            bool currentTransportNonceMatches,
            ulong latestAcceptedHostSequence,
            ulong installedCampaignRevision,
            bool hasUnresolvedCampaignMutations,
            Func<bool> isStillCurrent,
            Func<bool> isPassivelyCurrent,
            Func<bool> install,
            Func<StateOwnershipValue[]> readback,
            Func<PlayerCampaignBaselineApplyResult> publishReceipt)
        {
            if (snapshot == null || outerSequence == 0UL ||
                snapshot.Sequence != outerSequence || localActorSteamId == 0UL ||
                hostSteamId == 0UL || localActorSteamId == hostSteamId ||
                authenticatedSenderSteamId != hostSteamId ||
                snapshot.OriginSteamId != hostSteamId ||
                !currentClientSessionBound || !exactReadyRequest ||
                !currentTransportNonceMatches || isStillCurrent == null ||
                isPassivelyCurrent == null || install == null || readback == null ||
                publishReceipt == null ||
                !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(
                    snapshot.CopyValues()))
                return PlayerCampaignBaselineApplyResult.Deferred;

            if (snapshot.Sequence <= latestAcceptedHostSequence ||
                snapshot.CampaignRevision < installedCampaignRevision)
                return PlayerCampaignBaselineApplyResult.Stale;

            if (hasUnresolvedCampaignMutations || !IsCurrent(isStillCurrent))
                return PlayerCampaignBaselineApplyResult.Deferred;

            try
            {
                if (!install() || !IsCurrent(isStillCurrent))
                    return PlayerCampaignBaselineApplyResult.Deferred;

                StateOwnershipValue[] installed = readback();
                if (!PlayerCampaignBaselineCodec.SameProjection(
                        snapshot.CopyValues(), installed) ||
                    !IsCurrent(isPassivelyCurrent))
                    return PlayerCampaignBaselineApplyResult.Deferred;

                // The adapter's publisher changes only its private receipt,
                // revision and sequence cursors; it must not call native code.
                return publishReceipt();
            }
            catch (Exception)
            {
                // A partially completed native setter sequence has no receipt.
                // The adapter may retry only after proving the current bag is
                // the exact prefix written for this same immutable offer and
                // pinned roots; every other partial state remains deferred.
                return PlayerCampaignBaselineApplyResult.Deferred;
            }
        }

        internal static bool HasUnresolvedCampaignMutations(
            StateOwnershipValue[] hostProjection,
            StateOwnershipValue[] previousInstalledProjection,
            StateOwnershipValue[] currentProjection,
            StateOwnershipValue[] latestPendingOfferProjection,
            int pendingOfferCount)
        {
            if (pendingOfferCount < 0 || pendingOfferCount > 64 ||
                !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(hostProjection) ||
                !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(currentProjection) ||
                (previousInstalledProjection != null &&
                 !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(previousInstalledProjection)) ||
                (latestPendingOfferProjection != null &&
                 !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(latestPendingOfferProjection)))
                return true;

            if (pendingOfferCount != 0)
                return true;

            if (previousInstalledProjection == null)
                return !PlayerCampaignBaselineCodec.SameProjection(
                    hostProjection, currentProjection);

            // A canonical, authenticated host checkpoint can already include
            // the guest's current value even though the guest's earlier
            // installed baseline differs. That is converged state, not a
            // mutation the guest still needs to send. Keep a retained local
            // offer above as unresolved; the caller supplies one only while
            // its journal has an entry.
            if (latestPendingOfferProjection == null &&
                PlayerCampaignBaselineCodec.SameProjection(
                    hostProjection, currentProjection))
                return false;

            var keys = new HashSet<string>(StringComparer.Ordinal);
            AddKeys(keys, previousInstalledProjection);
            AddKeys(keys, currentProjection);
            if (latestPendingOfferProjection != null)
                AddKeys(keys, latestPendingOfferProjection);

            foreach (string key in keys)
            {
                float installed = GetValue(previousInstalledProjection, key);
                float desired = GetValue(currentProjection, key);
                bool hasOffered = latestPendingOfferProjection != null;
                float offered = hasOffered
                    ? GetValue(latestPendingOfferProjection, key)
                    : 0f;
                if (StateOwnershipPolicy.IsPendingPlayerGameResCampaignMutation(
                        key, installed, hasOffered, offered, desired))
                    return true;
            }

            return false;
        }

        private static bool IsCurrent(Func<bool> predicate)
        {
            try { return predicate(); }
            catch (Exception) { return false; }
        }

        private static void AddKeys(
            HashSet<string> keys,
            StateOwnershipValue[] values)
        {
            for (int index = 0; index < values.Length; index++)
                keys.Add(values[index].Key);
        }

        private static float GetValue(
            StateOwnershipValue[] values,
            string key)
        {
            int low = 0;
            int high = values.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int comparison = string.CompareOrdinal(values[middle].Key, key);
                if (comparison == 0)
                    return values[middle].Value;
                if (comparison < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return 0f;
        }
    }
}
