using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.UI
{
    public partial class LobbyGUI
    {
        /// <summary>
        /// Logs, per roster member, what the carry-forward decision would say
        /// at the head this host start was detected over. The roster is the
        /// lobby roster the start authenticated; the head is the facts' exact
        /// committed head. Every roster actor reads NoClaim here: the selected
        /// world is not loaded yet, so no claim is read through the previously
        /// loaded world. Read-only: it installs, writes and decides nothing,
        /// and a failure here ends only the observation.
        /// </summary>
        static partial void ObserveHostStartReturningShadow(
            ActorOperationSessionBinding session,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            object nativeSlot, Func<bool> stillCurrent)
        {
            try
            {
                if (session == null || facts == null || facts.BaseHead == null) return;
                string slotName =
                    (nativeSlot as CheckpointNativeMaterializationReadReceipt)?.Record?.Basename;

                // No claim source is wired here, on purpose. A host start runs
                // before the selected world loads, so the live world seed is still
                // the previously loaded world's: a claim resolved through it would
                // be another campaign's. A host has no remote joiner's claim
                // either, so every roster actor, the host included, reads NoClaim
                // and nothing is inferred from the roster or the previous world.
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
                    ReturningShadowTrigger.HostStart, facts.BaseHead, session.HostSteamId,
                    session.LobbyId, session.Epoch, slotName, facts.CopyRoster(),
                    facts.IsNewcomer, stillCurrent,
                    line => CoopMod.Logger.LogInfo(line),
                    claimOf: null, storeRoot: storeRoot));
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
