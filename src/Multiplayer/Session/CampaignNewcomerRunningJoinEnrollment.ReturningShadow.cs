using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed partial class CampaignNewcomerRunningJoinEnrollment
    {
        /// <summary>
        /// Logs what the carry-forward decision would say for the joiner of
        /// this accepted running join, at the facts' exact committed head. The
        /// joiner is the request's authenticated peer. Read-only: it installs,
        /// writes and decides nothing, and a failure here ends only the
        /// observation.
        /// </summary>
        static partial void ObserveReturningShadow(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            object nativeSlot, Func<bool> stillCurrent)
        {
            try
            {
                ActorOperationSessionBinding joinSession = request?.Session;
                if (joinSession == null || facts == null || facts.BaseHead == null ||
                    request.Peer == CSteamID.Nil)
                    return;
                string slotName =
                    (nativeSlot as CheckpointNativeMaterializationReadReceipt)?.Record?.Basename;

                // Only a claim already recorded on a local record may be read;
                // a remote joiner's claim never exists on this host, so that
                // actor reads NoClaim until a transport carries its record.
                Func<ulong, CharacterRecordLineage> claimOf = null;
                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                if (profiles != null)
                {
                    claimOf = actor =>
                        profiles.TryGetRecordedReturningClaim(actor,
                            out CharacterRecordLineage recorded) ? recorded : null;
                }
                string storeRoot = null;
                try
                {
                    if (facts.Selection != null && !string.IsNullOrEmpty(facts.CatalogRoot))
                        storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                            facts.CatalogRoot, facts.Selection.StoreId);
                }
                catch (Exception)
                {
                    storeRoot = null;
                }

                ReturningCharacterShadow.Observe(new ReturningShadowObservation(
                    ReturningShadowTrigger.RunningJoin, facts.BaseHead,
                    joinSession.HostSteamId, joinSession.LobbyId, joinSession.Epoch,
                    slotName, new[] { request.Peer.m_SteamID }, facts.IsNewcomer,
                    stillCurrent, line => CoopMod.Logger.LogInfo(line),
                    claimOf: claimOf, storeRoot: storeRoot));
            }
            catch (Exception ex)
            {
                try
                {
                    CoopMod.Logger.LogInfo(ReturningShadowEntry.LinePrefix +
                        "observation failed safely: " + ex.GetType().Name);
                }
                catch (Exception) { }
            }
        }
    }
}
