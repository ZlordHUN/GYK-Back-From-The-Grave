using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Durable derivative storage for native save slots. A valid index is written
    /// only from the exact committed snapshot held by an
    /// ActiveCampaignSelectionMutationLease. The catalog and selected-store locks
    /// remain held through the final index check; a separate native-folder lock
    /// serializes output siblings and recovery. This store never advances a
    /// campaign head or manufactures a native SaveSlotData value.
    /// </summary>
    internal static class CheckpointNativeMaterializationStore
    {
        private const string PendingFileName = ".pending";
        private const string FolderIdentityFileName = ".folder-id";
        private const int CopyBufferBytes = 32 * 1024;
        private const int MaximumPathEntries = CheckpointNativeMaterializationCodec.MaximumManagedEntries;

        // Diagnostics only: where one save-list discovery spends its time
        // (live 12-04: ~300 ms per co-op save). Set and read by the lobby's
        // save-list read (SaveSelectorPanel.LoadSaveSlots); it never changes
        // any result.
        internal static bool DiscoveryTimingEnabled { get; set; }
        private static readonly string[] DiscoveryStageNames =
        {
            "slot classify", "selection lease", "mutation lease", "folder lease+entry",
            "output hashes", "snapshot open", "info decode", "final recheck", "whole reopen"
        };
        private static readonly long[] discoveryStageTicks = new long[DiscoveryStageNames.Length];

        private static long DiscoveryStamp()
            => DiscoveryTimingEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

        private static void DiscoveryMark(int stage, ref long started)
        {
            if (started == 0L) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            discoveryStageTicks[stage] += now - started;
            started = now;
        }

        internal static void ResetDiscoveryTiming()
            => Array.Clear(discoveryStageTicks, 0, discoveryStageTicks.Length);

        internal static string DescribeDiscoveryTiming()
        {
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < DiscoveryStageNames.Length; i++)
            {
                if (i > 0) text.Append(", ");
                text.Append(DiscoveryStageNames[i]).Append(' ')
                    .Append(discoveryStageTicks[i] * 1000L / System.Diagnostics.Stopwatch.Frequency)
                    .Append("ms");
            }
            return text.ToString();
        }

        internal static bool TryMaterialize(string catalogRoot, string nativeSaveFolder,
            Guid campaignId, ulong expectedSelectionGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, CheckpointNativeMaterializationKind kind,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
            => TryMaterialize(catalogRoot, nativeSaveFolder, campaignId,
                expectedSelectionGeneration, expectedStoreId, expectedHead, kind,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipt, out failure);

        internal static bool TryMaterialize(string catalogRoot, string nativeSaveFolder,
            Guid campaignId, ulong expectedSelectionGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, CheckpointNativeMaterializationKind kind,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
            => TryMaterialize(catalogRoot, nativeSaveFolder, campaignId,
                expectedSelectionGeneration, expectedStoreId, expectedHead, kind,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                metadataEvidence, out receipt, out failure);

        internal static bool TryMaterialize(string catalogRoot, string nativeSaveFolder,
            Guid campaignId, ulong expectedSelectionGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, CheckpointNativeMaterializationKind kind,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryMaterializeCore(catalogRoot, nativeSaveFolder, campaignId,
                    expectedSelectionGeneration, expectedStoreId, expectedHead, kind,
                    files, null, out receipt, out failure);
            }
            catch (Exception)
            {
                receipt = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Worker-safe materialization entry point. The caller must supply native
        /// metadata admitted on the main thread from the exact selected source.
        /// This content evidence does not replace the selection lease or storage
        /// custody checks performed below.
        /// </summary>
        internal static bool TryMaterialize(string catalogRoot, string nativeSaveFolder,
            Guid campaignId, ulong expectedSelectionGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, CheckpointNativeMaterializationKind kind,
            ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            receipt = null;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (metadataEvidence == null) return false;
            try
            {
                return TryMaterializeCore(catalogRoot, nativeSaveFolder, campaignId,
                    expectedSelectionGeneration, expectedStoreId, expectedHead, kind,
                    files, metadataEvidence, out receipt, out failure);
            }
            catch (Exception)
            {
                receipt = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryMaterializeCore(string catalogRoot, string nativeSaveFolder,
            Guid campaignId, ulong expectedSelectionGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, CheckpointNativeMaterializationKind kind,
            ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            receipt = null;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (campaignId == Guid.Empty || expectedSelectionGeneration == 0 ||
                expectedStoreId == Guid.Empty || expectedHead == null ||
                expectedHead.CampaignId != campaignId || files == null ||
                (kind != CheckpointNativeMaterializationKind.Continue &&
                 kind != CheckpointNativeMaterializationKind.Fork) ||
                (metadataEvidence != null &&
                 !metadataEvidence.SourceReference.Equals(expectedHead))) return false;
            if (!TryResolveNativeFolder(nativeSaveFolder, out string folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeFolder;
                return false;
            }
            if (!CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    catalogRoot, folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidInput;
                return false;
            }

            // A journal is recovered only against the exact source selection it
            // names. An advanced campaign head leaves the journal hidden.
            bool recovered = metadataEvidence == null
                ? TryRecoverPending(catalogRoot, folderPath, files, out _)
                : TryRecoverPending(catalogRoot, folderPath, files, metadataEvidence, out _);
            if (!recovered)
            {
                failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                return false;
            }

            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    catalogRoot, campaignId, expectedSelectionGeneration,
                    expectedStoreId, expectedHead, files,
                    out ActiveCampaignSelectionMutationLease mutationLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }

            using (mutationLease)
            {
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _))
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }
                using (folderLease)
                {
                    if (!EnsureNoPendingOrOrphanStage(files, folderPath,
                            out string managedDirectory, out Guid folderIdentity,
                            out failure)) return false;
                    if (!mutationLease.TryOpenCurrentSnapshot(
                            out CheckpointCommittedSnapshot snapshot) || snapshot == null)
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    using (snapshot)
                    {
                        if (!snapshot.Reference.Equals(expectedHead) ||
                            !snapshot.IsOpen || !mutationLease.IsCurrent())
                        {
                            failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        if (!CheckpointNativeMaterializationCodec.TryCreateBasename(
                                kind, campaignId, out string basename))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidInput;
                            return false;
                        }
                        Guid transactionId = Guid.NewGuid();
                        if (!TryBuildRecord(snapshot, mutationLease, folderPath,
                                folderIdentity, basename, kind, transactionId,
                                metadataEvidence,
                                out CheckpointNativeMaterializationRecord nextRecord,
                                out byte[] infoBytes, out byte[] positionsBytes,
                                out failure)) return false;
                        if (!CheckpointNativeMaterializationCodec.TryEncodeRecord(
                                nextRecord, out byte[] nextRecordBytes))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                            return false;
                        }
                        string entryPath = EntryPath(managedDirectory, basename);
                        // An entry that an earlier delete left behind, with both native
                        // files gone, is dead and is not a mapping to conflict with: this
                        // write recreates the whole slot, so the entry (and a left sidecar)
                        // goes first. A slot that keeps a file is never touched here; a
                        // sidecar that is not a plain file, or a removal that fails, refuses.
                        if (!PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Data)) &&
                            !PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Info)) &&
                            !TryRetireLeftoverUnderLease(files, folderPath, folderLease,
                                basename, out _, out failure) &&
                            (failure == CheckpointNativeMaterializationFailure.StorageFailure ||
                             failure == CheckpointNativeMaterializationFailure.UnknownExistingFiles ||
                             failure == CheckpointNativeMaterializationFailure.StaleSelection))
                            return false;
                        if (!TryReadExistingRecord(files, entryPath,
                                out byte[] oldRecordBytes,
                                out CheckpointNativeMaterializationRecord oldRecord,
                                out failure)) return false;
                        if (oldRecord != null &&
                            (!SameFolder(oldRecord, folderPath, folderIdentity) ||
                             !VerifyAllOutputs(files, folderPath, oldRecord)))
                        {
                            failure = CheckpointNativeMaterializationFailure.ConflictingMapping;
                            return false;
                        }
                        if (oldRecord == null && AnyOutputPathExists(folderPath, basename))
                        {
                            failure = CheckpointNativeMaterializationFailure.UnknownExistingFiles;
                            return false;
                        }
                        // Entries of deleted saves that nothing retired (an earlier
                        // version's, or a retire that failed) do not count toward the
                        // bound: they are retired when they would be what makes it full.
                        if (!HasRoomForAnotherEntry(files, managedDirectory,
                                oldRecord != null, out failure) &&
                            (oldRecord != null ||
                             failure != CheckpointNativeMaterializationFailure.InvalidIndex ||
                             !SweepLeftoverEntries(files, folderPath, folderLease,
                                 managedDirectory, basename) ||
                             !HasRoomForAnotherEntry(files, managedDirectory, false,
                                 out failure))) return false;
                        if (!mutationLease.IsCurrent())
                        {
                            failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        if (!CheckpointNativeMaterializationCodec.TryEncodeJournal(
                                transactionId, oldRecordBytes, nextRecordBytes,
                                out byte[] journalBytes) ||
                            !InstallJournal(files, managedDirectory, transactionId,
                                journalBytes))
                        {
                            failure = CheckpointNativeMaterializationFailure.StorageFailure;
                            return false;
                        }
                        if (!FinishTransaction(files, folderPath, managedDirectory,
                                folderIdentity, mutationLease, folderLease, snapshot,
                                oldRecordBytes, oldRecord, nextRecordBytes,
                                nextRecord, journalBytes, infoBytes, positionsBytes,
                                out failure)) return false;
                    }
                }
            }

            return metadataEvidence == null
                ? TryReopenReceipt(catalogRoot, folderPath,
                    BasenameFor(kind, campaignId), files, out receipt, out failure)
                : TryReopenReceipt(catalogRoot, folderPath,
                    BasenameFor(kind, campaignId), files, metadataEvidence,
                    out receipt, out failure);
        }

        /// <summary>
        /// Replays exactly one durable materialization journal. A missing journal
        /// is a no-op. A malformed journal, changed successor, unknown output, or
        /// advanced source remains on disk and hidden for diagnosis.
        /// </summary>
        internal static bool TryRecoverPending(string catalogRoot, string nativeSaveFolder,
            out CheckpointNativeMaterializationFailure failure)
            => TryRecoverPending(catalogRoot, nativeSaveFolder,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, out failure);

        internal static bool TryRecoverPending(string catalogRoot, string nativeSaveFolder,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFailure failure)
            => TryRecoverPending(catalogRoot, nativeSaveFolder,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                metadataEvidence, out failure);

        internal static bool TryRecoverPending(string catalogRoot, string nativeSaveFolder,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationFailure failure)
        {
            try { return TryRecoverPendingCore(catalogRoot, nativeSaveFolder, files, null, out failure); }
            catch (Exception)
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Worker-safe recovery entry point. A pending transaction is rebuilt
        /// only from metadata admitted for its exact selected source.
        /// </summary>
        internal static bool TryRecoverPending(string catalogRoot, string nativeSaveFolder,
            ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFailure failure)
        {
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (metadataEvidence == null) return false;
            try
            {
                return TryRecoverPendingCore(catalogRoot, nativeSaveFolder, files,
                    metadataEvidence, out failure);
            }
            catch (Exception)
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryRecoverPendingCore(string catalogRoot, string nativeSaveFolder,
            ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFailure failure)
        {
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (files == null || !TryResolveNativeFolder(nativeSaveFolder,
                    out string folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeFolder;
                return false;
            }
            if (!CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    catalogRoot, folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidInput;
                return false;
            }
            string managedDirectory = ManagedPath(folderPath);
            if (!Directory.Exists(managedDirectory))
            {
                if (PathEntryExists(managedDirectory))
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
                }
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }
            if (!IsPlainDirectory(managedDirectory) ||
                !CheckpointPublicationDurability.ValidateExistingDirectory(managedDirectory))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                return false;
            }
            string pendingPath = Path.Combine(managedDirectory, PendingFileName);
            if (!PathEntryExists(pendingPath))
            {
                // A stage without its journal has no recovery authority. Preserve
                // the evidence and refuse to guess which outputs it belonged to.
                if (HasTransactionArtifacts(files, managedDirectory, null))
                {
                    failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                    return false;
                }
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }
            if (!TryReadExact(files, pendingPath,
                    CheckpointNativeMaterializationCodec.MaximumJournalBytes,
                    out byte[] firstRead) ||
                !CheckpointNativeMaterializationCodec.TryDecodeJournal(firstRead,
                    out Guid tx, out byte[] oldBytes, out byte[] nextBytes) ||
                !CheckpointNativeMaterializationCodec.TryDecodeRecord(nextBytes,
                    out CheckpointNativeMaterializationRecord next))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }
            if (metadataEvidence != null &&
                !metadataEvidence.SourceReference.Equals(next.SourceReference))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                return false;
            }
            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    catalogRoot, next.CampaignId, next.SelectionGeneration,
                    next.StoreId, next.SourceReference, files,
                    out ActiveCampaignSelectionMutationLease mutationLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            using (mutationLease)
            {
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _))
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }
                using (folderLease)
                {
                    if (!TryLoadFolderIdentity(files, folderPath, out string verifiedDirectory,
                            out Guid folderIdentity) || verifiedDirectory != managedDirectory ||
                        !TryReadExact(files, pendingPath,
                            CheckpointNativeMaterializationCodec.MaximumJournalBytes,
                            out byte[] currentJournal) ||
                        !CheckpointNativeMaterializationCodec.BytesEqual(firstRead, currentJournal) ||
                        !mutationLease.TryOpenCurrentSnapshot(
                            out CheckpointCommittedSnapshot snapshot) || snapshot == null)
                    {
                        failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                        return false;
                    }
                    using (snapshot)
                    {
                        if (!SameFolder(next, folderPath, folderIdentity) ||
                            !CheckpointNativeMaterializationCodec.TryCreateBasename(
                                next.Kind, next.CampaignId, out string basename) ||
                            basename != next.Basename ||
                            !TryBuildRecord(snapshot, mutationLease, folderPath,
                                folderIdentity, basename, next.Kind, tx, metadataEvidence,
                                out CheckpointNativeMaterializationRecord rebuilt,
                                out byte[] infoBytes, out byte[] positionsBytes,
                                out failure) ||
                            !CheckpointNativeMaterializationCodec.TryEncodeRecord(
                                rebuilt, out byte[] rebuiltBytes) ||
                            !CheckpointNativeMaterializationCodec.BytesEqual(
                                nextBytes, rebuiltBytes) || !mutationLease.IsCurrent())
                        {
                            if (failure == CheckpointNativeMaterializationFailure.None)
                                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        CheckpointNativeMaterializationRecord old = null;
                        if (oldBytes != null &&
                            !CheckpointNativeMaterializationCodec.TryDecodeRecord(oldBytes, out old))
                        {
                            failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                            return false;
                        }
                        if (old != null &&
                            (!SameFolder(old, folderPath, folderIdentity) ||
                             old.Basename != next.Basename ||
                             !OutputsAreRecognized(files, folderPath, managedDirectory,
                                 tx, old, next)))
                        {
                            failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                            return false;
                        }
                        if (old == null &&
                            !OutputsAreRecognized(files, folderPath, managedDirectory,
                                tx, null, next))
                        {
                            failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                            return false;
                        }
                        if (!FinishTransaction(files, folderPath, managedDirectory,
                                folderIdentity, mutationLease, folderLease, snapshot, oldBytes,
                                old, nextBytes, next, currentJournal, infoBytes,
                                positionsBytes, out failure)) return false;
                    }
                }
            }
            failure = CheckpointNativeMaterializationFailure.None;
            return true;
        }

        /// <summary>
        /// Reopens a mapped basename under the exact active selection. Any pending
        /// or malformed owned artifact makes this fail closed; callers must not
        /// fall back to legacy discovery for a reserved BFTG basename.
        /// </summary>
        internal static bool TryReopenReceipt(string catalogRoot, string nativeSaveFolder,
            string basename, out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
            => TryReopenReceipt(catalogRoot, nativeSaveFolder, basename,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipt, out failure);

        internal static bool TryReopenReceipt(string catalogRoot, string nativeSaveFolder,
            string basename, CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
            => TryReopenReceipt(catalogRoot, nativeSaveFolder, basename,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                metadataEvidence, out receipt, out failure);

        internal static bool TryReopenReceipt(string catalogRoot, string nativeSaveFolder,
            string basename, ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryReopenReceiptCore(catalogRoot, nativeSaveFolder, basename,
                    files, null, out receipt, out failure);
            }
            catch (Exception)
            {
                receipt = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Worker-safe reopen entry point. Persisted NativeInfo must match the
        /// exact source evidence admitted before the worker was queued.
        /// </summary>
        internal static bool TryReopenReceipt(string catalogRoot, string nativeSaveFolder,
            string basename, ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            receipt = null;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (metadataEvidence == null) return false;
            try
            {
                return TryReopenReceiptCore(catalogRoot, nativeSaveFolder, basename,
                    files, metadataEvidence, out receipt, out failure);
            }
            catch (Exception)
            {
                receipt = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryReopenReceiptCore(string catalogRoot,
            string nativeSaveFolder, string basename, ICheckpointPublicationFiles files,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadReceipt receipt,
            out CheckpointNativeMaterializationFailure failure)
        {
            receipt = null;
            failure = CheckpointNativeMaterializationFailure.InvalidReceipt;
            if (files == null || !CheckpointNativeMaterializationCodec.TryParseCampaignBasename(
                    basename, out Guid campaignId) ||
                !TryResolveNativeFolder(nativeSaveFolder, out string folderPath)) return false;
            if (!CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    catalogRoot, folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidInput;
                return false;
            }
            long timed = DiscoveryStamp();
            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreLease(catalogRoot,
                    campaignId, files, out ActiveCheckpointStoreLease selected, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            DiscoveryMark(1, ref timed);
            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    catalogRoot, campaignId, selected.SelectionGeneration,
                    selected.StoreId, selected.CurrentHead, files,
                    out ActiveCampaignSelectionMutationLease mutationLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            DiscoveryMark(2, ref timed);
            using (mutationLease)
            {
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _))
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }
                using (folderLease)
                {
                    if (!TryLoadFolderIdentity(files, folderPath,
                            out string managedDirectory, out Guid folderIdentity) ||
                        HasPendingFile(files, managedDirectory) ||
                        HasTransactionArtifacts(files, managedDirectory, null))
                    {
                        failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                        return false;
                    }
                    string entryPath = EntryPath(managedDirectory, basename);
                    if (!TryReadExact(files, entryPath,
                            CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                            out byte[] entryBytes) ||
                        !CheckpointNativeMaterializationCodec.TryDecodeRecord(entryBytes,
                            out CheckpointNativeMaterializationRecord record) ||
                        !SameFolder(record, folderPath, folderIdentity) ||
                        record.Basename != basename || record.CampaignId != campaignId)
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    if (!RecordMatchesSelection(record, mutationLease, folderPath,
                            folderIdentity, basename))
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    DiscoveryMark(3, ref timed);
                    if (!VerifyAllOutputs(files, folderPath, record))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    DiscoveryMark(4, ref timed);
                    if (!mutationLease.TryOpenCurrentSnapshot(
                            out CheckpointCommittedSnapshot selectedSnapshot) ||
                        selectedSnapshot == null)
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    CheckpointManifest exactManifest;
                    using (selectedSnapshot)
                    {
                        if (!SnapshotMatchesRecord(selectedSnapshot, record))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidSnapshot;
                            return false;
                        }
                        exactManifest = selectedSnapshot.Manifest;
                    }
                    DiscoveryMark(5, ref timed);
                    string infoPath = OutputPath(folderPath, basename, NativeFileKind.Info);
                    if (!TryReadExact(files, infoPath,
                            CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes,
                            out byte[] infoBytes))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                        return false;
                    }
                    CheckpointNativeMetadata metadata;
                    if (metadataEvidence != null)
                    {
                        if (!metadataEvidence.MatchesPersistedInfo(exactManifest,
                                record.SourceReference, infoBytes))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                            return false;
                        }
                        metadata = metadataEvidence.Metadata;
                    }
                    else if (!CheckpointNativeMetadata.TryDecodeForManifest(
                            exactManifest, infoBytes, out metadata, out _))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                        return false;
                    }
                    DiscoveryMark(6, ref timed);
                    if (!TryReadExact(files, entryPath,
                            CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                            out byte[] finalEntryBytes) ||
                        !CheckpointNativeMaterializationCodec.BytesEqual(
                            entryBytes, finalEntryBytes) ||
                        !VerifyAllOutputs(files, folderPath, record))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    if (!TryLoadFolderIdentity(files, folderPath,
                            out string finalManagedDirectory, out Guid finalFolderIdentity) ||
                        finalManagedDirectory != managedDirectory ||
                        finalFolderIdentity != folderIdentity ||
                        HasPendingFile(files, managedDirectory) ||
                        HasTransactionArtifacts(files, managedDirectory, null) ||
                        !mutationLease.IsCurrent() ||
                        !HasConcreteCustody(mutationLease, folderLease, folderPath))
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    DiscoveryMark(7, ref timed);
                    receipt = new CheckpointNativeMaterializationReadReceipt(
                        mutationLease.CatalogRoot, folderPath, record, entryBytes,
                        metadata, files);
                    failure = CheckpointNativeMaterializationFailure.None;
                    return true;
                }
            }
        }

        /// <summary>
        /// Binds the exact receipt captured during native slot discovery to the
        /// currently selected committed snapshot before native decoding. The
        /// returned object retains that immutable snapshot for its owner's load
        /// and world lifetime; IsCurrent performs the later storage recheck.
        /// </summary>
        internal static bool TryBindNativeReadSource(
            CheckpointNativeMaterializationReadReceipt capturedReceipt,
            out CheckpointNativeMaterializationReadSource source,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryBindNativeReadSourceCore(capturedReceipt, null,
                    out source, out failure);
            }
            catch (Exception)
            {
                source = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Worker-safe source binding entry point. Reopened info is checked
        /// against metadata admitted for the receipt's exact selected source.
        /// </summary>
        internal static bool TryBindNativeReadSource(
            CheckpointNativeMaterializationReadReceipt capturedReceipt,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadSource source,
            out CheckpointNativeMaterializationFailure failure)
        {
            source = null;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (metadataEvidence == null) return false;
            try
            {
                return TryBindNativeReadSourceCore(capturedReceipt, metadataEvidence,
                    out source, out failure);
            }
            catch (Exception)
            {
                source = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryBindNativeReadSourceCore(
            CheckpointNativeMaterializationReadReceipt capturedReceipt,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationReadSource source,
            out CheckpointNativeMaterializationFailure failure)
        {
            source = null;
            failure = CheckpointNativeMaterializationFailure.InvalidReceipt;
            if (capturedReceipt == null || capturedReceipt.Files == null ||
                capturedReceipt.Record == null ||
                !TryResolveNativeFolder(capturedReceipt.FolderPath,
                    out string folderPath) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    capturedReceipt.CatalogRoot, folderPath) ||
                !string.Equals(folderPath, capturedReceipt.FolderPath,
                    Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeFolder;
                return false;
            }

            CheckpointNativeMaterializationRecord expected = capturedReceipt.Record;
            ICheckpointPublicationFiles files = capturedReceipt.Files;
            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    capturedReceipt.CatalogRoot, expected.CampaignId,
                    expected.SelectionGeneration, expected.StoreId,
                    expected.SourceReference, files,
                    out ActiveCampaignSelectionMutationLease mutationLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }

            using (mutationLease)
            {
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _))
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }
                using (folderLease)
                {
                    if (!TryLoadFolderIdentity(files, folderPath,
                            out string managedDirectory, out Guid folderIdentity) ||
                        HasPendingFile(files, managedDirectory) ||
                        HasTransactionArtifacts(files, managedDirectory, null))
                    {
                        failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                        return false;
                    }
                    string entryPath = EntryPath(managedDirectory, expected.Basename);
                    if (!TryReadExact(files, entryPath,
                            CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                            out byte[] entryBytes) ||
                        !CheckpointNativeMaterializationCodec.BytesEqual(
                            capturedReceipt.GetEncodedIndexCopy(), entryBytes) ||
                        !CheckpointNativeMaterializationCodec.TryDecodeRecord(entryBytes,
                            out CheckpointNativeMaterializationRecord actual) ||
                        !RecordMatchesSelection(actual, mutationLease, folderPath,
                            folderIdentity, expected.Basename) ||
                        !VerifyAllOutputs(files, folderPath, actual))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }

                    // Reopen the selected manifest before consuming cached
                    // NativeInfo. An older index cannot make an H1 content
                    // snapshot playable.
                    if (!mutationLease.TryOpenCurrentSnapshot(
                            out CheckpointCommittedSnapshot preflightSnapshot) ||
                        preflightSnapshot == null)
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    CheckpointManifest exactManifest;
                    using (preflightSnapshot)
                    {
                        if (!SnapshotMatchesRecord(preflightSnapshot, actual))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidSnapshot;
                            return false;
                        }
                        exactManifest = preflightSnapshot.Manifest;
                    }

                    string infoPath = OutputPath(folderPath, actual.Basename,
                        NativeFileKind.Info);
                    if (!TryReadExact(files, infoPath,
                            CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes,
                            out byte[] infoBytes))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                        return false;
                    }
                    CheckpointNativeMetadata metadata;
                    if (metadataEvidence != null)
                    {
                        if (!metadataEvidence.MatchesPersistedInfo(exactManifest,
                                actual.SourceReference, infoBytes) ||
                            !capturedReceipt.MatchesNativeMetadata(
                                metadataEvidence.Stats, metadataEvidence.RealTime,
                                metadataEvidence.GameTime, metadataEvidence.Version,
                                metadataEvidence.InfoFormatVersion))
                        {
                            failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                            return false;
                        }
                        metadata = metadataEvidence.Metadata;
                    }
                    else if (!CheckpointNativeMetadata.TryDecodeForManifest(
                            exactManifest, infoBytes,
                            out metadata, out _) ||
                        !capturedReceipt.MatchesNativeMetadata(metadata.Stats,
                            metadata.RealTime, metadata.GameTime, metadata.Version,
                            metadata.InfoFormatVersion))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                        return false;
                    }
                    if (!mutationLease.TryOpenCurrentSnapshot(
                            out CheckpointCommittedSnapshot selectedSnapshot) ||
                        selectedSnapshot == null)
                    {
                        failure = CheckpointNativeMaterializationFailure.StaleSelection;
                        return false;
                    }
                    bool transferred = false;
                    try
                    {
                        if (!SnapshotMatchesRecord(selectedSnapshot, actual) ||
                            !TryReadExact(files, entryPath,
                                CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                                out byte[] finalEntryBytes) ||
                            !CheckpointNativeMaterializationCodec.BytesEqual(
                                entryBytes, finalEntryBytes) ||
                            !VerifyAllOutputs(files, folderPath, actual))
                        {
                            failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        if (!TryLoadFolderIdentity(files, folderPath,
                                out string finalManagedDirectory, out Guid finalFolderIdentity) ||
                            finalManagedDirectory != managedDirectory ||
                            finalFolderIdentity != folderIdentity ||
                            HasPendingFile(files, managedDirectory) ||
                            HasTransactionArtifacts(files, managedDirectory, null) ||
                            !mutationLease.IsCurrent() ||
                            !HasConcreteCustody(mutationLease, folderLease, folderPath))
                        {
                            failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        var candidateSource = new CheckpointNativeMaterializationReadSource(
                            capturedReceipt, selectedSnapshot);
                        if (!candidateSource.IsSourceLifetimeCurrent() ||
                            !HasConcreteCustody(mutationLease, folderLease, folderPath))
                        {
                            candidateSource.Dispose();
                            failure = CheckpointNativeMaterializationFailure.StaleSelection;
                            return false;
                        }
                        source = candidateSource;
                        transferred = true;
                        failure = CheckpointNativeMaterializationFailure.None;
                        return true;
                    }
                    finally
                    {
                        if (!transferred) selectedSnapshot.Dispose();
                    }
                }
            }
        }

        internal static bool TryAcquireFinalAdmissionLease(
            CheckpointNativeMaterializationReadSource source,
            out CheckpointNativeMaterializationFinalAdmissionLease lease)
            => TryAcquireFinalAdmissionLeaseCore(source, null, out lease);

        /// <summary>
        /// Worker-safe final custody acquisition. The evidence must name the
        /// source already owned by the captured receipt before any persisted
        /// metadata is reused.
        /// </summary>
        internal static bool TryAcquireFinalAdmissionLease(
            CheckpointNativeMaterializationReadSource source,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFinalAdmissionLease lease)
        {
            lease = null;
            if (metadataEvidence == null || source?.Receipt?.SourceReference == null ||
                !metadataEvidence.SourceReference.Equals(source.Receipt.SourceReference))
                return false;
            return TryAcquireFinalAdmissionLeaseCore(source, metadataEvidence, out lease);
        }

        private static bool TryAcquireFinalAdmissionLeaseCore(
            CheckpointNativeMaterializationReadSource source,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFinalAdmissionLease lease)
        {
            lease = null;
            if (source == null || !source.IsSourceLifetimeCurrent()) return false;
            CheckpointNativeMaterializationReadReceipt receipt = source.Receipt;
            if (receipt == null || receipt.Files == null || receipt.Record == null ||
                !TryResolveNativeFolder(receipt.FolderPath, out string folderPath) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    receipt.CatalogRoot, folderPath) ||
                !string.Equals(folderPath, receipt.FolderPath,
                    Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;

            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    receipt.CatalogRoot, receipt.CampaignId,
                    receipt.SelectionGeneration, receipt.StoreId,
                    receipt.SourceReference, receipt.Files,
                    out ActiveCampaignSelectionMutationLease mutationLease, out _))
                return false;

            try
            {
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _))
                {
                    mutationLease.Dispose();
                    return false;
                }
                var candidate = new CheckpointNativeMaterializationFinalAdmissionLease(
                    source, mutationLease, folderLease);
                bool current = metadataEvidence == null
                    ? candidate.IsCurrent()
                    : candidate.IsCurrent(metadataEvidence);
                if (!current)
                {
                    candidate.Dispose();
                    return false;
                }
                lease = candidate;
                return true;
            }
            catch (Exception)
            {
                mutationLease.Dispose();
                return false;
            }
        }

        internal static bool IsFinalAdmissionCurrent(
            CheckpointNativeMaterializationReadSource source,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease)
            => IsFinalAdmissionCurrentCore(source, mutationLease, folderLease, null);

        /// <summary>
        /// Worker-safe final admission entry point. Exact persisted info must
        /// still match the native metadata admitted for the selected source.
        /// </summary>
        internal static bool IsFinalAdmissionCurrent(
            CheckpointNativeMaterializationReadSource source,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease,
            CheckpointNativeMetadataEvidence metadataEvidence)
        {
            return metadataEvidence != null && IsFinalAdmissionCurrentCore(
                source, mutationLease, folderLease, metadataEvidence);
        }

        private static bool IsFinalAdmissionCurrentCore(
            CheckpointNativeMaterializationReadSource source,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease,
            CheckpointNativeMetadataEvidence metadataEvidence)
        {
            try
            {
                if (source == null || mutationLease == null || folderLease == null ||
                    !source.IsSourceLifetimeCurrent()) return false;
                CheckpointNativeMaterializationReadReceipt receipt = source.Receipt;
                CheckpointNativeMaterializationRecord expected = receipt?.Record;
                ICheckpointPublicationFiles files = receipt?.Files;
                if (receipt == null || expected == null || files == null ||
                    mutationLease.CatalogRoot != receipt.CatalogRoot ||
                    mutationLease.CampaignId != receipt.CampaignId ||
                    mutationLease.SelectionGeneration != receipt.SelectionGeneration ||
                    mutationLease.StoreId != receipt.StoreId ||
                    mutationLease.CurrentHead == null ||
                    !mutationLease.CurrentHead.Equals(receipt.SourceReference) ||
                    !folderLease.IsHeldFor(receipt.FolderPath) ||
                    source.SourceSnapshot?.Reference == null ||
                    !source.SourceSnapshot.Reference.Equals(receipt.SourceReference) ||
                    (metadataEvidence != null &&
                     !metadataEvidence.SourceReference.Equals(receipt.SourceReference)))
                    return false;

                string folderPath = receipt.FolderPath;
                if (!TryLoadFolderIdentity(files, folderPath,
                        out string managedDirectory, out Guid folderIdentity) ||
                    !SameFolder(expected, folderPath, folderIdentity) ||
                    managedDirectory != ManagedPath(folderPath) ||
                    HasPendingFile(files, managedDirectory) ||
                    HasTransactionArtifacts(files, managedDirectory, null)) return false;

                string entryPath = EntryPath(managedDirectory, expected.Basename);
                if (!TryReadExact(files, entryPath,
                        CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                        out byte[] entryBytes) ||
                    !CheckpointNativeMaterializationCodec.BytesEqual(
                        receipt.GetEncodedIndexCopy(), entryBytes) ||
                    !CheckpointNativeMaterializationCodec.TryDecodeRecord(entryBytes,
                        out CheckpointNativeMaterializationRecord actual) ||
                    !RecordMatchesSelection(actual, mutationLease, folderPath,
                        folderIdentity, expected.Basename) ||
                    !VerifyAllOutputs(files, folderPath, actual)) return false;

                string infoPath = OutputPath(folderPath, expected.Basename,
                    NativeFileKind.Info);
                if (!TryReadExact(files, infoPath,
                        CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes,
                        out byte[] infoBytes)) return false;
                bool metadataCurrent;
                if (metadataEvidence != null)
                {
                    metadataCurrent = metadataEvidence.MatchesPersistedInfo(
                        source.SourceSnapshot.Manifest, receipt.SourceReference, infoBytes) &&
                        receipt.MatchesNativeMetadata(metadataEvidence.Stats,
                            metadataEvidence.RealTime, metadataEvidence.GameTime,
                            metadataEvidence.Version, metadataEvidence.InfoFormatVersion);
                }
                else
                {
                    metadataCurrent = CheckpointNativeMetadata.TryDecodeForManifest(
                        source.SourceSnapshot.Manifest, infoBytes,
                        out CheckpointNativeMetadata metadata, out _) &&
                        receipt.MatchesNativeMetadata(metadata.Stats, metadata.RealTime,
                            metadata.GameTime, metadata.Version, metadata.InfoFormatVersion);
                }
                if (!metadataCurrent ||
                    !VerifyAllOutputs(files, folderPath, actual) ||
                    !TryReadExact(files, entryPath,
                        CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                        out byte[] finalEntryBytes) ||
                    !CheckpointNativeMaterializationCodec.BytesEqual(
                        receipt.GetEncodedIndexCopy(), finalEntryBytes) ||
                    !TryLoadFolderIdentity(files, folderPath,
                        out string finalManagedDirectory, out Guid finalFolderIdentity) ||
                    finalManagedDirectory != managedDirectory ||
                    finalFolderIdentity != folderIdentity ||
                    HasPendingFile(files, managedDirectory) ||
                    HasTransactionArtifacts(files, managedDirectory, null) ||
                    !mutationLease.IsCurrent()) return false;

                return source.IsSourceLifetimeCurrent() &&
                    HasConcreteCustody(mutationLease, folderLease, folderPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SnapshotMatchesRecord(CheckpointCommittedSnapshot snapshot,
            CheckpointNativeMaterializationRecord record)
        {
            if (snapshot == null || !snapshot.IsOpen || record == null ||
                snapshot.Reference == null ||
                !snapshot.Reference.Equals(record.SourceReference) ||
                snapshot.Manifest == null || snapshot.Manifest.IsFreshEnrollmentBase ||
                snapshot.Manifest.ComponentCount < 3)
                return false;
            CheckpointManifest manifest = snapshot.Manifest;
            return BlobMatches(manifest.NativeData, record.DataLength,
                       record.GetDataDigest()) &&
                   BlobMatches(manifest.NativeInfo, record.InfoLength,
                       record.GetInfoDigest()) &&
                   BlobMatches(manifest.NativePositions, record.SourcePositionsLength,
                       record.GetSourcePositionsDigest());
        }

        private static bool BlobMatches(CheckpointBlobReference blob, ulong length,
            byte[] digest)
        {
            return blob != null && blob.ByteLength == length && digest != null &&
                CheckpointNativeMaterializationCodec.BytesEqual(blob.GetHash(), digest);
        }

        /// <summary>
        /// Lists only canonical owned entries. One corrupt entry or any in-flight
        /// transaction closes this mapped discovery result; legacy slots remain
        /// governed by their ordinary discovery policy. An entry that names a
        /// deleted save (its data and info files are both gone) is skipped, so one
        /// deleted save does not hide the others; see TryRetireDeletedSlot. A slot
        /// with only one of the two files left still closes the result.
        /// </summary>
        internal static bool TryListMaterializedSlots(string catalogRoot,
            string nativeSaveFolder,
            out CheckpointNativeMaterializationReadReceipt[] receipts,
            out CheckpointNativeMaterializationFailure failure)
            => TryListMaterializedSlots(catalogRoot, nativeSaveFolder,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipts, out failure);

        internal static bool TryListMaterializedSlots(string catalogRoot,
            string nativeSaveFolder, ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationReadReceipt[] receipts,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryListMaterializedSlotsCore(catalogRoot, nativeSaveFolder,
                    files, allowHalfDeleted: false, out receipts,
                    out _, out failure);
            }
            catch (Exception)
            {
                receipts = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Lists the same fully verified receipts as the strict typed list, and
        /// separately reports only entries whose exact catalog record and folder
        /// identity prove a half-deleted native slot. This is a presentation-only
        /// discovery view: it never repairs, retires, or deletes any native file.
        /// Corrupt, foreign, pending, or otherwise unverifiable entries still
        /// fail the complete indexed discovery result.
        /// </summary>
        internal static bool TryListMaterializedSlotsForDiscovery(string catalogRoot,
            string nativeSaveFolder,
            out CheckpointNativeMaterializationReadReceipt[] receipts,
            out string[] halfDeletedBasenames,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryListMaterializedSlotsCore(catalogRoot, nativeSaveFolder,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    allowHalfDeleted: true, out receipts,
                    out halfDeletedBasenames, out failure);
            }
            catch (Exception)
            {
                receipts = null;
                halfDeletedBasenames = null;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryListMaterializedSlotsCore(string catalogRoot,
            string nativeSaveFolder, ICheckpointPublicationFiles files,
            bool allowHalfDeleted,
            out CheckpointNativeMaterializationReadReceipt[] receipts,
            out string[] halfDeletedBasenames,
            out CheckpointNativeMaterializationFailure failure)
        {
            receipts = null;
            halfDeletedBasenames = null;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (files == null || !TryResolveNativeFolder(nativeSaveFolder,
                    out string folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeFolder;
                return false;
            }
            if (!CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    catalogRoot, folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidInput;
                return false;
            }
            string managedDirectory = ManagedPath(folderPath);
            if (!Directory.Exists(managedDirectory))
            {
                if (PathEntryExists(managedDirectory))
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
                }
                receipts = new CheckpointNativeMaterializationReadReceipt[0];
                halfDeletedBasenames = new string[0];
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }
            if (!TryLoadFolderIdentity(files, folderPath,
                    out string verifiedDirectory, out _) ||
                verifiedDirectory != managedDirectory || HasPendingFile(files, managedDirectory) ||
                HasTransactionArtifacts(files, managedDirectory, null))
            {
                failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                return false;
            }

            var basenames = new List<string>();
            try
            {
                int entries = 0;
                int total = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(managedDirectory))
                {
                    if (++total > MaximumPathEntries)
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    string name = Path.GetFileName(path);
                    if (!name.EndsWith(".entry", StringComparison.Ordinal)) continue;
                    if (++entries > CheckpointNativeMaterializationCodec.MaximumMaterializedSlots)
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    string basename = name.Substring(0, name.Length - ".entry".Length);
                    if (!CheckpointNativeMaterializationCodec.IsReservedBasename(basename))
                    {
                        failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                        return false;
                    }
                    basenames.Add(basename);
                }
            }
            catch (Exception)
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }

            var reopened = new List<CheckpointNativeMaterializationReadReceipt>(basenames.Count);
            var halfDeleted = new List<string>();
            for (int i = 0; i < basenames.Count; i++)
            {
                // A deleted save has nothing left to verify or open, and its
                // leftover entry must not close the list for the saves still there.
                long classified = DiscoveryStamp();
                if (IsDeletedSlotEntry(files, folderPath, basenames[i])) continue;
                if (allowHalfDeleted)
                {
                    if (!TryClassifyHalfDeletedSlot(files, folderPath,
                            basenames[i], out bool isHalfDeleted, out failure))
                        return false;
                    if (isHalfDeleted)
                    {
                        halfDeleted.Add(basenames[i]);
                        continue;
                    }
                }
                DiscoveryMark(0, ref classified);
                bool reopenedSlot = TryReopenReceipt(catalogRoot, folderPath, basenames[i], files,
                    out CheckpointNativeMaterializationReadReceipt receipt, out failure);
                DiscoveryMark(8, ref classified);
                if (!reopenedSlot)
                {
                    if (failure == CheckpointNativeMaterializationFailure.StaleSelection)
                        continue;
                    return false;
                }
                if (receipt == null) return false;
                reopened.Add(receipt);
            }
            receipts = reopened.ToArray();
            halfDeletedBasenames = halfDeleted.ToArray();
            failure = CheckpointNativeMaterializationFailure.None;
            return true;
        }

        private static bool TryClassifyHalfDeletedSlot(
            ICheckpointPublicationFiles files, string folderPath, string basename,
            out bool halfDeleted,
            out CheckpointNativeMaterializationFailure failure)
        {
            halfDeleted = false;
            failure = CheckpointNativeMaterializationFailure.InvalidIndex;
            if (!CheckpointPublicationLease.TryAcquire(folderPath,
                    out CheckpointPublicationLease folderLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                return false;
            }

            using (folderLease)
            {
                SlotEntryState state;
                try
                {
                    state = ClassifySlotEntry(files, folderPath, basename,
                        out _);
                }
                catch (Exception)
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }

                if (state == SlotEntryState.HalfDeleted)
                {
                    halfDeleted = true;
                    failure = CheckpointNativeMaterializationFailure.None;
                    return true;
                }
                if (state == SlotEntryState.FilesPresent ||
                    state == SlotEntryState.Gone || state == SlotEntryState.NoEntry)
                {
                    failure = CheckpointNativeMaterializationFailure.None;
                    return true;
                }
                failure = state == SlotEntryState.Pending
                    ? CheckpointNativeMaterializationFailure.PendingTransaction
                    : CheckpointNativeMaterializationFailure.InvalidIndex;
                return false;
            }
        }

        /// <summary>
        /// Removes the index entry of a save that was deleted, so it stops counting
        /// toward <c>MaximumMaterializedSlots</c> and a save of the same campaign can be
        /// written again. Returns true when no entry remains for the slot
        /// (<paramref name="removed"/> says whether this call removed it). It never opens
        /// the catalog: the campaign's history and the characters of absent players are
        /// kept.
        /// <list type="bullet">
        /// <item>Only a canonical entry bound to this folder and to this campaign's
        /// basename is touched, and never while a transaction is pending or has left an
        /// artifact.</item>
        /// <item>Nothing is removed unless the slot's native data and info files are both
        /// gone. A slot that was written again, or whose delete did not finish, keeps its
        /// entry and its files; the call returns false with
        /// <see cref="CheckpointNativeMaterializationFailure.SlotFilesPresent"/>.</item>
        /// <item>Everything is read again under the folder lease, immediately before the
        /// removal. The game's own delete removes only the data and info files; a
        /// positions sidecar that is left is removed first, as a plain file only (a
        /// directory, link or device at that path refuses the retire and nothing is
        /// removed), and only then the entry: an entry never goes while one of the slot's
        /// files is still named by it, and a stray sidecar without an entry would refuse
        /// the next save of the campaign.</item>
        /// </list>
        /// A failed retire is not fatal to a delete; the list rule covers it.
        /// </summary>
        internal static bool TryRetireDeletedSlot(string nativeSaveFolder, string basename,
            out bool removed, out CheckpointNativeMaterializationFailure failure)
            => TryRetireDeletedSlot(nativeSaveFolder, basename,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out removed, out failure);

        internal static bool TryRetireDeletedSlot(string nativeSaveFolder, string basename,
            ICheckpointPublicationFiles files, out bool removed,
            out CheckpointNativeMaterializationFailure failure)
        {
            try
            {
                return TryRetireDeletedSlotCore(nativeSaveFolder, basename, files,
                    out removed, out failure);
            }
            catch (Exception)
            {
                removed = false;
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryRetireDeletedSlotCore(string nativeSaveFolder,
            string basename, ICheckpointPublicationFiles files, out bool removed,
            out CheckpointNativeMaterializationFailure failure)
        {
            removed = false;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (files == null || !CheckpointNativeMaterializationCodec
                    .TryParseCampaignBasename(basename, out _)) return false;
            if (!TryResolveNativeFolder(nativeSaveFolder, out string folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidNativeFolder;
                return false;
            }
            string managedDirectory = ManagedPath(folderPath);
            if (!Directory.Exists(managedDirectory))
            {
                if (PathEntryExists(managedDirectory))
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
                }
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }

            // The first look decides only whether the lease is worth taking. The
            // decision to remove is made again under the lease.
            if (!ProvesRetirable(files, folderPath, basename, out _, out failure))
                return failure == CheckpointNativeMaterializationFailure.None;
            if (!CheckpointPublicationLease.TryAcquire(folderPath,
                    out CheckpointPublicationLease folderLease, out _))
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
            using (folderLease)
            {
                return TryRetireLeftoverUnderLease(files, folderPath, folderLease,
                    basename, out removed, out failure);
            }
        }

        /// <summary>
        /// Removes the entry of a slot whose data and info files are both gone, for a
        /// caller that holds the folder lease of <paramref name="folderPath"/>: the
        /// delete's retire, and a materialization that is about to write the slot or to
        /// count the entries. Returns true when no entry remains for the slot;
        /// <paramref name="removed"/> says whether this call removed it. Every proof is
        /// read here, immediately before the removal; see TryRetireDeletedSlot.
        /// </summary>
        private static bool TryRetireLeftoverUnderLease(ICheckpointPublicationFiles files,
            string folderPath, CheckpointPublicationLease folderLease, string basename,
            out bool removed, out CheckpointNativeMaterializationFailure failure)
        {
            removed = false;
            failure = CheckpointNativeMaterializationFailure.InvalidInput;
            string managedDirectory = ManagedPath(folderPath);
            if (!ProvesRetirable(files, folderPath, basename,
                    out bool sidecarLeft, out failure))
                return failure == CheckpointNativeMaterializationFailure.None;
            if (sidecarLeft)
            {
                string sidecar = OutputPath(folderPath, basename, NativeFileKind.Positions);
                if (!TryRequirePlainFile(sidecar))
                {
                    failure = CheckpointNativeMaterializationFailure.UnknownExistingFiles;
                    return false;
                }
                files.Delete(sidecar);
                if (PathEntryExists(sidecar))
                {
                    failure = CheckpointNativeMaterializationFailure.StorageFailure;
                    return false;
                }
                // The removal ran callbacks of the storage adapter: prove the
                // slot is still a deleted one before the entry goes.
                if (!ProvesRetirable(files, folderPath, basename, out _, out failure))
                    return failure == CheckpointNativeMaterializationFailure.None;
            }
            if (folderLease == null || !folderLease.IsHeldFor(folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            string entryPath = EntryPath(managedDirectory, basename);
            files.Delete(entryPath);
            if (PathEntryExists(entryPath))
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
            removed = true;
            failure = CheckpointNativeMaterializationFailure.None;
            return true;
        }

        /// <summary>
        /// For a materialization that holds the folder lease and has found the entry
        /// bound full: retires every other proven leftover (an entry whose data and info
        /// files are both gone) so that it stops counting toward the bound. A slot that
        /// keeps a file, an entry that is not whole and a sidecar that is not a plain file
        /// are left as they are. True when at least one entry was removed.
        /// </summary>
        private static bool SweepLeftoverEntries(ICheckpointPublicationFiles files,
            string folderPath, CheckpointPublicationLease folderLease,
            string managedDirectory, string keepBasename)
        {
            var candidates = new List<string>();
            try
            {
                int total = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(managedDirectory))
                {
                    if (++total > MaximumPathEntries) return false;
                    string name = Path.GetFileName(path);
                    if (!name.EndsWith(".entry", StringComparison.Ordinal)) continue;
                    string basename = name.Substring(0, name.Length - ".entry".Length);
                    if (string.Equals(basename, keepBasename, StringComparison.Ordinal) ||
                        !CheckpointNativeMaterializationCodec.TryParseCampaignBasename(
                            basename, out _)) continue;
                    candidates.Add(basename);
                    if (candidates.Count > CheckpointNativeMaterializationCodec.MaximumMaterializedSlots)
                        return false;
                }
            }
            catch (Exception) { return false; }

            int retired = 0;
            foreach (string basename in candidates)
            {
                if (PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Data)) ||
                    PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Info)))
                    continue;
                try
                {
                    if (TryRetireLeftoverUnderLease(files, folderPath, folderLease,
                            basename, out bool removed, out _) && removed) retired++;
                }
                catch (Exception) { /* best effort: this entry keeps counting */ }
            }
            return retired > 0;
        }

        /// <summary>
        /// True when the entry exists and its slot's data and info files are both gone.
        /// False with <c>None</c> means there is no entry (nothing to retire); false with
        /// another failure means the entry must stay.
        /// </summary>
        private static bool ProvesRetirable(ICheckpointPublicationFiles files,
            string folderPath, string basename, out bool sidecarLeft,
            out CheckpointNativeMaterializationFailure failure)
        {
            SlotEntryState state = ClassifySlotEntry(files, folderPath, basename,
                out sidecarLeft);
            switch (state)
            {
                case SlotEntryState.Gone:
                    failure = CheckpointNativeMaterializationFailure.None;
                    return true;
                case SlotEntryState.NoEntry:
                    failure = CheckpointNativeMaterializationFailure.None;
                    return false;
                case SlotEntryState.Pending:
                    failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                    return false;
                case SlotEntryState.FilesPresent:
                case SlotEntryState.HalfDeleted:
                    failure = CheckpointNativeMaterializationFailure.SlotFilesPresent;
                    return false;
                default:
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
            }
        }

        private enum SlotEntryState
        {
            /// <summary>The folder or the entry cannot be proven to belong to this basename.</summary>
            Unverifiable,
            /// <summary>A transaction is pending or has left an artifact.</summary>
            Pending,
            /// <summary>There is no entry for the basename.</summary>
            NoEntry,
            /// <summary>The data or the info file is still there.</summary>
            FilesPresent,
            /// <summary>Exactly one plain native data/info file remains.</summary>
            HalfDeleted,
            /// <summary>The data and the info file are both gone: the entry is a leftover.</summary>
            Gone
        }

        /// <summary>
        /// Reads one entry and the data and info paths it names. A positions sidecar
        /// is reported but does not decide: the game's own delete never removes it, and
        /// a sidecar alone loads nothing. Callers that act on the result hold the
        /// folder lease.
        /// </summary>
        private static SlotEntryState ClassifySlotEntry(ICheckpointPublicationFiles files,
            string folderPath, string basename, out bool sidecarPresent)
        {
            sidecarPresent = false;
            if (!CheckpointNativeMaterializationCodec.TryParseCampaignBasename(basename,
                    out Guid campaignId) ||
                !TryLoadFolderIdentity(files, folderPath, out string managedDirectory,
                    out Guid folderIdentity)) return SlotEntryState.Unverifiable;
            if (HasPendingFile(files, managedDirectory) ||
                HasTransactionArtifacts(files, managedDirectory, null))
                return SlotEntryState.Pending;
            string entryPath = EntryPath(managedDirectory, basename);
            if (!PathEntryExists(entryPath)) return SlotEntryState.NoEntry;
            if (!TryReadExact(files, entryPath,
                    CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                    out byte[] entryBytes) ||
                !CheckpointNativeMaterializationCodec.TryDecodeRecord(entryBytes,
                    out CheckpointNativeMaterializationRecord record) ||
                !SameFolder(record, folderPath, folderIdentity) ||
                record.Basename != basename || record.CampaignId != campaignId)
                return SlotEntryState.Unverifiable;
            string dataPath = OutputPath(folderPath, basename, NativeFileKind.Data);
            string infoPath = OutputPath(folderPath, basename, NativeFileKind.Info);
            bool dataPresent = PathEntryExists(dataPath);
            bool infoPresent = PathEntryExists(infoPath);
            if (dataPresent && infoPresent)
                return SlotEntryState.FilesPresent;
            if (dataPresent != infoPresent)
                return TryRequirePlainFile(dataPresent ? dataPath : infoPath)
                    ? SlotEntryState.HalfDeleted
                    : SlotEntryState.Unverifiable;
            sidecarPresent = PathEntryExists(
                OutputPath(folderPath, basename, NativeFileKind.Positions));
            return SlotEntryState.Gone;
        }

        /// <summary>
        /// True for an entry whose slot's data and info files are both absent (or that
        /// was retired since the folder was listed): the leftover of a deleted save. The
        /// lobby's delete also removes the positions sidecar, but the game's own save
        /// list removes only the data and info files, so the sidecar is not part of the
        /// question. A slot with one of the two files left is a partly deleted one and
        /// is not skipped. Read under the folder lease, so a materialization cannot be
        /// half way through its outputs; anything that cannot be proven, including a
        /// busy lease, a pending transaction and an entry that is not this folder's, is
        /// not skipped.
        /// </summary>
        private static bool IsDeletedSlotEntry(ICheckpointPublicationFiles files,
            string folderPath, string basename)
        {
            try
            {
                // A save that still has a file is the common case: no lease needed.
                if (PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Data)) ||
                    PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Info)))
                    return false;
                if (!CheckpointPublicationLease.TryAcquire(folderPath,
                        out CheckpointPublicationLease folderLease, out _)) return false;
                using (folderLease)
                {
                    SlotEntryState state = ClassifySlotEntry(files, folderPath, basename,
                        out _);
                    return state == SlotEntryState.Gone || state == SlotEntryState.NoEntry;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>True for the reserved native names even when their index is missing or corrupt.</summary>
        internal static bool MustUseMaterializationIndex(string basename)
            => CheckpointNativeMaterializationCodec.IsReservedBasename(basename);

        /// <summary>
        /// SaveSlotsMenuGUI.RedrawSlots removes values for which
        /// game_time.EqualsTo(0f, 1E-05f) is true. ExtentionTools.EqualsTo uses
        /// Mathf.Abs(a - b) < epsilon, so preserve that exact boundary here.
        /// The receipt must still bind the exact native metadata and source
        /// selection. Explicit deletion remains a separate user-action path.
        /// </summary>
        internal static bool ShouldKeepAutomaticallyClassifiedEmptySlot(
            CheckpointNativeMaterializationReadReceipt receipt, float nativeGameTime)
            => receipt != null && Math.Abs(nativeGameTime) < 0.00001f &&
               receipt.MatchesNativeGameTime(nativeGameTime) && receipt.IsCurrent();

        private static bool FinishTransaction(ICheckpointPublicationFiles files,
            string folderPath, string managedDirectory, Guid folderIdentity,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease,
            CheckpointCommittedSnapshot snapshot, byte[] oldRecordBytes,
            CheckpointNativeMaterializationRecord oldRecord, byte[] newRecordBytes,
            CheckpointNativeMaterializationRecord next, byte[] journalBytes,
            byte[] infoBytes, byte[] positionsBytes,
            out CheckpointNativeMaterializationFailure failure)
        {
            failure = CheckpointNativeMaterializationFailure.StorageFailure;
            if (!CheckpointNativeMaterializationCodec.TryDecodeJournal(journalBytes,
                    out Guid tx, out byte[] journalOld, out byte[] journalNew) ||
                !CheckpointNativeMaterializationCodec.BytesEqual(oldRecordBytes, journalOld) ||
                !CheckpointNativeMaterializationCodec.BytesEqual(newRecordBytes, journalNew) ||
                !SameFolder(next, folderPath, folderIdentity) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }

            CheckpointManifest manifest = snapshot.Manifest;
            if (!EnsureDataStage(files, managedDirectory, tx, snapshot,
                    manifest.GetComponent(0), next) ||
                !EnsureByteStage(files, managedDirectory, tx, "info", infoBytes,
                    next.InfoLength, next.GetInfoDigest()) ||
                !EnsureByteStage(files, managedDirectory, tx, "positions", positionsBytes,
                    next.PositionsLength, next.GetPositionsDigest()) ||
                !EnsureByteStage(files, managedDirectory, tx, "index", newRecordBytes,
                    (ulong)newRecordBytes.Length, HashBytes(newRecordBytes)))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }

            if (!IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }

            if (!InstallOutput(files, folderPath, managedDirectory, tx, journalBytes,
                    folderIdentity, mutationLease, folderLease,
                    "data", NativeFileKind.Data, oldRecord, next) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                !InstallOutput(files, folderPath, managedDirectory, tx, journalBytes,
                    folderIdentity, mutationLease, folderLease,
                    "info", NativeFileKind.Info, oldRecord, next) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                !InstallOutput(files, folderPath, managedDirectory, tx, journalBytes,
                    folderIdentity, mutationLease, folderLease,
                    "positions", NativeFileKind.Positions, oldRecord, next) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }

            if (!VerifyAllOutputs(files, folderPath, next) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            string entryPath = EntryPath(managedDirectory, next.Basename);
            if (!InstallIndex(files, folderPath, managedDirectory, tx,
                    journalBytes, folderIdentity, mutationLease, folderLease,
                    entryPath, oldRecordBytes, newRecordBytes, oldRecord) ||
                !VerifyAllOutputs(files, folderPath, next))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }
            if (!TryReadExact(files, entryPath,
                    CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                    out byte[] installedIndex) ||
                !CheckpointNativeMaterializationCodec.BytesEqual(
                    installedIndex, newRecordBytes) ||
                !CheckpointNativeMaterializationCodec.TryDecodeRecord(installedIndex,
                    out CheckpointNativeMaterializationRecord reopenedIndex) ||
                !RecordMatchesSelection(reopenedIndex, mutationLease, folderPath,
                    folderIdentity, next.Basename) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }

            // The index is the only discovery gate. Keep the journal until all
            // exact stages are gone; a crash during cleanup can replay idempotently.
            if (!DeleteIfExact(files, StagePath(managedDirectory, tx, "data"),
                    next.DataLength, next.GetDataDigest(), folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                !DeleteIfExact(files, StagePath(managedDirectory, tx, "info"),
                    next.InfoLength, next.GetInfoDigest(), folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                !DeleteIfExact(files, StagePath(managedDirectory, tx, "positions"),
                    next.PositionsLength, next.GetPositionsDigest(), folderPath,
                    managedDirectory, folderIdentity, tx, journalBytes,
                    mutationLease, folderLease) ||
                !DeleteIfExact(files, StagePath(managedDirectory, tx, "index"),
                    (ulong)newRecordBytes.Length, HashBytes(newRecordBytes), folderPath,
                    managedDirectory, folderIdentity, tx, journalBytes,
                    mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }
            if (oldRecord != null)
            {
                GetFileDescriptor(oldRecord, NativeFileKind.Data,
                    out ulong oldDataLength, out byte[] oldDataDigest);
                GetFileDescriptor(oldRecord, NativeFileKind.Info,
                    out ulong oldInfoLength, out byte[] oldInfoDigest);
                GetFileDescriptor(oldRecord, NativeFileKind.Positions,
                    out ulong oldPositionsLength, out byte[] oldPositionsDigest);
                if (!DeleteIfExact(files, StagePath(managedDirectory, tx, "old-data"),
                        oldDataLength, oldDataDigest, folderPath, managedDirectory,
                        folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                    !DeleteIfExact(files, StagePath(managedDirectory, tx, "old-info"),
                        oldInfoLength, oldInfoDigest, folderPath, managedDirectory,
                        folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                    !DeleteIfExact(files, StagePath(managedDirectory, tx, "old-positions"),
                        oldPositionsLength, oldPositionsDigest, folderPath,
                        managedDirectory, folderIdentity, tx, journalBytes,
                        mutationLease, folderLease))
                {
                    failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                    return false;
                }
                if (!DeleteIfExact(files, StagePath(managedDirectory, tx, "old-index"),
                        (ulong)oldRecordBytes.Length, HashBytes(oldRecordBytes),
                        folderPath, managedDirectory, folderIdentity, tx, journalBytes,
                        mutationLease, folderLease))
                {
                    failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                    return false;
                }
            }
            string pendingPath = Path.Combine(managedDirectory, PendingFileName);
            if (!TryReadExact(files, pendingPath,
                    CheckpointNativeMaterializationCodec.MaximumJournalBytes,
                    out byte[] finalJournal) ||
                !CheckpointNativeMaterializationCodec.BytesEqual(journalBytes, finalJournal) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
            {
                failure = CheckpointNativeMaterializationFailure.AmbiguousRecovery;
                return false;
            }
            files.Delete(pendingPath);
            if (PathEntryExists(pendingPath))
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
            if (!mutationLease.IsCurrent() ||
                !HasConcreteCustody(mutationLease, folderLease, folderPath))
            {
                failure = CheckpointNativeMaterializationFailure.StaleSelection;
                return false;
            }
            failure = CheckpointNativeMaterializationFailure.None;
            return true;
        }

        private static bool TryBuildRecord(CheckpointCommittedSnapshot snapshot,
            ActiveCampaignSelectionMutationLease lease, string folderPath,
            Guid folderIdentity, string basename,
            CheckpointNativeMaterializationKind kind, Guid transactionId,
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationRecord record,
            out byte[] infoBytes, out byte[] positionsBytes,
            out CheckpointNativeMaterializationFailure failure)
        {
            record = null;
            infoBytes = null;
            positionsBytes = null;
            failure = CheckpointNativeMaterializationFailure.InvalidSnapshot;
            if (snapshot == null || lease == null || snapshot.Manifest == null ||
                snapshot.Manifest.IsFreshEnrollmentBase ||
                snapshot.Reference == null || !snapshot.Reference.Equals(lease.CurrentHead) ||
                snapshot.Reference.CampaignId != lease.CampaignId ||
                lease.SelectionGeneration == 0 || lease.StoreId == Guid.Empty ||
                lease.SelectionAnchor == null || transactionId == Guid.Empty ||
                !CheckpointNativeMaterializationCodec.TryParseCampaignBasename(basename,
                    out Guid namedCampaign) || namedCampaign != lease.CampaignId) return false;
            try
            {
                CheckpointManifest manifest = snapshot.Manifest;
                if (manifest.NativeData == null || manifest.NativeInfo == null ||
                    manifest.NativePositions == null || manifest.ComponentCount < 3 ||
                    manifest.NativeData.ByteLength > CheckpointNativeMaterializationCodec.MaximumNativeDataBytes ||
                    manifest.NativeInfo.ByteLength > CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes ||
                    manifest.NativePositions.ByteLength > CheckpointNativeMaterializationCodec.MaximumPositionsBytes ||
                    !TryReadComponent(snapshot, manifest.GetComponent(1),
                        CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes,
                        out infoBytes) ||
                    !DigestIs(infoBytes, manifest.NativeInfo.GetHash()))
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidSnapshot;
                    return false;
                }
                if (metadataEvidence == null
                    ? !CheckpointNativeMetadata.TryDecodeForManifest(manifest, infoBytes,
                        out CheckpointNativeMetadata _, out _)
                    : !metadataEvidence.MatchesPersistedInfo(manifest,
                        snapshot.Reference, infoBytes))
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidNativeMetadata;
                    return false;
                }
                if (!TryReadComponent(snapshot, manifest.GetComponent(2),
                        CheckpointNativeMaterializationCodec.MaximumPositionsBytes,
                        out byte[] sourcePositionsBytes) ||
                    !DigestIs(sourcePositionsBytes, manifest.NativePositions.GetHash()) ||
                    !CheckpointCharacterPositionsCodec.TryDecode(sourcePositionsBytes,
                        out CheckpointCharacterPositions sourcePositions, out _) ||
                    sourcePositions == null)
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidPositions;
                    return false;
                }
                var players = new List<CheckpointCharacterPosition>(sourcePositions.PlayerCount);
                for (int i = 0; i < sourcePositions.PlayerCount; i++)
                    players.Add(sourcePositions.GetPlayer(i));
                bool slotRewritten = !string.Equals(sourcePositions.Slot, basename,
                    StringComparison.Ordinal);
                string targetSlot = slotRewritten ? basename : sourcePositions.Slot;
                if (!CheckpointCharacterPositionsCodec.TryEncode(targetSlot,
                        sourcePositions.SavedAtUtc, players,
                        out CheckpointCharacterPositions rebound, out _) || rebound == null)
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidPositions;
                    return false;
                }
                positionsBytes = rebound.GetEncodedBytes();
                if (positionsBytes == null || positionsBytes.Length == 0 ||
                    positionsBytes.Length > CheckpointNativeMaterializationCodec.MaximumPositionsBytes)
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidPositions;
                    return false;
                }
                byte[] dataDigest = manifest.NativeData.GetHash();
                byte[] infoDigest = manifest.NativeInfo.GetHash();
                byte[] sourcePositionDigest = manifest.NativePositions.GetHash();
                byte[] positionsDigest = HashBytes(positionsBytes);
                if (!lease.IsCurrent())
                {
                    failure = CheckpointNativeMaterializationFailure.StaleSelection;
                    return false;
                }
                record = new CheckpointNativeMaterializationRecord(kind,
                    folderPath, folderIdentity, basename, lease.StoreId,
                    lease.CampaignId, lease.SelectionGeneration, lease.AnchorKind,
                    lease.SelectionAnchor, snapshot.Reference, transactionId,
                    manifest.NativeData.ByteLength, manifest.NativeInfo.ByteLength,
                    manifest.NativePositions.ByteLength, (ulong)positionsBytes.Length,
                    dataDigest, infoDigest, sourcePositionDigest, positionsDigest,
                    slotRewritten);
                if (!CheckpointNativeMaterializationCodec.TryEncodeRecord(record, out _))
                {
                    record = null;
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
                }
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }
            catch (Exception)
            {
                record = null;
                infoBytes = null;
                positionsBytes = null;
                failure = CheckpointNativeMaterializationFailure.InvalidSnapshot;
                return false;
            }
        }

        private static bool EnsureDataStage(ICheckpointPublicationFiles files,
            string managedDirectory, Guid tx, CheckpointCommittedSnapshot snapshot,
            CheckpointComponentReference component,
            CheckpointNativeMaterializationRecord record)
        {
            string stage = StagePath(managedDirectory, tx, "data");
            if (PathEntryExists(stage))
                return VerifyFile(files, stage, record.DataLength, record.GetDataDigest());
            string temporary = WriteTemporaryPath(managedDirectory, tx, "data");
            if (PathEntryExists(temporary)) return false;
            try
            {
                using (Stream input = snapshot.OpenComponentRead(component))
                using (Stream output = files.CreateNew(temporary))
                {
                    if (!CopyExact(input, output, record.DataLength,
                            record.GetDataDigest())) return false;
                    files.FlushToDisk(output);
                }
                files.Move(temporary, stage);
                return VerifyFile(files, stage, record.DataLength, record.GetDataDigest());
            }
            catch (Exception) { return false; }
        }

        private static bool EnsureByteStage(ICheckpointPublicationFiles files,
            string managedDirectory, Guid tx, string role, byte[] bytes,
            ulong expectedLength, byte[] expectedDigest)
        {
            string stage = StagePath(managedDirectory, tx, role);
            if (PathEntryExists(stage))
                return VerifyFile(files, stage, expectedLength, expectedDigest);
            string temporary = WriteTemporaryPath(managedDirectory, tx, role);
            if (PathEntryExists(temporary) || bytes == null ||
                (ulong)bytes.Length != expectedLength || !DigestIs(bytes, expectedDigest)) return false;
            try
            {
                using (Stream output = files.CreateNew(temporary))
                {
                    output.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(output);
                }
                files.Move(temporary, stage);
                return VerifyFile(files, stage, expectedLength, expectedDigest);
            }
            catch (Exception) { return false; }
        }

        private static bool CopyExact(Stream input, Stream output, ulong expectedLength,
            byte[] expectedDigest)
        {
            if (input == null || output == null || !input.CanRead || !output.CanWrite ||
                expectedLength == 0 || expectedLength > CheckpointNativeMaterializationCodec.MaximumNativeDataBytes)
                return false;
            byte[] buffer = new byte[CopyBufferBytes];
            using (SHA256 algorithm = SHA256.Create())
            {
                ulong remaining = expectedLength;
                while (remaining > 0)
                {
                    int requested = (int)Math.Min((ulong)buffer.Length, remaining);
                    int read = input.Read(buffer, 0, requested);
                    if (read <= 0 || read > requested) return false;
                    algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                    output.Write(buffer, 0, read);
                    remaining -= (ulong)read;
                }
                if (input.ReadByte() != -1) return false;
                algorithm.TransformFinalBlock(new byte[0], 0, 0);
                return CheckpointNativeMaterializationCodec.BytesEqual(
                    algorithm.Hash, expectedDigest);
            }
        }

        private static bool InstallOutput(ICheckpointPublicationFiles files,
            string folderPath, string managedDirectory, Guid tx, byte[] journalBytes,
            Guid folderIdentity, ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease, string role,
            NativeFileKind fileKind, CheckpointNativeMaterializationRecord oldRecord,
            CheckpointNativeMaterializationRecord next)
        {
            string target = OutputPath(folderPath, next.Basename, fileKind);
            string stage = StagePath(managedDirectory, tx, role);
            string backup = StagePath(managedDirectory, tx, "old-" + role);
            GetFileDescriptor(next, fileKind, out ulong newLength, out byte[] newDigest);
            ulong oldLength = 0;
            byte[] oldDigest = null;
            if (oldRecord != null)
                GetFileDescriptor(oldRecord, fileKind, out oldLength, out oldDigest);

            bool hasBackup = PathEntryExists(backup);
            if (hasBackup && (oldRecord == null ||
                !VerifyFile(files, backup, oldLength, oldDigest))) return false;
            if (VerifyFile(files, target, newLength, newDigest)) return true;
            if (!VerifyFile(files, stage, newLength, newDigest)) return false;

            if (oldRecord == null)
            {
                if (PathEntryExists(target) ||
                    !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                        folderIdentity, tx, journalBytes, mutationLease, folderLease))
                    return false;
                // Move never overwrites a path that appeared after the absence
                // check; an unknown native sibling therefore remains intact.
                files.Move(stage, target);
                return VerifyFile(files, target, newLength, newDigest);
            }

            if (!hasBackup)
            {
                if (!VerifyFile(files, target, oldLength, oldDigest) ||
                    !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                        folderIdentity, tx, journalBytes, mutationLease, folderLease))
                    return false;
                if (PathEntryExists(backup)) return false;
                // Preserve a changed value that races the digest read: Move is
                // non-replacing, then the staged backup is verified before the
                // new candidate can be installed.
                files.Move(target, backup);
                if (!VerifyFile(files, backup, oldLength, oldDigest)) return false;
            }

            if (PathEntryExists(target) ||
                !VerifyFile(files, stage, newLength, newDigest) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
                return false;
            files.Move(stage, target);
            return VerifyFile(files, target, newLength, newDigest);
        }

        private static bool InstallIndex(ICheckpointPublicationFiles files,
            string folderPath, string managedDirectory, Guid tx, byte[] journalBytes,
            Guid folderIdentity, ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease, string entryPath,
            byte[] oldRecordBytes, byte[] newRecordBytes,
            CheckpointNativeMaterializationRecord oldRecord)
        {
            string stage = StagePath(managedDirectory, tx, "index");
            string backup = StagePath(managedDirectory, tx, "old-index");
            byte[] newDigest = HashBytes(newRecordBytes);
            ulong newLength = (ulong)newRecordBytes.Length;
            ulong oldLength = (ulong)(oldRecordBytes?.Length ?? 0);
            byte[] oldDigest = oldRecordBytes == null ? null : HashBytes(oldRecordBytes);

            bool hasBackup = PathEntryExists(backup);
            if (hasBackup && (oldRecordBytes == null ||
                !VerifyFile(files, backup, oldLength, oldDigest))) return false;
            if (TryReadExact(files, entryPath,
                    CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                    out byte[] existing))
            {
                if (CheckpointNativeMaterializationCodec.BytesEqual(existing, newRecordBytes))
                    return true;
                if (hasBackup || oldRecordBytes == null || oldRecord == null ||
                    !CheckpointNativeMaterializationCodec.BytesEqual(existing, oldRecordBytes))
                    return false;
            }
            else if (PathEntryExists(entryPath) ||
                (oldRecordBytes != null && !hasBackup)) return false;

            if (!hasBackup && oldRecordBytes != null)
            {
                if (!IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                        folderIdentity, tx, journalBytes, mutationLease, folderLease) ||
                    PathEntryExists(backup)) return false;
                files.Move(entryPath, backup);
                if (!VerifyFile(files, backup, oldLength, oldDigest)) return false;
            }

            if (PathEntryExists(entryPath) ||
                !VerifyFile(files, stage, newLength, newDigest) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, tx, journalBytes, mutationLease, folderLease))
                return false;
            files.Move(stage, entryPath);
            return TryReadExact(files, entryPath,
                CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                out byte[] installed) &&
                CheckpointNativeMaterializationCodec.BytesEqual(installed, newRecordBytes);
        }

        private static bool TryReadExistingRecord(ICheckpointPublicationFiles files,
            string path, out byte[] bytes,
            out CheckpointNativeMaterializationRecord record,
            out CheckpointNativeMaterializationFailure failure)
        {
            bytes = null;
            record = null;
            failure = CheckpointNativeMaterializationFailure.None;
            if (!PathEntryExists(path)) return true;
            if (!TryReadExact(files, path,
                    CheckpointNativeMaterializationCodec.MaximumRecordBytes,
                    out bytes) ||
                !CheckpointNativeMaterializationCodec.TryDecodeRecord(bytes, out record))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                return false;
            }
            if (!string.Equals(Path.GetFileNameWithoutExtension(path), record.Basename,
                    StringComparison.Ordinal))
            {
                failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                return false;
            }
            return true;
        }

        private static bool InstallJournal(ICheckpointPublicationFiles files,
            string managedDirectory, Guid tx, byte[] journalBytes)
        {
            string path = Path.Combine(managedDirectory, PendingFileName);
            if (PathEntryExists(path)) return false;
            string temporary = WriteTemporaryPath(managedDirectory, tx, "journal");
            if (PathEntryExists(temporary)) return false;
            try
            {
                using (Stream output = files.CreateNew(temporary))
                {
                    output.Write(journalBytes, 0, journalBytes.Length);
                    files.FlushToDisk(output);
                }
                files.Move(temporary, path);
                return TryReadExact(files, path,
                    CheckpointNativeMaterializationCodec.MaximumJournalBytes,
                    out byte[] reopened) &&
                    CheckpointNativeMaterializationCodec.BytesEqual(journalBytes, reopened);
            }
            catch (Exception) { return false; }
        }

        private static bool EnsureNoPendingOrOrphanStage(ICheckpointPublicationFiles files,
            string folderPath, out string managedDirectory, out Guid folderIdentity,
            out CheckpointNativeMaterializationFailure failure)
        {
            managedDirectory = null;
            folderIdentity = Guid.Empty;
            failure = CheckpointNativeMaterializationFailure.InvalidIndex;
            if (!EnsureManagedDirectory(files, folderPath, out managedDirectory,
                    out folderIdentity)) return false;
            if (HasPendingFile(files, managedDirectory) ||
                HasTransactionArtifacts(files, managedDirectory, null))
            {
                failure = CheckpointNativeMaterializationFailure.PendingTransaction;
                return false;
            }
            failure = CheckpointNativeMaterializationFailure.None;
            return true;
        }

        private static bool EnsureManagedDirectory(ICheckpointPublicationFiles files,
            string folderPath, out string managedDirectory, out Guid identity)
        {
            managedDirectory = ManagedPath(folderPath);
            identity = Guid.Empty;
            try
            {
                bool existed = Directory.Exists(managedDirectory);
                if (!existed)
                {
                    if (PathEntryExists(managedDirectory)) return false;
                    CheckpointPublicationDurability.CreateDirectory(managedDirectory);
                }
                if (!IsPlainDirectory(managedDirectory) ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(managedDirectory)) return false;

                string identityPath = Path.Combine(managedDirectory, FolderIdentityFileName);
                if (PathEntryExists(identityPath))
                {
                    if (!TryReadExact(files, identityPath, 4 + 1 + 16 + 2 +
                            CheckpointNativeMaterializationCodec.MaximumFolderPathBytes + 32,
                            out byte[] encoded) ||
                        !CheckpointNativeMaterializationCodec.TryDecodeFolderIdentity(
                            encoded, folderPath, out identity)) return false;
                    return true;
                }
                if (existed)
                {
                    foreach (string _ in Directory.EnumerateFileSystemEntries(managedDirectory))
                        return false;
                }
                identity = Guid.NewGuid();
                if (!CheckpointNativeMaterializationCodec.TryEncodeFolderIdentity(
                        folderPath, identity, out byte[] marker)) return false;
                string temporary = Path.Combine(managedDirectory,
                    ".write-" + Guid.NewGuid().ToString("N") + "-folder");
                using (Stream output = files.CreateNew(temporary))
                {
                    output.Write(marker, 0, marker.Length);
                    files.FlushToDisk(output);
                }
                files.Move(temporary, identityPath);
                return TryReadExact(files, identityPath, marker.Length,
                        out byte[] reopened) &&
                    CheckpointNativeMaterializationCodec.BytesEqual(marker, reopened) &&
                    CheckpointNativeMaterializationCodec.TryDecodeFolderIdentity(
                        reopened, folderPath, out Guid reopenedIdentity) &&
                    reopenedIdentity == identity;
            }
            catch (Exception)
            {
                identity = Guid.Empty;
                return false;
            }
        }

        private static bool TryLoadFolderIdentity(ICheckpointPublicationFiles files,
            string folderPath, out string managedDirectory, out Guid identity)
        {
            managedDirectory = ManagedPath(folderPath);
            identity = Guid.Empty;
            if (!Directory.Exists(managedDirectory) || !IsPlainDirectory(managedDirectory) ||
                !CheckpointPublicationDurability.ValidateExistingDirectory(managedDirectory))
                return false;
            string path = Path.Combine(managedDirectory, FolderIdentityFileName);
            return TryReadExact(files, path, 4 + 1 + 16 + 2 +
                    CheckpointNativeMaterializationCodec.MaximumFolderPathBytes + 32,
                out byte[] bytes) &&
                CheckpointNativeMaterializationCodec.TryDecodeFolderIdentity(
                    bytes, folderPath, out identity);
        }

        private static bool TryReadComponent(CheckpointCommittedSnapshot snapshot,
            CheckpointComponentReference component, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (snapshot == null || component == null || maximumBytes <= 0 ||
                component.Blob == null || component.Blob.ByteLength == 0 ||
                component.Blob.ByteLength > (ulong)maximumBytes) return false;
            try
            {
                int length = checked((int)component.Blob.ByteLength);
                var owned = new byte[length];
                using (Stream input = snapshot.OpenComponentRead(component))
                {
                    int offset = 0;
                    while (offset < owned.Length)
                    {
                        int read = input.Read(owned, offset, owned.Length - offset);
                        if (read <= 0 || read > owned.Length - offset) return false;
                        offset += read;
                    }
                    if (input.ReadByte() != -1) return false;
                }
                bytes = owned;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadExact(ICheckpointPublicationFiles files,
            string path, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (files == null || string.IsNullOrEmpty(path) || maximumBytes <= 0 ||
                !TryRequirePlainFile(path)) return false;
            try
            {
                using (Stream input = files.OpenRead(path))
                {
                    if (input == null || !input.CanRead || input.CanWrite) return false;
                    var buffer = new byte[maximumBytes];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = input.Read(buffer, offset, buffer.Length - offset);
                        if (read < 0 || read > buffer.Length - offset) return false;
                        if (read == 0) break;
                        offset += read;
                    }
                    if (offset == buffer.Length && input.ReadByte() != -1) return false;
                    if (offset == 0) return false;
                    if (offset != buffer.Length) Array.Resize(ref buffer, offset);
                    bytes = buffer;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Set by the mod at startup (PersistenceHotPathCache.VerifiedFileGate):
        /// runs the check unless this exact file, unchanged since (same length
        /// and write time, no write through this process), already passed the
        /// same check. Unset in the harnesses, where every check runs.
        /// </summary>
        internal static Func<string, string, bool, Func<bool>, bool> VerifiedFileGate { get; set; }

        private static bool VerifyFile(ICheckpointPublicationFiles files, string path,
            ulong expectedLength, byte[] expectedDigest)
        {
            if (expectedLength == 0 || expectedDigest == null || expectedDigest.Length != 32 ||
                expectedLength > (ulong)CheckpointNativeMaterializationCodec.MaximumNativeDataBytes ||
                !TryRequirePlainFile(path)) return false;
            // A receipt check hashes all three native files, and gameplay asks
            // for receipts per message, so an unchanged file is hashed once.
            Func<string, string, bool, Func<bool>, bool> gate = VerifiedFileGate;
            if (gate == null)
                return VerifyFileContent(files, path, expectedLength, expectedDigest);
            string identity = "native|" + expectedLength.ToString(
                System.Globalization.CultureInfo.InvariantCulture) + "|" +
                BitConverter.ToString(expectedDigest);
            try
            {
                return gate(path, identity, false,
                    () => VerifyFileContent(files, path, expectedLength, expectedDigest));
            }
            catch (Exception) { return false; }
        }

        private static bool VerifyFileContent(ICheckpointPublicationFiles files, string path,
            ulong expectedLength, byte[] expectedDigest)
        {
            try
            {
                using (Stream input = files.OpenRead(path))
                using (SHA256 algorithm = SHA256.Create())
                {
                    if (input == null || !input.CanRead || input.CanWrite) return false;
                    byte[] buffer = new byte[CopyBufferBytes];
                    ulong remaining = expectedLength;
                    while (remaining > 0)
                    {
                        int requested = (int)Math.Min((ulong)buffer.Length, remaining);
                        int read = input.Read(buffer, 0, requested);
                        if (read <= 0 || read > requested) return false;
                        algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                        remaining -= (ulong)read;
                    }
                    if (input.ReadByte() != -1) return false;
                    algorithm.TransformFinalBlock(new byte[0], 0, 0);
                    return CheckpointNativeMaterializationCodec.BytesEqual(
                        algorithm.Hash, expectedDigest);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool VerifyAllOutputs(ICheckpointPublicationFiles files,
            string folderPath, CheckpointNativeMaterializationRecord record)
        {
            return VerifyFile(files, OutputPath(folderPath, record.Basename, NativeFileKind.Data),
                       record.DataLength, record.GetDataDigest()) &&
                   VerifyFile(files, OutputPath(folderPath, record.Basename, NativeFileKind.Info),
                       record.InfoLength, record.GetInfoDigest()) &&
                   VerifyFile(files, OutputPath(folderPath, record.Basename, NativeFileKind.Positions),
                       record.PositionsLength, record.GetPositionsDigest());
        }

        private static bool HasConcreteCustody(
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease, string folderPath)
        {
            return mutationLease != null && folderLease != null &&
                mutationLease.IsLeaseCustodyCurrent() &&
                folderLease.IsHeldFor(folderPath);
        }

        private static bool IsTransactionCustodyCurrent(
            ICheckpointPublicationFiles files, string folderPath,
            string managedDirectory, Guid folderIdentity, Guid transactionId,
            byte[] journalBytes,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease)
        {
            string pendingPath = Path.Combine(managedDirectory, PendingFileName);
            if (!TryLoadFolderIdentity(files, folderPath,
                    out string verifiedDirectory, out Guid verifiedIdentity) ||
                verifiedDirectory != managedDirectory || verifiedIdentity != folderIdentity ||
                !TryReadExact(files, pendingPath,
                    CheckpointNativeMaterializationCodec.MaximumJournalBytes,
                    out byte[] currentJournal) ||
                !CheckpointNativeMaterializationCodec.BytesEqual(
                    journalBytes, currentJournal) ||
                HasTransactionArtifacts(files, managedDirectory, transactionId, true) ||
                !mutationLease.IsCurrent()) return false;
            return HasConcreteCustody(mutationLease, folderLease, folderPath);
        }

        private static bool OutputsAreRecognized(ICheckpointPublicationFiles files,
            string folderPath, string managedDirectory, Guid transactionId,
            CheckpointNativeMaterializationRecord oldRecord,
            CheckpointNativeMaterializationRecord nextRecord)
        {
            return IsOutputStateRecognized(files, folderPath, NativeFileKind.Data,
                       managedDirectory, transactionId, oldRecord, nextRecord) &&
                   IsOutputStateRecognized(files, folderPath, NativeFileKind.Info,
                       managedDirectory, transactionId, oldRecord, nextRecord) &&
                   IsOutputStateRecognized(files, folderPath, NativeFileKind.Positions,
                       managedDirectory, transactionId, oldRecord, nextRecord);
        }

        private static bool IsOutputStateRecognized(ICheckpointPublicationFiles files,
            string folderPath, NativeFileKind kind, string managedDirectory,
            Guid transactionId,
            CheckpointNativeMaterializationRecord oldRecord,
            CheckpointNativeMaterializationRecord nextRecord)
        {
            string path = OutputPath(folderPath, nextRecord.Basename, kind);
            GetFileDescriptor(nextRecord, kind, out ulong nextLength, out byte[] nextDigest);
            if (VerifyFile(files, path, nextLength, nextDigest)) return true;
            if (!PathEntryExists(path))
            {
                if (oldRecord == null) return true;
                string role = kind == NativeFileKind.Data ? "data" :
                    kind == NativeFileKind.Info ? "info" : "positions";
                GetFileDescriptor(oldRecord, kind, out ulong backedUpLength,
                    out byte[] backedUpDigest);
                return VerifyFile(files,
                    StagePath(managedDirectory, transactionId, "old-" + role),
                    backedUpLength, backedUpDigest);
            }
            if (oldRecord == null) return false;
            GetFileDescriptor(oldRecord, kind, out ulong oldLength, out byte[] oldDigest);
            return VerifyFile(files, path, oldLength, oldDigest);
        }

        private static bool DeleteIfExact(ICheckpointPublicationFiles files, string path,
            ulong length, byte[] digest, string folderPath, string managedDirectory,
            Guid folderIdentity, Guid transactionId, byte[] journalBytes,
            ActiveCampaignSelectionMutationLease mutationLease,
            CheckpointPublicationLease folderLease)
        {
            if (!PathEntryExists(path)) return true;
            if (!VerifyFile(files, path, length, digest) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, transactionId, journalBytes, mutationLease, folderLease) ||
                !VerifyFile(files, path, length, digest) ||
                !IsTransactionCustodyCurrent(files, folderPath, managedDirectory,
                    folderIdentity, transactionId, journalBytes, mutationLease, folderLease))
                return false;
            files.Delete(path);
            return !PathEntryExists(path);
        }

        private static bool TryRequirePlainFile(string path)
        {
            try
            {
                if (!File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool IsPlainDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == FileAttributes.Directory;
            }
            catch (Exception) { return false; }
        }

        private static bool PathEntryExists(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return true; }
        }

        private static bool TryResolveNativeFolder(string path, out string folderPath)
        {
            folderPath = null;
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0) return false;
            try
            {
                string full = Path.GetFullPath(path);
                string trimmed = TrimEndingSeparator(full);
                DirectoryInfo current = new DirectoryInfo(trimmed);
                if (!current.Exists) return false;
                DirectoryInfo walk = current;
                while (walk != null)
                {
                    FileAttributes attributes = File.GetAttributes(walk.FullName);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        return false;
                    walk = walk.Parent;
                }
                folderPath = trimmed;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static string TrimEndingSeparator(string path)
        {
            string root = Path.GetPathRoot(path);
            int end = path.Length;
            while (end > (root == null ? 0 : root.Length) &&
                   (path[end - 1] == Path.DirectorySeparatorChar ||
                    path[end - 1] == Path.AltDirectorySeparatorChar)) end--;
            return end == path.Length ? path : path.Substring(0, end);
        }

        private static bool HasPendingFile(ICheckpointPublicationFiles files,
            string managedDirectory)
        {
            string path = Path.Combine(managedDirectory, PendingFileName);
            if (!PathEntryExists(path)) return false;
            return true;
        }

        private static bool HasTransactionArtifacts(ICheckpointPublicationFiles files,
            string managedDirectory, Guid? allowedTransaction)
        {
            if (!Directory.Exists(managedDirectory)) return false;
            try
            {
                int seen = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(managedDirectory))
                {
                    if (++seen > MaximumPathEntries) return true;
                    string name = Path.GetFileName(path);
                    if (name == FolderIdentityFileName || name == PendingFileName ||
                        name.EndsWith(".entry", StringComparison.Ordinal)) continue;
                    if (name.StartsWith(".write-", StringComparison.Ordinal)) return true;
                    if (TryParseTransactionArtifact(name, out Guid tx))
                    {
                        if (allowedTransaction.HasValue && tx == allowedTransaction.Value) continue;
                        return true;
                    }
                    // Preserve unknown entries. They do not authorize a mapped
                    // slot and are never opened or removed by this store.
                }
                return false;
            }
            catch (Exception) { return true; }
        }

        private static bool TryParseTransactionArtifact(string name, out Guid tx)
        {
            tx = Guid.Empty;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(".tx-", StringComparison.Ordinal) ||
                name.Length < 4 + 32 + 1) return false;
            return Guid.TryParseExact(name.Substring(4, 32), "N", out tx) && tx != Guid.Empty;
        }

        private static bool HasRoomForAnotherEntry(ICheckpointPublicationFiles files,
            string managedDirectory, bool replacing,
            out CheckpointNativeMaterializationFailure failure)
        {
            failure = CheckpointNativeMaterializationFailure.InvalidIndex;
            try
            {
                int entries = 0;
                int total = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(managedDirectory))
                {
                    if (++total > MaximumPathEntries) return false;
                    string name = Path.GetFileName(path);
                    if (name.EndsWith(".entry", StringComparison.Ordinal))
                    {
                        entries++;
                        if (entries > CheckpointNativeMaterializationCodec.MaximumMaterializedSlots)
                            return false;
                    }
                }
                if (!replacing && entries >= CheckpointNativeMaterializationCodec.MaximumMaterializedSlots)
                {
                    failure = CheckpointNativeMaterializationFailure.InvalidIndex;
                    return false;
                }
                failure = CheckpointNativeMaterializationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointNativeMaterializationFailure.StorageFailure;
                return false;
            }
        }

        private static bool RecordMatchesSelection(
            CheckpointNativeMaterializationRecord record,
            ActiveCampaignSelectionMutationLease lease, string folderPath,
            Guid folderIdentity, string basename)
        {
            return record != null && lease != null &&
                SameFolder(record, folderPath, folderIdentity) &&
                record.Basename == basename && record.CampaignId == lease.CampaignId &&
                record.StoreId == lease.StoreId &&
                record.SelectionGeneration == lease.SelectionGeneration &&
                record.AnchorKind == lease.AnchorKind &&
                record.AnchorReference.Equals(lease.SelectionAnchor) &&
                record.SourceReference.Equals(lease.CurrentHead);
        }

        private static bool SameFolder(CheckpointNativeMaterializationRecord record,
            string folderPath, Guid identity)
            => record != null && record.FolderIdentity == identity &&
               string.Equals(record.FolderPath, folderPath,
                   Path.DirectorySeparatorChar == '\\'
                       ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool AnyOutputPathExists(string folderPath, string basename)
        {
            return PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Data)) ||
                   PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Info)) ||
                   PathEntryExists(OutputPath(folderPath, basename, NativeFileKind.Positions));
        }

        private static bool HasTransactionArtifacts(ICheckpointPublicationFiles files,
            string managedDirectory, Guid? transactionId, bool allowExpected)
            => HasTransactionArtifacts(files, managedDirectory,
                allowExpected ? transactionId : null);

        private static string ManagedPath(string folderPath)
            => Path.Combine(folderPath, CheckpointNativeMaterializationCodec.ManagedDirectoryName);

        private static string EntryPath(string managedDirectory, string basename)
            => Path.Combine(managedDirectory, basename + ".entry");

        private static string StagePath(string managedDirectory, Guid tx, string role)
            => Path.Combine(managedDirectory, ".tx-" + tx.ToString("N") + "-" + role + ".stage");

        private static string WriteTemporaryPath(string managedDirectory, Guid tx, string role)
            => Path.Combine(managedDirectory, ".write-" + tx.ToString("N") + "-" + role);

        private static string OutputPath(string folderPath, string basename, NativeFileKind kind)
        {
            string suffix = kind == NativeFileKind.Data ? ".dat" :
                kind == NativeFileKind.Info ? ".info" : ".coop_positions.json";
            return Path.Combine(folderPath, basename + suffix);
        }

        private static string BasenameFor(CheckpointNativeMaterializationKind kind,
            Guid campaignId)
        {
            CheckpointNativeMaterializationCodec.TryCreateBasename(kind, campaignId,
                out string basename);
            return basename;
        }

        private static void GetFileDescriptor(CheckpointNativeMaterializationRecord record,
            NativeFileKind kind, out ulong length, out byte[] digest)
        {
            if (kind == NativeFileKind.Data)
            {
                length = record.DataLength;
                digest = record.GetDataDigest();
            }
            else if (kind == NativeFileKind.Info)
            {
                length = record.InfoLength;
                digest = record.GetInfoDigest();
            }
            else
            {
                length = record.PositionsLength;
                digest = record.GetPositionsDigest();
            }
        }

        private static byte[] HashBytes(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static bool DigestIs(byte[] bytes, byte[] expected)
            => bytes != null && expected != null &&
               CheckpointNativeMaterializationCodec.BytesEqual(HashBytes(bytes), expected);

        private enum NativeFileKind { Data, Info, Positions }
    }
}
