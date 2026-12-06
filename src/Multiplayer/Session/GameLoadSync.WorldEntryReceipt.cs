using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        /// <summary>
        /// The product source of the barrier's receipts.
        /// <para>
        /// What this peer reports: the typed enrollment this cycle retains
        /// (<see cref="ActiveCampaignEnrollmentCoordinator"/>). A peer with an
        /// enrollment installed one exact checkpoint, and that checkpoint's manifest
        /// holds every roster member's record. A peer with no enrollment for this
        /// cycle (a raw legacy slot, or the new-game host, which loads no checkpoint)
        /// reports "no campaign".
        /// </para>
        /// <para>
        /// What the host expects of each remote member, by route. A host never
        /// leaves a member without an expectation: a route it cannot name a
        /// baseline for is refused with a reason, not accepted.
        /// <list type="bullet">
        /// <item>Typed new game: the receipt the host recorded when it served that
        /// member the entrant checkpoint (<see cref="ServedCheckpointReceiptLedger"/>).
        /// The host loads no checkpoint, so nothing else describes it.</item>
        /// <item>Typed existing save (including a migrated legacy-origin campaign and
        /// a host-start newcomer): the served receipt, and it must equal what the
        /// host's own enrollment says that member should hold. Either one missing,
        /// or the two differing, refuses the member.</item>
        /// <item>Raw legacy slot: "no campaign".</item>
        /// <item>Any other reserved slot name: refused.</item>
        /// </list>
        /// </para>
        /// </summary>
        partial void ReadLocalWorldEntryReceiptCore(WorldEntryLoadAttempt attempt,
            ref WorldEntryInstalledReceipt receipt, ref string unavailable)
        {
            ReadInstalledWorldEntryReceipt(attempt, worldEntryLocal.m_SteamID,
                ref receipt, ref unavailable);
        }

        partial void ReadExpectedWorldEntryReceiptCore(WorldEntryLoadAttempt attempt,
            ulong member, ref WorldEntryInstalledReceipt expected, ref string unavailable)
        {
            // Only the host judges the roster against what it served.
            if (!IsLocalLobbyHost()) return;
            if (attempt == null)
            {
                unavailable = "there is no load attempt to check against";
                return;
            }

            // An empty new-game slot classifies as a legacy name, so the attempt
            // kind decides first.
            if (attempt.IsNewGame)
            {
                if (TryReadServedWorldEntryReceipt(attempt, member, out WorldEntryInstalledReceipt served,
                        out string servedReason))
                    expected = served;
                else
                    unavailable = servedReason;
                return;
            }

            switch (SteamP2PManager.ClassifyCheckpointSlot(attempt.SaveSlotName))
            {
                case SteamP2PManager.CheckpointSlotMarker.Legacy:
                    // A raw save has no campaign to install; its members report none.
                    expected = WorldEntryInstalledReceipt.NoCampaign;
                    return;
                case SteamP2PManager.CheckpointSlotMarker.Modern:
                    ReadTypedSaveExpectedWorldEntryReceipt(attempt, member, ref expected,
                        ref unavailable);
                    return;
                default:
                    unavailable = "the save slot name is not a usable campaign slot";
                    return;
            }
        }

        private void ReadTypedSaveExpectedWorldEntryReceipt(WorldEntryLoadAttempt attempt,
            ulong member, ref WorldEntryInstalledReceipt expected, ref string unavailable)
        {
            // What the host itself installed for that member. A member its own
            // checkpoint holds no record for is unreadable here, never "no campaign".
            WorldEntryInstalledReceipt installed = null;
            string installedReason = null;
            ReadInstalledWorldEntryReceipt(attempt, member, ref installed, ref installedReason);
            if (!string.IsNullOrEmpty(installedReason))
            {
                unavailable = installedReason;
                return;
            }
            if (installed == null)
            {
                unavailable = "the host has no installed campaign checkpoint to check against";
                return;
            }

            // What the host actually served that member must be that same revision
            // and record.
            if (!TryReadServedWorldEntryReceipt(attempt, member, out WorldEntryInstalledReceipt served,
                    out string servedReason))
            {
                unavailable = servedReason;
                return;
            }
            if (!installed.Equals(served))
            {
                unavailable = "what the host served that player differs from the checkpoint the host installed";
                return;
            }
            expected = served;
        }

        private static bool TryReadServedWorldEntryReceipt(WorldEntryLoadAttempt attempt,
            ulong member, out WorldEntryInstalledReceipt served, out string unavailable)
        {
            unavailable = null;
            switch (ServedCheckpointReceiptLedger.TryGet(attempt, member, out served))
            {
                case ServedCheckpointReceiptLookup.Found:
                    return true;
                case ServedCheckpointReceiptLookup.Conflicted:
                    unavailable = "the host served that player two different checkpoints in this load";
                    break;
                default:
                    unavailable = "the host has no record of the checkpoint it served that player";
                    break;
            }
            served = null;
            return false;
        }

        private void ReadInstalledWorldEntryReceipt(WorldEntryLoadAttempt attempt,
            ulong recordOwner, ref WorldEntryInstalledReceipt receipt, ref string unavailable)
        {
            NativeStartupEnrollmentBinding binding = activeNativeStartupEnrollment;
            object cycle = worldEntryCycle;
            // An enrollment retained for another cycle or attempt describes another
            // load, never this one.
            if (binding == null || cycle == null || attempt == null ||
                !ReferenceEquals(binding.Cycle, cycle) ||
                !ReferenceEquals(binding.Attempt, attempt))
                return;

            if (!ActiveCampaignEnrollmentCoordinator.TryReadInstalledReceiptEvidence(
                    binding.Enrollment, binding.Owner, binding.Receipt, recordOwner,
                    out CampaignRevisionReference installed, out byte[] recordDigest,
                    out string error))
            {
                unavailable = error;
                return;
            }
            if (!WorldEntryInstalledReceipt.TryCreate(installed.CampaignId,
                    installed.Revision, installed.GetManifestHash(), recordDigest,
                    out WorldEntryInstalledReceipt created))
            {
                unavailable = "the installed campaign checkpoint cannot be reported";
                return;
            }
            receipt = created;
        }
    }
}
