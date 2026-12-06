using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// H2 native-release storage step, kept in its own part so suites that
    /// link only the H2 publisher need not link the materialization store.
    /// </summary>
    internal static partial class NativeBootstrapH2Publication
    {
        /// <summary>
        /// Where the product notes that a new game's first save was written; a build without it
        /// does nothing.
        /// </summary>
        static partial void NoteNewGameSlotMaterialized(string nativeSaveFolder, string basename);

        /// <summary>
        /// Materializes the exact selected H2 into this campaign's managed
        /// native Continue slot under the caller's fence, then reopens the
        /// receipt through the plain files so it outlives the operation fence.
        /// The selection must be the one-time generation-one local selection
        /// by the exact H1 anchor, the head must still be H2, and the store
        /// refuses unknown or unindexed outputs. Storage only: it installs no
        /// native slot, starts nothing, and grants no gameplay authority.
        /// </summary>
        internal static bool TryMaterializeSelectedCampaign(
            NativeBootstrapH1Namespace h1Namespace,
            NativeBootstrapH2PublicationReceipt h2Receipt,
            ActiveCampaignSelectionRecord selection, string nativeSaveFolder,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out CheckpointNativeMaterializationReadReceipt materialized,
            out string refusal)
        {
            materialized = null;
            refusal = "the published H2 could not be materialized";
            if (h1Namespace == null || h2Receipt == null || selection == null ||
                string.IsNullOrEmpty(nativeSaveFolder) || underlyingFiles == null ||
                liveOwnerFence == null || h2Receipt.Reference == null ||
                h2Receipt.Reference.CampaignId != h1Namespace.CampaignId ||
                h2Receipt.Reference.Revision != 2UL ||
                selection.CampaignId != h1Namespace.CampaignId ||
                selection.StoreId != h1Namespace.StoreId || selection.Generation != 1UL ||
                selection.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                selection.AnchorReference == null ||
                !selection.AnchorReference.Equals(h2Receipt.H1Reference) ||
                !CheckpointNativeMaterializationCodec.TryCreateBasename(
                    CheckpointNativeMaterializationKind.Continue, h1Namespace.CampaignId,
                    out string basename))
                return false;

            var fence = new NativeBootstrapH2OperationFence(h1Namespace,
                h2Receipt.H1Reference, Guid.Empty, Guid.Empty, liveOwnerFence,
                underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                fence.IsLiveCurrent);
            try
            {
                CheckpointNativeMaterializationReadReceipt fencedReceipt;
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsLiveCurrent))
                {
                    if (!fence.IsLiveCurrent() ||
                        !CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                            h1Namespace.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || !head.Equals(h2Receipt.Reference))
                        return Refuse("the published H2 is no longer the exact campaign head",
                            out refusal);
                    if (!CheckpointNativeMaterializationStore.TryMaterialize(
                            h1Namespace.CatalogRoot, nativeSaveFolder, h1Namespace.CampaignId,
                            selection.Generation, selection.StoreId, h2Receipt.Reference,
                            CheckpointNativeMaterializationKind.Continue, fencedFiles,
                            out fencedReceipt,
                            out CheckpointNativeMaterializationFailure failure) ||
                        fencedReceipt == null || !fence.IsLiveCurrent())
                        return Refuse("the published H2 could not be materialized: " + failure,
                            out refusal);
                }

                // The fenced receipt keeps the operation fence; reopen through the
                // plain files so the slot's receipt does not depend on this owner.
                if (!CheckpointNativeMaterializationStore.TryReopenReceipt(
                        h1Namespace.CatalogRoot, fencedReceipt.FolderPath, basename,
                        underlyingFiles, out CheckpointNativeMaterializationReadReceipt reopened,
                        out CheckpointNativeMaterializationFailure reopenFailure) ||
                    reopened == null ||
                    !string.Equals(reopened.Basename, basename, StringComparison.Ordinal) ||
                    reopened.CampaignId != h1Namespace.CampaignId ||
                    reopened.StoreId != selection.StoreId ||
                    reopened.SelectionGeneration != selection.Generation ||
                    !reopened.SourceReference.Equals(h2Receipt.Reference) ||
                    !liveOwnerFence())
                    return Refuse("the materialized H2 slot could not be reopened: " +
                        reopenFailure, out refusal);
                materialized = reopened;
                refusal = string.Empty;
                try { NoteNewGameSlotMaterialized(nativeSaveFolder, basename); }
                catch (Exception) { /* the save's kind never changes the new game's start */ }
                return true;
            }
            catch (Exception ex)
            {
                materialized = null;
                refusal = "the H2 materialization failed safely: " + ex.GetType().Name;
                return false;
            }
        }
    }
}
