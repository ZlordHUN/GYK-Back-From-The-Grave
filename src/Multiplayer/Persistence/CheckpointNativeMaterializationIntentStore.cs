using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The durable native-materialization obligation log. Entries are immutable,
    /// per-operation files under a selected store, capped at 256. Startup opens
    /// only entries that match its resolved platform save folder and exact store.
    /// </summary>
    internal static class CheckpointNativeMaterializationIntentStore
    {
        private const string Suffix = ".intent";
        private const string StageSuffix = ".stage";

        internal static string DirectoryPath(string storeRoot)
            => CheckpointNativeMaterializationIntentCodec.DirectoryPath(storeRoot);

        internal static string IntentPath(string storeRoot, Guid operationId)
            => Path.Combine(DirectoryPath(storeRoot), operationId.ToString("N") + Suffix);

        internal static bool TryCreate(Guid operationId, Guid storeId,
            string catalogRoot, string storeRoot, string nativeFolder,
            CheckpointNativeMaterializationKind kind,
            CampaignRevisionReference parentHead, CampaignRevisionReference targetHead,
            ActiveCampaignSelectionRecord expectedSelection,
            out CheckpointNativeMaterializationIntent intent)
        {
            intent = null;
            byte[] selectionBytes = null;
            if (kind == CheckpointNativeMaterializationKind.Continue)
            {
                if (expectedSelection == null ||
                    !ActiveCampaignSelectionCodec.TryEncode(expectedSelection,
                        out selectionBytes)) return false;
            }
            else if (kind != CheckpointNativeMaterializationKind.Fork ||
                     expectedSelection != null) return false;

            if (operationId == Guid.Empty || storeId == Guid.Empty ||
                string.IsNullOrWhiteSpace(catalogRoot) ||
                string.IsNullOrWhiteSpace(storeRoot) ||
                string.IsNullOrWhiteSpace(nativeFolder) || parentHead == null ||
                targetHead == null ||
                kind == CheckpointNativeMaterializationKind.Continue &&
                    (parentHead.CampaignId != targetHead.CampaignId ||
                     expectedSelection.CampaignId != targetHead.CampaignId ||
                     expectedSelection.StoreId != storeId ||
                     expectedSelection.Generation == 0) ||
                kind == CheckpointNativeMaterializationKind.Fork &&
                    (parentHead.CampaignId == targetHead.CampaignId ||
                     targetHead.Revision != 1UL)) return false;

            try
            {
                string resolvedCatalog = Path.GetFullPath(catalogRoot);
                string resolvedStore = Path.GetFullPath(storeRoot);
                string expectedStore = CheckpointReplicaInstallStore.StoreRootPath(
                    resolvedCatalog, storeId);
                string resolvedFolder = Path.GetFullPath(nativeFolder);
                if (!SamePath(expectedStore, resolvedStore) ||
                    !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                        resolvedCatalog, resolvedFolder)) return false;
                intent = new CheckpointNativeMaterializationIntent(operationId, storeId,
                    resolvedCatalog, resolvedStore, resolvedFolder,
                    kind == CheckpointNativeMaterializationKind.Continue
                        ? CheckpointMaterializationIntentKind.Continue
                        : CheckpointMaterializationIntentKind.Fork, parentHead,
                    targetHead, selectionBytes);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryWrite(string storeRoot,
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files = null,
            CampaignRevisionReference expectedHead = null)
        {
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !ValidateIntent(intent) ||
                !SamePath(intent.StoreRoot, storeRoot) ||
                !CheckpointNativeMaterializationIntentCodec.TryEncode(intent,
                    out byte[] encoded) ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                try
                {
                    // The head is re-read under the store lease immediately
                    // before the seal. A moved head refuses without writing;
                    // otherwise a later clean refusal could leave an intent that
                    // no startup can clear while its per-campaign guard blocks
                    // every later publication.
                    if (expectedHead != null &&
                        (!CheckpointPublicationStore.TryReadHead(storeRoot,
                             intent.CampaignId, out CampaignRevisionReference currentHead,
                             out _) || currentHead == null ||
                         !currentHead.Equals(expectedHead))) return false;
                    string directory = DirectoryPath(storeRoot);
                    if (!EnsureDirectory(files, directory) ||
                        !CheckpointNativeMaterializationIntentCodec.TryListUnderLease(
                            storeRoot, files,
                            out CheckpointNativeMaterializationIntent[] existing)) return false;
                    string path = IntentPath(storeRoot, intent.OperationId);
                    if (files.FileExists(path))
                        return CheckpointNativeMaterializationIntentCodec.TryReadExact(
                                files, path, out byte[] oldBytes) &&
                            CheckpointNativeMaterializationCodec.BytesEqual(encoded, oldBytes);
                    if (existing.Length >= CheckpointNativeMaterializationIntentCodec.MaximumIntents) return false;
                    foreach (CheckpointNativeMaterializationIntent item in existing)
                        if (item.TargetHead.CampaignId == intent.TargetHead.CampaignId)
                            return false;

                    string stage = Path.Combine(directory,
                        "." + intent.OperationId.ToString("N") + StageSuffix);
                    if (files.FileExists(stage) || files.DirectoryExists(stage)) return false;
                    using (Stream output = files.CreateNew(stage))
                    {
                        if (output == null || !output.CanWrite) return false;
                        output.Write(encoded, 0, encoded.Length);
                        files.FlushToDisk(output);
                    }
                    files.Move(stage, path);
                    return CheckpointNativeMaterializationIntentCodec.TryReadExact(
                            files, path, out byte[] installed) &&
                        CheckpointNativeMaterializationCodec.BytesEqual(encoded, installed);
                }
                catch (Exception) { return false; }
            }
        }

        internal static bool TryRead(string storeRoot, Guid operationId,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationIntent intent)
        {
            intent = null;
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (operationId == Guid.Empty || files == null ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                string path = IntentPath(storeRoot, operationId);
                if (!CheckpointNativeMaterializationIntentCodec.TryReadExact(files, path,
                        out byte[] bytes) ||
                    !CheckpointNativeMaterializationIntentCodec.TryDecode(bytes,
                        out CheckpointNativeMaterializationIntent decoded) ||
                    decoded.OperationId != operationId || !SamePath(decoded.StoreRoot, storeRoot))
                    return false;
                intent = decoded;
                return true;
            }
        }

        internal static bool TryList(string storeRoot, ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationIntent[] intents)
        {
            intents = null;
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                string directory = DirectoryPath(storeRoot);
                if (!files.DirectoryExists(directory))
                {
                    if (files.FileExists(directory)) return false;
                    intents = new CheckpointNativeMaterializationIntent[0];
                    return true;
                }
                if (!CheckpointNativeMaterializationIntentCodec.TryListUnderLease(
                        storeRoot, files,
                        out CheckpointNativeMaterializationIntent[] values))
                    return false;
                intents = values;
                return true;
            }
        }

        /// <summary>The caller already holds the selected store's publication lease.</summary>
        internal static bool TryListUnderLease(string storeRoot,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationIntent[] intents)
        {
            intents = null;
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null) return false;
            string directory = DirectoryPath(storeRoot);
            if (!files.DirectoryExists(directory))
            {
                if (files.FileExists(directory)) return false;
                intents = new CheckpointNativeMaterializationIntent[0];
                return true;
            }
            if (!CheckpointNativeMaterializationIntentCodec.TryListUnderLease(
                    storeRoot, files,
                    out CheckpointNativeMaterializationIntent[] values)) return false;
            intents = values;
            return true;
        }

        internal static bool TryDeleteExact(string storeRoot,
            CheckpointNativeMaterializationIntent expected,
            ICheckpointPublicationFiles files = null)
        {
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !ValidateIntent(expected) ||
                !SamePath(expected.StoreRoot, storeRoot) ||
                !CheckpointNativeMaterializationIntentCodec.TryEncode(expected,
                    out byte[] expectedBytes) ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                string path = IntentPath(storeRoot, expected.OperationId);
                if (!CheckpointNativeMaterializationIntentCodec.TryReadExact(files,
                        path, out byte[] current) ||
                    !CheckpointNativeMaterializationCodec.BytesEqual(current, expectedBytes))
                    return false;
                try { files.Delete(path); }
                catch (Exception) { return false; }
                return !files.FileExists(path) && !files.DirectoryExists(path);
            }
        }

        /// <summary>
        /// Deletes exactly the supplied uncommitted intent while one publication
        /// lease covers both the uncommitted probe and the delete. The expected
        /// bytes are rechecked under that lease, so a replacement intent is never
        /// deleted and the probe result cannot change between check and delete.
        /// </summary>
        internal static bool TryDeleteIfUncommitted(string storeRoot,
            CheckpointNativeMaterializationIntent expected,
            ICheckpointPublicationFiles files = null)
        {
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !ValidateIntent(expected) ||
                !SamePath(expected.StoreRoot, storeRoot) ||
                !CheckpointNativeMaterializationIntentCodec.TryEncode(expected,
                    out byte[] expectedBytes) ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                string path = IntentPath(storeRoot, expected.OperationId);
                if (!CheckpointNativeMaterializationIntentCodec.TryReadExact(files,
                        path, out byte[] current) ||
                    !CheckpointNativeMaterializationCodec.BytesEqual(current, expectedBytes) ||
                    !IsUncommitted(expected, files)) return false;
                try { files.Delete(path); }
                catch (Exception) { return false; }
                return !files.FileExists(path) && !files.DirectoryExists(path);
            }
        }

        /// <summary>
        /// Completes one startup obligation only after publication recovery has
        /// resolved the exact target head, the expected source lineage and the
        /// expected selection. A fork may select only its own new campaign.
        /// </summary>
        internal static bool TryRecover(CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files, out string refusal)
        {
            refusal = "the committed head named by the native-slot intent could not be verified";
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !ValidateIntent(intent) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    intent.CatalogRoot, intent.NativeFolder) ||
                !SamePath(intent.StoreRoot, CheckpointReplicaInstallStore.StoreRootPath(
                    intent.CatalogRoot, intent.StoreId))) return false;

            // A fork can crash after committing its head and while publishing the
            // new campaign selection. That bounded selection journal fences normal
            // publication recovery, so first verify and replay only an actually
            // present journal for this exact committed fork. When selection has not
            // started, publication recovery must be allowed to finish first.
            if (!TryRecoverForkSelectionJournalBeforePublication(intent, files) ||
                !TryRecoverContinueSelectionJournalBeforePublication(intent, files)) return false;

            if (!CheckpointPublicationStore.TryRecover(intent.StoreRoot,
                    intent.TargetHead.CampaignId, out _, out _, out _)) return false;
            if (!CheckpointPublicationStore.TryReadHead(intent.StoreRoot,
                    intent.TargetHead.CampaignId, out CampaignRevisionReference head, out _) ||
                head == null || !head.Equals(intent.TargetHead))
            {
                refusal = "the campaign head changed after the native-slot intent was saved";
                return false;
            }
            if (!TryVerifyLineageAndForkParent(intent, files)) return false;

            if (intent.Kind == CheckpointMaterializationIntentKind.Continue)
            {
                if (!TryExpectedSelection(intent, files, allowMissingForkSelection: false,
                        out ActiveCampaignSelectionRecord selection) || selection == null ||
                    !CheckpointNativeMaterializationStore.TryRecoverPending(
                        intent.CatalogRoot, intent.NativeFolder, files, out _) ||
                    !CheckpointNativeMaterializationStore.TryMaterialize(
                        intent.CatalogRoot, intent.NativeFolder, intent.CampaignId,
                        selection.Generation, intent.StoreId, intent.TargetHead,
                        CheckpointNativeMaterializationKind.Continue, files,
                        out _, out _)) return false;
            }
            else
            {
                // The installer first replays or compares the exact selection journal,
                // then recovers the native pending journal under that selected fork and
                // idempotently materializes its own committed local anchor. A missing
                // selection is expected after a crash between fork commit and select.
                var installer = new CampaignForkLocalInstaller(intent.CatalogRoot,
                    intent.StoreId, intent.NativeFolder, files);
                if (!installer.TryInstall(intent.TargetHead, out _, out _)) return false;
            }

            if (!TryOpenExactReceipt(intent, files, out _)) return false;
            if (!TryDeleteExact(intent.StoreRoot, intent, files))
            {
                refusal = "the native slot is current but its recovery intent could not be cleared";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        internal static bool TryRecoverForkSelectionJournalBeforePublication(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files)
        {
            if (intent.Kind != CheckpointMaterializationIntentKind.Fork) return true;
            string selectionJournalPath = ActiveCampaignSelectionStore.JournalPath(
                intent.CatalogRoot, intent.TargetHead.CampaignId);
            if (files.DirectoryExists(selectionJournalPath)) return false;
            if (!files.FileExists(selectionJournalPath)) return true;

            if (!CheckpointPublicationLease.TryAcquire(intent.StoreRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                string headPath = CheckpointPublicationStore.HeadPath(intent.StoreRoot,
                    intent.TargetHead.CampaignId);
                CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool present);
                if (!present || head == null || !head.Equals(intent.TargetHead) ||
                    !CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                        intent.StoreRoot, intent.TargetHead, files,
                        out CheckpointStagedCandidate target)) return false;
                using (target)
                {
                    CampaignLineage lineage = target.Manifest?.Lineage;
                    if (lineage == null || lineage.Kind != CampaignLineageKind.Fork ||
                        lineage.CampaignId != intent.TargetHead.CampaignId ||
                        lineage.Revision != intent.TargetHead.Revision ||
                        lineage.Parent == null ||
                        !lineage.Parent.Equals(intent.ParentHead)) return false;
                }
                if (!CheckpointLocalCommitAnchorStore.TryReopenUnderLease(
                        intent.StoreId, intent.StoreRoot, intent.TargetHead, files,
                        out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor) ||
                    anchor == null || anchor.StoreId != intent.StoreId ||
                    !anchor.Reference.Equals(intent.TargetHead)) return false;
            }

            if (!CheckpointPublicationStore.TryVerifyHistoricalForkParent(
                    intent.StoreRoot, intent.ParentHead, files) ||
                !ActiveCampaignSelectionStore.TryRecoverSelection(intent.CatalogRoot,
                    intent.TargetHead.CampaignId, files,
                    out ActiveCampaignSelectionRecoveryOutcome outcome,
                    out ActiveCampaignSelectionFailure failure) ||
                failure != ActiveCampaignSelectionFailure.None ||
                outcome == ActiveCampaignSelectionRecoveryOutcome.Ambiguous) return false;

            if (outcome == ActiveCampaignSelectionRecoveryOutcome.Selected)
                return ActiveCampaignSelectionStore.TryReadSelection(intent.CatalogRoot,
                        intent.TargetHead.CampaignId, files,
                        out ActiveCampaignSelectionRecord selected, out failure) &&
                    failure == ActiveCampaignSelectionFailure.None && selected != null &&
                    selected.StoreId == intent.StoreId && selected.Generation == 1UL &&
                    selected.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit &&
                    selected.AnchorReference.Equals(intent.TargetHead);
            return true;
        }

        internal static bool TryOpenExactReceipt(CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationReadReceipt receipt)
        {
            receipt = null;
            if (files == null || !ValidateIntent(intent) ||
                !CheckpointPublicationStore.TryReadHead(intent.StoreRoot, intent.CampaignId,
                    out CampaignRevisionReference head, out _) || head == null ||
                !head.Equals(intent.TargetHead) ||
                !TryVerifyLineageAndForkParent(intent, files) ||
                !TryExpectedSelection(intent, files, allowMissingForkSelection: false,
                    out ActiveCampaignSelectionRecord selection) || selection == null ||
                !CheckpointNativeMaterializationStore.TryReopenReceipt(intent.CatalogRoot,
                    intent.NativeFolder, intent.Basename, files,
                    out CheckpointNativeMaterializationReadReceipt reopened, out _) ||
                reopened == null || !reopened.SourceReference.Equals(intent.TargetHead) ||
                reopened.StoreId != intent.StoreId || reopened.CampaignId != intent.CampaignId ||
                reopened.SelectionGeneration != selection.Generation ||
                reopened.Record.Kind != (intent.Kind == CheckpointMaterializationIntentKind.Continue
                    ? CheckpointNativeMaterializationKind.Continue
                    : CheckpointNativeMaterializationKind.Fork) ||
                !string.Equals(reopened.Basename, intent.Basename, StringComparison.Ordinal) ||
                !reopened.IsCurrent()) return false;
            receipt = reopened;
            return true;
        }

        /// <summary>
        /// An intent may be discarded before the head commits only when neither
        /// the exact head nor its committed container nor an unresolved publication
        /// journal exists. A changed head or any durable candidate evidence stays.
        /// </summary>
        internal static bool IsUncommitted(CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files)
        {
            files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (files == null || !ValidateIntent(intent)) return false;
            string journal = CheckpointPublicationStore.JournalPath(intent.StoreRoot,
                intent.CampaignId);
            if (files.FileExists(journal) || files.DirectoryExists(journal)) return false;
            bool hasHead = CheckpointPublicationStore.TryReadHead(intent.StoreRoot,
                intent.CampaignId, out CampaignRevisionReference head,
                out CheckpointPublicationFailure headFailure);
            if (hasHead)
            {
                if (head == null) return false;
                // For a Continue, a head that moved away from the parent no
                // longer proves the target committed: the target container's
                // absence below is conclusive. A target that did commit has its
                // container, so it stays. For a Fork the source-head identity is
                // still part of the obligation.
                if (intent.Kind == CheckpointMaterializationIntentKind.Continue &&
                    head.Equals(intent.TargetHead)) return false;
                if (intent.Kind != CheckpointMaterializationIntentKind.Continue &&
                    !head.Equals(intent.ParentHead)) return false;
            }
            else if (headFailure != CheckpointPublicationFailure.HeadMissing) return false;
            string committed = CheckpointPublicationStore.CommittedPath(intent.StoreRoot,
                intent.TargetHead);
            // The target container's absence proves there is no committed target.
            return !files.FileExists(committed) && !files.DirectoryExists(committed);
        }

        /// <summary>
        /// Recovers an interrupted H2 selection journal before publication recovery.
        /// The journal must encode the exact selection sealed by this intent, and
        /// the committed H2 and H1 local anchor are revalidated before the journal
        /// can be replayed. A foreign journal is left unchanged.
        /// </summary>
        internal static bool TryRecoverContinueSelectionJournalBeforePublication(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files)
        {
            if (intent.Kind != CheckpointMaterializationIntentKind.Continue) return true;
            string journalPath = ActiveCampaignSelectionStore.JournalPath(
                intent.CatalogRoot, intent.CampaignId);
            if (files.DirectoryExists(journalPath)) return false;
            if (!files.FileExists(journalPath)) return true;

            if (!TryDescribeExpectedH2Selection(intent, files,
                    out ActiveCampaignSelectionRecord expected, out _) ||
                !ActiveCampaignSelectionStore.TryRecoverSelectionExactJournal(
                    intent.CatalogRoot, intent.CampaignId, files, null,
                    intent.ExpectedSelectionBytes,
                    out ActiveCampaignSelectionRecoveryOutcome outcome,
                    out ActiveCampaignSelectionFailure failure) ||
                failure != ActiveCampaignSelectionFailure.None ||
                outcome == ActiveCampaignSelectionRecoveryOutcome.Ambiguous) return false;

            if (outcome != ActiveCampaignSelectionRecoveryOutcome.Selected) return true;
            return ActiveCampaignSelectionStore.TryReadSelection(intent.CatalogRoot,
                    intent.CampaignId, files,
                    out ActiveCampaignSelectionRecord selected, out failure) &&
                failure == ActiveCampaignSelectionFailure.None && selected != null &&
                selected.ExactlyEquals(expected);
        }

        /// <summary>
        /// Reopens and describes the one H2 selection the sealed intent permits.
        /// This is storage evidence only; it does not install a selection.
        /// </summary>
        private static bool TryDescribeExpectedH2Selection(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord expected,
            out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor)
        {
            expected = null;
            anchor = null;
            if (!ValidateIntent(intent) || files == null ||
                intent.Kind != CheckpointMaterializationIntentKind.Continue ||
                intent.ExpectedSelectionBytes == null ||
                intent.ParentHead == null || intent.TargetHead == null ||
                intent.ParentHead.Revision != 1UL || intent.TargetHead.Revision != 2UL ||
                !ActiveCampaignSelectionCodec.TryDecode(intent.ExpectedSelectionBytes,
                    out expected) || expected == null ||
                expected.CampaignId != intent.CampaignId ||
                expected.StoreId != intent.StoreId || expected.Generation != 1UL ||
                expected.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                expected.AnchorReference == null ||
                !expected.AnchorReference.Equals(intent.ParentHead)) return false;

            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    intent.StoreRoot, out string managedCatalogRoot, out Guid managedStoreId) ||
                managedStoreId != intent.StoreId ||
                !SamePath(managedCatalogRoot, intent.CatalogRoot) ||
                !CheckpointPublicationLease.TryAcquire(managedCatalogRoot,
                    out CheckpointPublicationLease catalogLease, out _)) return false;
            using (catalogLease)
            {
                if (!CheckpointPublicationLease.TryAcquire(intent.StoreRoot,
                        out CheckpointPublicationLease storeLease, out _)) return false;
                using (storeLease)
                {
                    CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                        CheckpointPublicationStore.HeadPath(intent.StoreRoot,
                            intent.CampaignId), files, out bool present);
                    if (!present || head == null || !head.Equals(intent.TargetHead) ||
                        !CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                            intent.StoreRoot, intent.TargetHead, files,
                            out CheckpointStagedCandidate target)) return false;
                    bool exactH2 = false;
                    try
                    {
                        CampaignLineage lineage = target.Manifest?.Lineage;
                        exactH2 = target.Reference != null &&
                            target.Reference.Equals(intent.TargetHead) &&
                            target.Manifest?.BootstrapPurpose?.Phase ==
                                CheckpointBootstrapPhase.EnrollmentComplete &&
                            lineage != null && lineage.Kind == CampaignLineageKind.Continue &&
                            lineage.CampaignId == intent.CampaignId &&
                            lineage.Revision == 2UL && lineage.Parent != null &&
                            lineage.Parent.Equals(intent.ParentHead);
                    }
                    catch (Exception) { exactH2 = false; }
                    try { target.Dispose(); }
                    catch (Exception) { exactH2 = false; }
                    if (!exactH2 ||
                        !CheckpointLocalCommitAnchorStore.TryReopenUnderLease(
                            intent.StoreId, intent.StoreRoot, intent.ParentHead, files,
                            out CheckpointLocalCommitAnchorStore.ReopenedAnchor reopenedAnchor) ||
                        reopenedAnchor == null || reopenedAnchor.StoreId != intent.StoreId ||
                        !reopenedAnchor.Reference.Equals(intent.ParentHead)) return false;

                    // Candidate and anchor reads can close callback-capable
                    // handles. Recheck that the exact H2 remains the store head
                    // before releasing the ordered catalog/store lease pair.
                    CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                        CheckpointPublicationStore.HeadPath(intent.StoreRoot,
                            intent.CampaignId), files, out bool finalPresent);
                    if (!finalPresent || finalHead == null ||
                        !finalHead.Equals(intent.TargetHead)) return false;
                    anchor = reopenedAnchor;
                }
            }
            if (anchor == null) return false;
            Guid lifecycleId = anchor.EnrollmentSeedId != Guid.Empty &&
                anchor.GetEnrollmentSeedDigest() != null
                    ? anchor.EnrollmentSeedId
                    : Guid.Empty;
            if (!ActiveCampaignSelectionCodec.TryCreate(intent.CampaignId, 1UL,
                    intent.StoreId, intent.ParentHead,
                    ActiveCampaignSelectionAnchorKind.LocalCommit, anchor.GetDigest(),
                    lifecycleId, out ActiveCampaignSelectionRecord predicted) ||
                predicted == null || !predicted.ExactlyEquals(expected)) return false;
            return true;
        }

        /// <summary>
        /// Installs the one missing H2 selection from the H1 local-genesis anchor,
        /// but only when the committed target is exactly an H2 EnrollmentComplete
        /// revision and the predicted record is byte-identical to the sealed
        /// selection. Any other Continue or foreign/incomplete target refuses.
        /// </summary>
        private static bool TryInstallExpectedH2Selection(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection)
        {
            selection = null;
            if (!TryDescribeExpectedH2Selection(intent, files,
                    out ActiveCampaignSelectionRecord expected,
                    out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor)) return false;
            if (!ActiveCampaignSelectionStore.TryCompareExchangeLocalSelection(
                    intent.CatalogRoot, intent.CampaignId, 0UL, Guid.Empty, anchor,
                    files, out selection, out _) || selection == null ||
                !selection.ExactlyEquals(expected)) return false;
            return true;
        }

        private static bool TryExpectedSelection(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files, bool allowMissingForkSelection,
            out ActiveCampaignSelectionRecord selection)
        {
            selection = null;
            bool found = ActiveCampaignSelectionStore.TryReadSelection(intent.CatalogRoot,
                intent.CampaignId, files, out ActiveCampaignSelectionRecord current,
                out ActiveCampaignSelectionFailure failure);
            if (intent.Kind == CheckpointMaterializationIntentKind.Continue)
            {
                if (!found)
                {
                    if (failure != ActiveCampaignSelectionFailure.Missing)
                        return false;
                    // H2's post-commit/pre-selection window: the exact expected
                    // record was sealed before the selection existed. Install
                    // it only from the H2 target shape and the H1 anchor.
                    return TryInstallExpectedH2Selection(intent, files, out selection);
                }
                if (current == null || intent.ExpectedSelectionBytes == null ||
                    !ActiveCampaignSelectionCodec.TryDecode(intent.ExpectedSelectionBytes,
                        out ActiveCampaignSelectionRecord expected) || expected == null ||
                    !current.ExactlyEquals(expected) || current.StoreId != intent.StoreId)
                    return false;
                selection = current;
                return true;
            }

            if (!found)
            {
                if (failure != ActiveCampaignSelectionFailure.Missing ||
                    !allowMissingForkSelection) return false;
                return true;
            }
            if (current == null || current.StoreId != intent.StoreId ||
                current.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                current.AnchorReference == null ||
                !current.AnchorReference.Equals(intent.TargetHead) ||
                current.Generation != 1UL ||
                !ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    intent.CatalogRoot, intent.CampaignId, current.Generation,
                    current.StoreId, intent.TargetHead, files,
                    out ActiveCampaignSelectionMutationLease lease, out _)) return false;
            using (lease)
            {
                if (!lease.IsCurrent()) return false;
            }
            selection = current;
            return true;
        }

        private static bool TryVerifyLineageAndForkParent(
            CheckpointNativeMaterializationIntent intent,
            ICheckpointPublicationFiles files)
        {
            if (!CheckpointPublicationStore.TryOpenCommitted(intent.StoreRoot,
                    intent.TargetHead, files,
                    out CheckpointCommittedSnapshot snapshot, out _) || snapshot == null)
                return false;
            using (snapshot)
            {
                CampaignLineage lineage = snapshot.Manifest?.Lineage;
                if (lineage == null || lineage.Parent == null ||
                    !lineage.Parent.Equals(intent.ParentHead)) return false;
            }
            if (intent.Kind == CheckpointMaterializationIntentKind.Fork)
            {
                // The source campaign may continue after the fork target commits
                // but before its local selection/native slot is installed. Bind
                // the intent to the immutable parent container and the child's
                // recorded lineage, and prove that the parent was a committed
                // source head using the exact current-head ancestry witness.
                if (!CheckpointPublicationStore.TryVerifyHistoricalForkParent(
                        intent.StoreRoot, intent.ParentHead, files) ||
                    !CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                        intent.StoreRoot, intent.ParentHead, files,
                        out CheckpointStagedCandidate parent)) return false;
                using (parent)
                {
                    CampaignLineage parentLineage = parent.Manifest?.Lineage;
                    if (parentLineage == null || parentLineage.CampaignId !=
                            intent.ParentHead.CampaignId ||
                        parentLineage.Revision != intent.ParentHead.Revision ||
                        !parent.Reference.Equals(intent.ParentHead)) return false;
                }
            }
            return true;
        }

        private static bool EnsureDirectory(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (files.FileExists(path)) return false;
                if (!files.DirectoryExists(path)) files.CreateDirectory(path);
                return files.DirectoryExists(path) && IsPlainDirectory(path) &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool IsPlainDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == FileAttributes.Directory;
            }
            catch (Exception) { return false; }
        }

        private static bool ValidateIntent(CheckpointNativeMaterializationIntent intent)
        {
            if (intent == null || intent.OperationId == Guid.Empty || intent.StoreId == Guid.Empty ||
                intent.ParentHead == null || intent.TargetHead == null ||
                string.IsNullOrWhiteSpace(intent.CatalogRoot) ||
                string.IsNullOrWhiteSpace(intent.StoreRoot) ||
                string.IsNullOrWhiteSpace(intent.NativeFolder) ||
                intent.Kind != CheckpointMaterializationIntentKind.Continue &&
                    intent.Kind != CheckpointMaterializationIntentKind.Fork ||
                intent.Kind == CheckpointMaterializationIntentKind.Continue &&
                    (intent.ParentHead.CampaignId != intent.TargetHead.CampaignId ||
                     intent.TargetHead.Revision != intent.ParentHead.Revision + 1UL ||
                     intent.ExpectedSelectionBytes == null) ||
                intent.Kind == CheckpointMaterializationIntentKind.Fork &&
                    (intent.ParentHead.CampaignId == intent.TargetHead.CampaignId ||
                     intent.TargetHead.Revision != 1UL || intent.ExpectedSelectionBytes != null)) return false;
            try
            {
                return CheckpointNativeMaterializationIntentCodec.TryEncode(intent, out _) &&
                    SamePath(intent.StoreRoot,
                        CheckpointReplicaInstallStore.StoreRootPath(intent.CatalogRoot, intent.StoreId)) &&
                    CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                        intent.CatalogRoot, intent.NativeFolder);
            }
            catch (Exception) { return false; }
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), comparison);
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Production seam bound to the exact local selection that opened a running
    /// campaign, or to a not-yet-selected fork. Recovery reopens all identities
    /// before clearing the marker and never creates a session or actor authority.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationIntentOwner :
        ICheckpointMaterializationIntentOwner
    {
        private readonly string catalogRoot;
        private readonly string storeRoot;
        private readonly string nativeFolder;
        private readonly Guid storeId;
        private readonly CheckpointNativeMaterializationKind kind;
        private readonly ActiveCampaignSelectionRecord expectedSelection;
        private readonly ICheckpointPublicationFiles files;

        private CheckpointNativeMaterializationIntentOwner(string catalog,
            string store, string folder, Guid selectedStore,
            CheckpointNativeMaterializationKind materializationKind,
            ActiveCampaignSelectionRecord selection, ICheckpointPublicationFiles ownedFiles)
        {
            catalogRoot = catalog;
            storeRoot = store;
            nativeFolder = folder;
            storeId = selectedStore;
            kind = materializationKind;
            expectedSelection = selection;
            files = ownedFiles;
        }

        internal static bool TryCreateContinue(string catalogRoot, string storeRoot,
            string nativeFolder, Guid storeId, ActiveCampaignSelectionRecord selection,
            out CheckpointNativeMaterializationIntentOwner owner)
            => TryCreate(catalogRoot, storeRoot, nativeFolder, storeId,
                CheckpointNativeMaterializationKind.Continue, selection, out owner);

        internal static bool TryCreateFork(string catalogRoot, string storeRoot,
            string nativeFolder, Guid storeId,
            out CheckpointNativeMaterializationIntentOwner owner)
            => TryCreate(catalogRoot, storeRoot, nativeFolder, storeId,
                CheckpointNativeMaterializationKind.Fork, null, out owner);

        private static bool TryCreate(string catalogRoot, string storeRoot,
            string nativeFolder, Guid storeId,
            CheckpointNativeMaterializationKind kind,
            ActiveCampaignSelectionRecord selection,
            out CheckpointNativeMaterializationIntentOwner owner)
        {
            owner = null;
            var probe = new CheckpointNativeMaterializationIntentOwner(catalogRoot,
                storeRoot, nativeFolder, storeId, kind, selection,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
            if (storeId == Guid.Empty || probe.files == null ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    catalogRoot, nativeFolder))
            {
                return false;
            }
            if (kind != CheckpointNativeMaterializationKind.Continue &&
                    kind != CheckpointNativeMaterializationKind.Fork ||
                kind == CheckpointNativeMaterializationKind.Fork && selection != null ||
                kind == CheckpointNativeMaterializationKind.Continue &&
                (selection == null || selection.StoreId != storeId ||
                 selection.Generation == 0 || selection.CampaignId == Guid.Empty)) return false;
            try
            {
                owner = new CheckpointNativeMaterializationIntentOwner(
                    Path.GetFullPath(catalogRoot), Path.GetFullPath(storeRoot),
                    Path.GetFullPath(nativeFolder), storeId, kind, selection, probe.files);
                return SamePath(owner.storeRoot,
                    CheckpointReplicaInstallStore.StoreRootPath(owner.catalogRoot, storeId));
            }
            catch (Exception) { owner = null; return false; }
        }

        public bool TryPrepare(CampaignRevisionReference parentHead,
            CampaignRevisionReference targetHead, Guid operationId, out string refusal)
        {
            refusal = "the native-slot recovery intent could not be saved";
            if (!CheckpointNativeMaterializationIntentStore.TryCreate(operationId, storeId,
                    catalogRoot, storeRoot, nativeFolder, kind, parentHead, targetHead,
                    expectedSelection,
                    out CheckpointNativeMaterializationIntent intent) ||
                !CheckpointNativeMaterializationIntentStore.TryWrite(storeRoot, intent, files,
                    kind == CheckpointNativeMaterializationKind.Continue ? parentHead : null))
                return false;
            refusal = string.Empty;
            return true;
        }

        public bool TryComplete(CampaignRevisionReference targetHead, Guid operationId,
            out string refusal)
        {
            refusal = "the native-slot receipt could not be reopened for the recovery intent";
            if (!TryGetExactIntent(targetHead, operationId,
                    out CheckpointNativeMaterializationIntent intent) ||
                !CheckpointNativeMaterializationIntentStore.TryOpenExactReceipt(intent,
                    files, out _)) return false;
            if (!CheckpointNativeMaterializationIntentStore.TryDeleteExact(storeRoot,
                    intent, files))
            {
                refusal = "the completed native-slot recovery intent could not be cleared";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        public void TryAbandonUncommitted(CampaignRevisionReference targetHead,
            Guid operationId)
        {
            if (!TryGetExactIntent(targetHead, operationId,
                    out CheckpointNativeMaterializationIntent intent)) return;
            // The probe and delete share one store lease, so a concurrent
            // publication cannot change the result between them.
            CheckpointNativeMaterializationIntentStore.TryDeleteIfUncommitted(
                storeRoot, intent, files);
        }

        private bool TryGetExactIntent(CampaignRevisionReference head, Guid operationId,
            out CheckpointNativeMaterializationIntent intent)
        {
            intent = null;
            return head != null && CheckpointNativeMaterializationIntentStore.TryRead(
                storeRoot, operationId, files, out intent) && intent != null &&
                intent.TargetHead.Equals(head) && intent.StoreId == storeId &&
                SamePath(intent.CatalogRoot, catalogRoot) &&
                SamePath(intent.NativeFolder, nativeFolder) &&
                intent.Kind == (kind == CheckpointNativeMaterializationKind.Continue
                    ? CheckpointMaterializationIntentKind.Continue
                    : CheckpointMaterializationIntentKind.Fork);
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar), comparison);
        }
    }
}
