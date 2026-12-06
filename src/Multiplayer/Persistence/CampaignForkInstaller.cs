using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The standard installer of a committed fork: it selects the fork as a local campaign of
    /// its own, by its own local commit anchor, and writes its own native slot
    /// (<c>coop_&lt;campaign&gt;</c>, a materialization of kind Fork) from the committed head.
    /// <para>
    /// The fork was published into the source campaign's store, so both campaigns share one
    /// store and one catalog, and each has its own head, anchor, selection and slot. This
    /// class only ever names the fork's campaign: it never reads, writes or replaces the
    /// source campaign's selection, head or slot.
    /// </para>
    /// <para>
    /// A retry after a partial install finishes it. A selection that already names this exact
    /// commit is reused, and the materialization store replays or repeats its own journal;
    /// anything else already selected for the fork's campaign is refused.
    /// </para>
    /// </summary>
    internal sealed class CampaignForkLocalInstaller : ICampaignForkInstaller
    {
        private readonly string catalogRoot;
        private readonly Guid storeId;
        private readonly string nativeSaveFolder;
        private readonly ICheckpointPublicationFiles files;

        internal CampaignForkLocalInstaller(string catalogRoot, Guid storeId,
            string nativeSaveFolder)
            : this(catalogRoot, storeId, nativeSaveFolder,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores)
        {
        }

        internal CampaignForkLocalInstaller(string catalogRoot, Guid storeId,
            string nativeSaveFolder, ICheckpointPublicationFiles files)
        {
            this.catalogRoot = catalogRoot;
            this.storeId = storeId;
            this.nativeSaveFolder = nativeSaveFolder;
            this.files = files;
        }

        public bool TryInstall(CampaignRevisionReference forkHead, out string slotName,
            out string refusal)
        {
            slotName = null;
            refusal = "the new campaign could not be installed";
            if (forkHead == null || forkHead.CampaignId == Guid.Empty || forkHead.Revision != 1UL ||
                storeId == Guid.Empty || string.IsNullOrWhiteSpace(catalogRoot) ||
                string.IsNullOrWhiteSpace(nativeSaveFolder) || files == null)
                return false;

            if (!TrySelect(forkHead, out ActiveCampaignSelectionRecord selection, out refusal))
                return false;
            if (!CheckpointNativeMaterializationStore.TryMaterialize(catalogRoot,
                    nativeSaveFolder, forkHead.CampaignId, selection.Generation, storeId,
                    forkHead, CheckpointNativeMaterializationKind.Fork, files,
                    out CheckpointNativeMaterializationReadReceipt receipt,
                    out CheckpointNativeMaterializationFailure failure) ||
                receipt == null || string.IsNullOrEmpty(receipt.Basename))
            {
                refusal = "the new campaign's save slot could not be written (" + failure + ")";
                return false;
            }
            slotName = receipt.Basename;
            refusal = string.Empty;
            return true;
        }

        private bool TrySelect(CampaignRevisionReference forkHead,
            out ActiveCampaignSelectionRecord selection, out string refusal)
        {
            selection = null;
            Guid campaignId = forkHead.CampaignId;
            // A previous install may have stopped anywhere between writing the
            // selection journal and retiring it. Resolve only the exact bounded
            // journal for this campaign before reading or attempting another CAS.
            // Ambiguous, malformed and foreign evidence remains in place and fences
            // installation.
            if (!ActiveCampaignSelectionStore.TryRecoverSelection(catalogRoot,
                    campaignId, files,
                    out ActiveCampaignSelectionRecoveryOutcome recoveryOutcome,
                    out ActiveCampaignSelectionFailure recoveryFailure) ||
                recoveryFailure != ActiveCampaignSelectionFailure.None ||
                recoveryOutcome == ActiveCampaignSelectionRecoveryOutcome.Ambiguous)
            {
                refusal = "the new campaign's selection journal could not be recovered (" +
                    recoveryFailure + ")";
                return false;
            }

            if (ActiveCampaignSelectionStore.TryReadSelection(catalogRoot, campaignId, files,
                    out ActiveCampaignSelectionRecord current,
                    out ActiveCampaignSelectionFailure readFailure))
            {
                // An earlier attempt of this same install already selected this commit.
                if (current.StoreId == storeId &&
                    current.Generation != 0UL &&
                    current.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit &&
                    current.AnchorReference != null && current.AnchorReference.Equals(forkHead))
                {
                    selection = current;
                    refusal = string.Empty;
                    return true;
                }
                refusal = "the new campaign is already selected as a different campaign save";
                return false;
            }
            if (readFailure != ActiveCampaignSelectionFailure.Missing)
            {
                refusal = "the new campaign's selection could not be read (" + readFailure + ")";
                return false;
            }

            if (!CheckpointLocalCommitAnchorStore.TryReopen(catalogRoot, storeId, forkHead, files,
                    out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor) || anchor == null)
            {
                refusal = "the new campaign's commit anchor could not be reopened";
                return false;
            }
            if (!ActiveCampaignSelectionStore.TryCompareExchangeLocalSelection(catalogRoot,
                    campaignId, 0UL, Guid.Empty, anchor, files, out selection,
                    out ActiveCampaignSelectionFailure selectFailure) || selection == null ||
                selection.Generation == 0UL || selection.StoreId != storeId ||
                selection.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                selection.AnchorReference == null || !selection.AnchorReference.Equals(forkHead))
            {
                selection = null;
                refusal = "the new campaign could not be selected (" + selectFailure + ")";
                return false;
            }
            refusal = string.Empty;
            return true;
        }
    }
}
