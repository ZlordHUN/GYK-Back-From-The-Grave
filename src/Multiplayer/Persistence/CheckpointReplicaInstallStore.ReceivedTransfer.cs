using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal static partial class CheckpointReplicaInstallStore
    {
        internal sealed partial class InstallIdentitySupport
        {
            internal static bool TryCreateReceived(
                ReceivedCheckpointIdentitySupport support,
                CheckpointTransferReservation reservation,
                out InstallIdentitySupport result)
            {
                result = null;
                if (support == null || reservation == null ||
                    !ReferenceEquals(reservation.Attempt.Support, support) ||
                    !reservation.IsAttemptCurrent ||
                    !CheckpointCampaignIdentitySupportCodec.TryDecode(
                        support.GetEncodedSupport(),
                        out CampaignRevisionReference reference,
                        out Guid[] ids, out _) ||
                    !reference.Equals(support.Reference)) return false;
                try
                {
                    byte[] encoded = support.GetEncodedSupport();
                    byte[] ownedDigest = support.GetSupportDigest();
                    if (!CheckpointCampaignIdentitySupportCodec.TryEncode(reference,
                            ids, out byte[] canonical) || !BytesEqual(encoded, canonical) ||
                        ownedDigest == null || ownedDigest.Length != 32 ||
                        !BytesEqual(ownedDigest,
                            CheckpointCampaignIdentitySupportCodec.HashBytes(encoded)))
                        return false;
                    result = new InstallIdentitySupport(reference, encoded,
                        ownedDigest, ids,
                        InstallIdentitySupportKind.AuthenticatedReceivedOffer,
                        reservation);
                    return true;
                }
                catch (Exception)
                {
                    result = null;
                    return false;
                }
            }
        }

        internal static bool TryInstallReceivedPassiveReplica(string root,
            CheckpointTransferReservation reservation,
            ReceivedCheckpointIdentitySupport support,
            CheckpointStagedCandidate incoming,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.InvalidCandidate;
            if (reservation == null || support == null || incoming == null || files == null ||
                !ReferenceEquals(reservation.Attempt.Support, support) ||
                !ReferenceEquals(reservation.Files, files) ||
                reservation.Preparation != CheckpointTransferPreparation.Receive ||
                reservation.Spool == null || !reservation.IsAttemptCurrent ||
                !reservation.Reference.Equals(support.Reference) ||
                reservation.ContainerLength != support.ContainerLength ||
                incoming.StageId != reservation.ReservationId ||
                incoming.Reference == null || !incoming.Reference.Equals(support.Reference) ||
                !incoming.HasExactContainerLength(support.ContainerLength) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    support.NativeSaveFolder, out string expectedRoot) ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string managedRoot) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    managedRoot, support.NativeSaveFolder) ||
                !SamePath(expectedRoot, managedRoot) ||
                !SamePath(reservation.ManagedRoot, managedRoot))
            {
                failure = CheckpointReplicaInstallFailure.Conflict;
                return false;
            }

            if (!ReceivedCheckpointIdentitySupport.TryComputeContainerDigest(incoming,
                    out byte[] containerDigest) ||
                !BytesEqual(containerDigest, support.GetContainerDigest()) ||
                !CheckpointTransitionWitnessCodec.TryDecode(support.GetEncodedWitness(),
                    out CheckpointTransitionWitness witness, out _) ||
                witness == null || !witness.ChildReference.Equals(support.Reference) ||
                !witness.MatchesChild(incoming.Manifest) ||
                !InstallIdentitySupport.TryCreateReceived(support, reservation,
                    out InstallIdentitySupport identitySupport))
            {
                failure = CheckpointReplicaInstallFailure.ContentMismatch;
                return false;
            }

            return TryInstallPassiveReplicaCore(managedRoot, reservation.StoreId,
                incoming, witness, null, identitySupport,
                (ICheckpointReplicaInstallJournalFence)reservation, files,
                out receipt, out failure);
        }

        /// <summary>
        /// Recovers only the exact received mapping while the caller owns the catalog
        /// lease. The campaign-only legacy recovery path is intentionally not used.
        /// </summary>
        internal static bool TryRecoverOrReopenReceivedUnderCatalogLease(
            string managedRoot, CheckpointPublicationLease heldCatalogLease,
            CheckpointTransferAttempt attempt, CheckpointTransferMapping mapping,
            ICheckpointPublicationFiles files,
            out CheckpointTransferReservation reservation,
            out CheckpointReplicaInstallFailure failure)
        {
            reservation = null;
            failure = CheckpointReplicaInstallFailure.Ambiguous;
            if (string.IsNullOrEmpty(managedRoot) || heldCatalogLease == null ||
                attempt == null || mapping == null || files == null ||
                !heldCatalogLease.IsHeldFor(managedRoot) || !attempt.IsAttemptCurrent ||
                !mapping.Matches(attempt.Support) || mapping.StageId == Guid.Empty ||
                !TryResolveAdmissionCatalogRoot(managedRoot, attempt.Support, files))
                return false;

            CampaignRevisionReference reference = mapping.Reference;
            Guid storeId = mapping.StoreId;
            if (reference == null || reference.CampaignId == Guid.Empty || storeId == Guid.Empty ||
                ActiveCampaignSelectionStore.HasActiveSelectionJournal(managedRoot,
                    reference.CampaignId, files) ||
                !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                    managedRoot, reference.CampaignId, files) ||
                !TryCheckStoreBudget(managedRoot, storeId, reference.CampaignId,
                    files, out failure)) return false;

            if (!TryResolveStoreRoot(managedRoot, storeId, files, false,
                    out string storeRoot) ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease storeLease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }

            using (storeLease)
            {
                CheckpointTransferReservation activatedRecovery = null;
                bool recoveryHandedOff = false;
                try
                {
                if (!TryReadMappingsForExactRecovery(managedRoot, mapping,
                        attempt, heldCatalogLease, storeLease, files,
                        out CheckpointTransferMapping current,
                        out long recoveryGrowth, out failure)) return false;

                string activePath = JournalPath(storeRoot);
                string retiredPath = RetiredJournalPath(storeRoot);
                bool activePresent = files.FileExists(activePath) ||
                    files.DirectoryExists(activePath);
                if (activePresent)
                {
                    if (files.DirectoryExists(activePath) ||
                        !TryReadExactReceivedJournal(activePath, current, attempt.Support,
                            files,
                            out CheckpointReplicaInstallJournal journal) ||
                        journal.StageId != current.StageId ||
                        !TryCheckRecoveryQuota(managedRoot, current, files,
                            heldCatalogLease, storeLease, recoveryGrowth) ||
                        !TryVerifyRecoveryContainer(storeRoot, journal, current,
                            attempt.Support, files))
                    {
                        failure = CheckpointReplicaInstallFailure.Ambiguous;
                        return false;
                    }

                    var recovered = new CheckpointTransferReservation(attempt,
                        current, managedRoot, files)
                    {
                        Preparation = CheckpointTransferPreparation.RecoveredExactInstall
                    };
                    if (!CheckpointTransferReservationStore
                            .TryActivateRecoveredReservation(recovered))
                    {
                        failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                    activatedRecovery = recovered;
                    if (!attempt.TryBeginJournal())
                    {
                        failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }

                    if (current.State == CheckpointTransferMappingState.JournalIntent &&
                        !((ICheckpointReplicaInstallJournalFence)recovered)
                            .TryMarkJournaled(heldCatalogLease, storeLease, journal.StageId))
                    {
                        failure = CheckpointReplicaInstallFailure.StorageFailure;
                        return false;
                    }
                    if (!TryCompleteJournalUnderLease(storeId, storeRoot, journal,
                            files, out CheckpointReplicaInstallReceipt installed,
                            out failure) ||
                        !ReceiptMatchesReceivedSupport(installed, current, attempt.Support) ||
                        !((ICheckpointReplicaInstallJournalFence)recovered)
                            .TryMarkInstalled(heldCatalogLease, storeLease, installed))
                    {
                        if (failure == CheckpointReplicaInstallFailure.None)
                            failure = CheckpointReplicaInstallFailure.StorageFailure;
                        return false;
                    }
                    recovered.Preparation = CheckpointTransferPreparation.RecoveredExactInstall;
                    recovered.SetCompletedReceipt(installed);
                    reservation = recovered;
                    recoveryHandedOff = true;
                    failure = CheckpointReplicaInstallFailure.None;
                    return true;
                }

                if (files.DirectoryExists(retiredPath) ||
                    !TryReadExactReceivedJournal(retiredPath, current, attempt.Support,
                        files,
                        out CheckpointReplicaInstallJournal retired) ||
                    retired.StageId != current.StageId ||
                    !TryReestablishRetiredDispositionUnderLease(storeId, storeRoot,
                        reference.CampaignId, files) ||
                    !TryCheckRecoveryQuota(managedRoot, current, files,
                        heldCatalogLease, storeLease,
                        TryCalculateReceiptGrowth(current.ContainerLength,
                            out long receiptGrowth) ? receiptGrowth : -1) ||
                    !TryReadHeadExact(storeRoot, reference, files))
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                if (!TryReopenReceiptReadOnlyUnderLease(storeId, storeRoot, reference,
                        files, out CheckpointReplicaInstallReceipt reopened,
                        out failure) ||
                    !ReceiptMatchesReceivedSupport(reopened, current, attempt.Support))
                {
                    if (failure == CheckpointReplicaInstallFailure.None)
                        failure = CheckpointReplicaInstallFailure.ContentMismatch;
                    return false;
                }

                var exact = new CheckpointTransferReservation(attempt,
                    current, managedRoot, files)
                {
                    Preparation = CheckpointTransferPreparation.ExactInstalled
                };
                if (!CheckpointTransferReservationStore.TryActivateRecoveredReservation(exact))
                {
                    failure = CheckpointReplicaInstallFailure.Conflict;
                    return false;
                }
                activatedRecovery = exact;
                if (current.State != CheckpointTransferMappingState.Installed)
                {
                    if (!attempt.TryBeginJournal() ||
                        !((ICheckpointReplicaInstallJournalFence)exact)
                            .TryMarkInstalled(heldCatalogLease, storeLease, reopened))
                    {
                        failure = CheckpointReplicaInstallFailure.StorageFailure;
                        return false;
                    }
                }
                else if (current.OutstandingGrowthBytes != 0)
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                exact.SetCompletedReceipt(reopened);
                reservation = exact;
                recoveryHandedOff = true;
                failure = CheckpointReplicaInstallFailure.None;
                return true;
                }
                finally
                {
                    if (!recoveryHandedOff && activatedRecovery != null)
                    {
                        // Recovery owns an activated in-memory slot until its disk
                        // work either hands the reservation to the caller or has
                        // stopped. A failed/uncertain recovery keeps all durable
                        // evidence, but cannot strand that exact worker slot.
                        activatedRecovery.Attempt.TryCancel();
                        activatedRecovery.TrySettleAfterWorker();
                    }
                }
            }
        }

        private static bool TryResolveAdmissionCatalogRoot(string managedRoot,
            ReceivedCheckpointIdentitySupport support,
            ICheckpointPublicationFiles files)
        {
            return support != null && files != null &&
                CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    support.NativeSaveFolder, out string expectedRoot) &&
                CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    managedRoot, out string resolvedRoot) &&
                CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    resolvedRoot, support.NativeSaveFolder) &&
                SamePath(expectedRoot, resolvedRoot) && SamePath(managedRoot, resolvedRoot);
        }

        private static bool TryReadMappingsForExactRecovery(string managedRoot,
            CheckpointTransferMapping mapping, CheckpointTransferAttempt attempt,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease,
            ICheckpointPublicationFiles files,
            out CheckpointTransferMapping current, out long recoveryGrowth,
            out CheckpointReplicaInstallFailure failure)
        {
            current = null;
            recoveryGrowth = 0;
            failure = CheckpointReplicaInstallFailure.Ambiguous;
            string storeRoot = mapping == null ? null :
                StoreRootPath(managedRoot, mapping.StoreId);
            if (heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                !TryScanTransferCatalog(managedRoot, heldCatalogLease,
                    heldStoreLease, mapping.StoreId, out _, out int entryCount) ||
                !TryReadTransferMappings(managedRoot, files,
                    out System.Collections.Generic.List<CheckpointTransferMapping> mappings) ||
                !TryFindTransferMapping(mappings, mapping.ReservationId,
                    out current) || !SameMappingForRecovery(current, mapping) ||
                !current.Matches(attempt.Support) ||
                !TrySumTransferGrowth(mappings, out long outstanding) ||
                outstanding < current.OutstandingGrowthBytes ||
                !TryCheckTransferEntryBudget(entryCount)) return false;

            bool activeJournalExists = EntryExistsForRecovery(files,
                JournalPath(StoreRootPath(managedRoot, current.StoreId)));
            if (activeJournalExists)
            {
                if (!CheckpointTransferReservationStore.TryCalculateRecoveryGrowth(
                        current.ContainerLength,
                        out recoveryGrowth) ||
                    current.State != CheckpointTransferMappingState.JournalIntent &&
                    current.State != CheckpointTransferMappingState.Journaled &&
                    current.State != CheckpointTransferMappingState.Uncertain ||
                    current.OutstandingGrowthBytes != recoveryGrowth) return false;
            }
            else
            {
                if (!TryCalculateReceiptGrowth(current.ContainerLength,
                        out recoveryGrowth)) return false;
                if (current.State == CheckpointTransferMappingState.Installed)
                {
                    if (current.OutstandingGrowthBytes != 0) return false;
                }
                else if (current.State != CheckpointTransferMappingState.JournalIntent &&
                    current.State != CheckpointTransferMappingState.Journaled &&
                    current.State != CheckpointTransferMappingState.Uncertain) return false;
            }

            failure = CheckpointReplicaInstallFailure.None;
            return true;
        }

        private static bool TryCheckRecoveryQuota(string managedRoot,
            CheckpointTransferMapping current, ICheckpointPublicationFiles files,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, long requestedGrowth)
        {
            if (requestedGrowth < 0) return false;
            string storeRoot = StoreRootPath(managedRoot, current.StoreId);
            if (heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot)) return false;
            if (!TryScanTransferCatalog(managedRoot, heldCatalogLease,
                    heldStoreLease, current.StoreId, out long existingBytes,
                    out int entryCount)) return false;
            if (!TryReadTransferMappings(managedRoot, files,
                    out System.Collections.Generic.List<CheckpointTransferMapping> mappings) ||
                !TryFindTransferMapping(mappings, current.ReservationId,
                    out CheckpointTransferMapping reopened) ||
                !SameMappingForRecovery(current, reopened) ||
                !TrySumTransferGrowth(mappings, out long totalGrowth) ||
                totalGrowth < current.OutstandingGrowthBytes ||
                !CheckpointTransferReservationStore.TryCheckQuota(existingBytes,
                    totalGrowth - current.OutstandingGrowthBytes, requestedGrowth) ||
                !TryCheckTransferEntryBudget(entryCount)) return false;
            return true;
        }

        private static bool TryReadExactReceivedJournal(string path,
            CheckpointTransferMapping mapping,
            ReceivedCheckpointIdentitySupport support,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallJournal journal)
        {
            journal = null;
            if (mapping == null || support == null || files == null ||
                !TryReadBounded(files, path,
                    CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                    out byte[] bytes)) return false;
            return TryReadExactReceivedJournalPayload(bytes, mapping, support,
                out journal);
        }

        private static bool TryReadExactReceivedJournalPayload(byte[] bytes,
            CheckpointTransferMapping mapping,
            ReceivedCheckpointIdentitySupport support,
            out CheckpointReplicaInstallJournal journal)
        {
            journal = null;
            if (bytes == null || mapping == null || support == null ||
                !CheckpointReplicaInstallJournalCodec.TryDecode(bytes,
                    out CheckpointReplicaInstallJournal decoded, out _) ||
                decoded.StoreId != mapping.StoreId || decoded.OperationId == Guid.Empty ||
                decoded.StageId != mapping.StageId || decoded.Reference == null ||
                !decoded.Reference.Equals(mapping.Reference) ||
                decoded.ExpectedPriorHead != null ||
                decoded.GetCatchUpEvidenceBytes() != null ||
                !BytesEqual(decoded.GetWitnessBytes(), support.GetEncodedWitness()) ||
                !BytesEqual(decoded.GetIdentitySupportBytes(), support.GetEncodedSupport()) ||
                !BytesEqual(CheckpointCampaignIdentitySupportCodec.HashBytes(
                    decoded.GetIdentitySupportBytes()), support.GetSupportDigest()) ||
                !CheckpointReplicaInstallJournalCodec.TryEncode(decoded,
                    out byte[] canonical) || !BytesEqual(bytes, canonical)) return false;
            journal = decoded;
            return true;
        }

        private static bool TryVerifyRecoveryContainer(string storeRoot,
            CheckpointReplicaInstallJournal journal,
            CheckpointTransferMapping mapping,
            ReceivedCheckpointIdentitySupport support,
            ICheckpointPublicationFiles files)
        {
            string committed = CheckpointPublicationStore.CommittedPath(storeRoot,
                mapping.Reference);
            string staged = CheckpointStagingStore.StagePath(storeRoot, mapping.StageId);
            if (files.DirectoryExists(committed) || files.DirectoryExists(staged) ||
                files.FileExists(committed) && files.FileExists(staged)) return false;
            CheckpointStagedCandidate candidate = null;
            try
            {
                bool opened = files.FileExists(committed)
                    ? TryOpenVerifiedContainer(files, committed, mapping.Reference,
                        out candidate)
                    : CheckpointStagingStore.TryRecover(storeRoot, mapping.StageId,
                        mapping.Reference, new StagingFiles(files), out candidate, out _);
                if (!opened || candidate == null ||
                    !candidate.Reference.Equals(mapping.Reference) ||
                    !candidate.HasExactContainerLength(mapping.ContainerLength) ||
                    !ReceivedCheckpointIdentitySupport.TryComputeContainerDigest(
                        candidate, out byte[] digest) ||
                    !BytesEqual(digest, support.GetContainerDigest()) ||
                    !CheckpointTransitionWitnessCodec.TryDecode(
                        support.GetEncodedWitness(),
                        out CheckpointTransitionWitness witness, out _) ||
                    witness == null || !witness.ChildReference.Equals(mapping.Reference) ||
                    !witness.MatchesChild(candidate.Manifest)) return false;
                return true;
            }
            catch (Exception) { return false; }
            finally { DisposeCandidate(candidate); }
        }

        private static bool ReceiptMatchesReceivedSupport(
            CheckpointReplicaInstallReceipt receipt,
            CheckpointTransferMapping mapping,
            ReceivedCheckpointIdentitySupport support)
        {
            return receipt != null && receipt.Record != null &&
                receipt.StoreId == mapping.StoreId &&
                receipt.Reference.Equals(mapping.Reference) &&
                receipt.Record.ContainerLength == mapping.ContainerLength &&
                BytesEqual(receipt.Record.GetContainerDigest(),
                    support.GetContainerDigest()) &&
                BytesEqual(receipt.Record.GetWitnessDigest(),
                    support.GetWitnessDigest()) &&
                BytesEqual(receipt.Record.GetIdentitySupportDigest(),
                    support.GetSupportDigest());
        }

        private static bool TryReadHeadExact(string storeRoot,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files)
        {
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, reference.CampaignId),
                files, out bool present);
            return present && head != null && head.Equals(reference);
        }

        private static bool TryCalculateReceiptGrowth(long length, out long growth)
            => CheckpointTransferReservationStore.TryCalculateReceiptReopenGrowth(
                length, out growth);

        private static bool TryScanTransferCatalog(string root,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid storeId,
            out long byteCount, out int entryCount)
            => CheckpointTransferReservationStore.TryScanCatalogForInstall(root,
                heldCatalogLease, heldStoreLease, storeId,
                out byteCount, out entryCount);

        private static bool TryReadTransferMappings(string root,
            ICheckpointPublicationFiles files,
            out System.Collections.Generic.List<CheckpointTransferMapping> mappings)
            => CheckpointTransferReservationStore.TryReadMappingsForInstall(root,
                files, out mappings);

        private static bool TryFindTransferMapping(
            System.Collections.Generic.List<CheckpointTransferMapping> mappings,
            Guid reservationId, out CheckpointTransferMapping mapping)
            => CheckpointTransferReservationStore.TryFindReservationForInstall(
                mappings, reservationId, out mapping);

        private static bool TrySumTransferGrowth(
            System.Collections.Generic.List<CheckpointTransferMapping> mappings,
            out long growth)
            => CheckpointTransferReservationStore.TrySumOutstandingGrowthForInstall(
                mappings, out growth);

        private static bool TryCheckTransferEntryBudget(int entryCount)
            => CheckpointTransferReservationStore.TryCheckEntryBudget(entryCount);

        private static bool SameMappingForRecovery(CheckpointTransferMapping left,
            CheckpointTransferMapping right)
            => CheckpointTransferReservationStore.SameMappingForInstall(left, right);

        private static bool EntryExistsForRecovery(ICheckpointPublicationFiles files,
            string path) => files.FileExists(path) || files.DirectoryExists(path);

        private static bool SamePath(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }
}
