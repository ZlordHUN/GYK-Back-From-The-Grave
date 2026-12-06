using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Strict storage for an already initialized actor-operation interval.
    /// Missing raw v1 journals retain their legacy empty meaning through
    /// ActorOperationJournalStore; this store never infers an initialized empty
    /// interval from absent files and never grants live execution authority.
    /// </summary>
    internal static partial class ActorOperationIntervalStore
    {
        internal const string CatalogDirectoryName = ActorOperationIntervalLifecycleStore.CatalogDirectoryName;
        internal const string StorageDirectoryName = ActorOperationIntervalLifecycleStore.CampaignStorageDirectoryName;
        private const string BirthDirectoryName = "births";
        private const string BaseClaimDirectoryName = "base-claims";
        private const string IntentDirectoryName = "intents";
        private const string TransactionDirectoryName = "transactions";
        private const string CompletionDirectoryName = "completions";
        private const int MaximumRecordBytes = ActorOperationIntervalCodec.MaximumSnapshotBytes;
        private const int MaximumPendingEvidenceFiles =
            ActorOperationIntervalCodec.MaximumPendingEvidenceFilesPerRecord;
        // Explicit initialization recovery admits at most one exact owned
        // temporary in each of five canonical namespaces. The final physical
        // evidence pass requires all five namespaces to be empty.
        internal const int MaximumInitializationPendingNamespaces = 5;
        internal const int MaximumInitializationPendingFilesPerNamespace = 1;
        internal const int MaximumInitializationPendingFiles =
            MaximumInitializationPendingNamespaces;
        internal const long MaximumInitializationPendingBytes =
            ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes +
            ActorOperationIntervalLifecycleCodec.MaximumSeedBytes +
            ActorOperationIntervalLifecycleStore.MaximumUsedBytes +
            ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes +
            ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes;
        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static bool TryAcquireWriter(string catalogRoot, Guid campaignId,
            Guid storeId, ICheckpointPublicationFiles files,
            out WriterSession session, out ActorOperationIntervalFailure failure)
        {
            session = null;
            failure = ActorOperationIntervalFailure.InvalidPath;
            if (campaignId == Guid.Empty || storeId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    catalogRoot, out string managedCatalogRoot)) return false;
            try
            {
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                    managedCatalogRoot, storeId);
                if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        storeRoot, out string resolvedCatalogRoot, out Guid resolvedStoreId) ||
                    resolvedStoreId != storeId || !SamePath(managedCatalogRoot, resolvedCatalogRoot) ||
                    !IsSafeDirectory(managedCatalogRoot) || !IsSafeDirectory(storeRoot))
                {
                    failure = ActorOperationIntervalFailure.PathRejected;
                    return false;
                }

                // The active pointer is catalog-scoped, not StoreId-scoped.
                // Acquire its stable campaign writer before a caller takes the
                // catalog-to-store selection lease. This also serializes two
                // candidate StoreIds for the same campaign.
                string lockStem = Path.Combine(managedCatalogRoot,
                    ".actor-operation-interval-" + campaignId.ToString("N"));
                if (!ActorOperationJournalStore.WriterLease.TryAcquire(lockStem,
                        out ActorOperationJournalStore.WriterLease writer,
                        out ActorOperationJournalStoreFailure lockFailure))
                {
                    failure = lockFailure == ActorOperationJournalStoreFailure.WriterBusy
                        ? ActorOperationIntervalFailure.WriterBusy
                        : lockFailure == ActorOperationJournalStoreFailure.PathRejected
                            ? ActorOperationIntervalFailure.PathRejected
                            : ActorOperationIntervalFailure.StorageFailure;
                    return false;
                }
                session = new WriterSession(managedCatalogRoot, storeRoot, campaignId,
                    storeId, files, writer);
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        internal sealed partial class WriterSession : IDisposable
        {
            private readonly object gate = new object();
            private readonly string catalogRoot;
            private readonly string storeRoot;
            private readonly Guid campaignId;
            private readonly Guid storeId;
            private readonly ICheckpointPublicationFiles files;
            private ActorOperationJournalStore.WriterLease writer;

            /// <summary>
            /// Set when the last open or recovery pass failed its final physical
            /// evidence check: committed evidence changed under a pass that had already
            /// read it exactly. That is never a leftover to move aside; the call reports
            /// the failure and the next call starts from what is on disk.
            /// </summary>
            internal bool LateEvidenceFailure;

            internal WriterSession(string ownedCatalogRoot, string ownedStoreRoot,
                Guid ownedCampaignId, Guid ownedStoreId, ICheckpointPublicationFiles ownedFiles,
                ActorOperationJournalStore.WriterLease ownedWriter)
            {
                catalogRoot = ownedCatalogRoot;
                storeRoot = ownedStoreRoot;
                campaignId = ownedCampaignId;
                storeId = ownedStoreId;
                files = ownedFiles;
                writer = ownedWriter;
            }

            internal bool TryOpenInitialized(ActiveCampaignSelectionMutationLease selectionLease,
                out ActorOperationIntervalState state, out ActorOperationIntervalFailure failure)
            {
                lock (gate)
                {
                    state = null;
                    if (!IsOpen)
                    {
                        failure = ActorOperationIntervalFailure.WriterBusy;
                        return false;
                    }
                    object originalWriter = CaptureWriterIdentity();
                    return TryOpenFinishedCore(this, selectionLease, originalWriter,
                        false, false, out state, out failure);
                }
            }

            /// <summary>
            /// Completes the exact transaction already persisted for the current
            /// interval head. It never invents a missing snapshot, rolls the anchor
            /// back, or adopts evidence it cannot prove. When recovery is blocked by
            /// files an interrupted mutation left behind (a pending sibling that was
            /// never renamed, an intent with no durable transaction), it moves those
            /// aside under a reason, logs it, and recovers once more: to the last
            /// committed state, or forward when the transaction is durable.
            /// </summary>
            internal bool TryRecoverInitialized(
                ActiveCampaignSelectionMutationLease selectionLease,
                out ActorOperationIntervalState state,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate)
                {
                    LateEvidenceFailure = false;
                    if (TryRecoverInitializedCore(selectionLease, out state, out failure))
                        return true;
                    // A crash during a mutation leaves files no later step can adopt: a
                    // pending sibling that was never renamed, or an intent whose
                    // transaction never became durable. The mutation was never
                    // acknowledged, so nothing committed depends on them. Move them
                    // aside (with a reason, never deleting them) and recover once more
                    // to the last committed state, or forward when the transaction is
                    // durable.
                    if (failure != ActorOperationIntervalFailure.RecoveryRequired ||
                        LateEvidenceFailure ||
                        !TryQuarantineUncommittedMutationEvidence(selectionLease)) return false;
                    return TryRecoverInitializedCore(selectionLease, out state, out failure);
                }
            }

            private bool TryQuarantineUncommittedMutationEvidence(
                ActiveCampaignSelectionMutationLease selectionLease)
            {
                try
                {
                    if (selectionLease == null || !selectionLease.IsCurrent()) return false;
                    // Loading the interval can itself be what the leftovers break, so the
                    // anchor alone names where to look; the committed journal comes later.
                    Paths preliminary = CreatePaths(catalogRoot, storeRoot, campaignId,
                        Guid.Parse("00000000000000000000000000000001"), selectionLease.CurrentHead);
                    if (!EntityExists(files, preliminary.CatalogAnchor) ||
                        !TryReadBytes(files, selectionLease, preliminary.CatalogAnchor,
                            catalogRoot, ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                            out byte[] installedAnchorBytes, out bool anchorRead, out _) ||
                        !anchorRead || installedAnchorBytes == null ||
                        !ActorOperationIntervalCodec.TryDecodeCatalogAnchor(installedAnchorBytes,
                            out ActorOperationIntervalCatalogAnchor anchor) ||
                        anchor.CampaignId != campaignId || anchor.StoreId != storeId ||
                        anchor.IntervalId == Guid.Empty) return false;
                    Paths paths = CreatePaths(catalogRoot, storeRoot, campaignId,
                        anchor.IntervalId, anchor.BaseHead);
                    int moved = 0;

                    // Every pending sibling is a temporary that nothing will rename:
                    // the writer lease is exclusive and the interrupted caller is gone.
                    foreach (var pendingNamespace in new[]
                    {
                        Tuple.Create(paths.IntervalIntentsDirectory, "intent"),
                        Tuple.Create(paths.IntervalTransactionsDirectory, ".txn"),
                        Tuple.Create(paths.IntervalCompletionsDirectory, ".complete")
                    })
                    {
                        string directory = pendingNamespace.Item1;
                        if (!files.DirectoryExists(directory)) continue;
                        foreach (string name in files.ListFiles(directory))
                            if (IsOwnedIntervalPendingName(name, pendingNamespace.Item2) &&
                                CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files,
                                    storeRoot, Path.Combine(directory, name),
                                    "uncommitted-interval-pending", "actor-operation interval"))
                                moved++;
                    }
                    // Beside the anchor only what a crash explains is moved: a write cut
                    // short (it does not decode), a redundant exact copy of the installed
                    // anchor (repeated crashes between flush and rename pile these up until
                    // the retained-evidence bound refuses every recovery) and the next
                    // anchor of a transaction that is durable (recovery re-derives it).
                    // Any other well-formed anchor is conflicting evidence and keeps blocking.
                    string anchorPath = AnchorPath(paths);
                    string anchorDirectory = Path.GetDirectoryName(anchorPath);
                    string anchorPendingPrefix = Path.GetFileName(anchorPath) + ".pending-";
                    if (files.DirectoryExists(anchorDirectory))
                        foreach (string entry in files.ListFiles(anchorDirectory))
                        {
                            string name = Path.GetFileName(entry);
                            if (!name.StartsWith(anchorPendingPrefix, StringComparison.Ordinal) ||
                                !Guid.TryParseExact(name.Substring(anchorPendingPrefix.Length),
                                    "N", out _)) continue;
                            string pendingPath = Path.Combine(anchorDirectory, name);
                            if (!ActorOperationIntervalLifecycleStore.ReadExact(files, pendingPath,
                                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                                    out byte[] pendingBytes)) continue;
                            bool explained =
                                !ActorOperationIntervalCodec.TryDecodeCatalogAnchor(pendingBytes,
                                    out ActorOperationIntervalCatalogAnchor pendingAnchor) ||
                                ActorOperationIntervalCodec.BytesEqual(pendingBytes,
                                    installedAnchorBytes) ||
                                pendingAnchor.IntervalId == anchor.IntervalId &&
                                    anchor.SnapshotSequence != ulong.MaxValue &&
                                    pendingAnchor.SnapshotSequence == anchor.SnapshotSequence + 1UL &&
                                    TryReadTransaction(this, selectionLease, paths,
                                        pendingAnchor.SnapshotSequence,
                                        out ActorOperationIntervalMutationTransaction durable) &&
                                    durable.TransactionId == pendingAnchor.TransactionId;
                            if (!explained) continue;
                            if (CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files,
                                    storeRoot, pendingPath, "uncommitted-interval-pending",
                                    "actor-operation interval")) moved++;
                        }

                    // An intent the committed journal does not name, with no durable
                    // transaction that would: its mutation was never accepted. This
                    // needs the committed journal, which loads once the temporaries
                    // above are out of the way.
                    if (TryLoadAnchoredCore(this, selectionLease, true, true, false,
                            out ActorOperationIntervalState anchored, out _, out _, out _, out _) &&
                        anchored != null)
                    {
                        ulong nextSequence = anchored.Snapshot.Sequence + 1UL;
                        if (nextSequence != 0UL &&
                            !EntityExists(files, TransactionPath(paths, nextSequence)) &&
                            files.DirectoryExists(paths.IntervalIntentsDirectory))
                        {
                            var referenced = new HashSet<string>(StringComparer.Ordinal);
                            for (int i = 0; i < anchored.Snapshot.Journal.Count; i++)
                                referenced.Add(Path.GetFileName(IntentPath(paths,
                                    anchored.Snapshot.Journal.GetIntent(i).Key)));
                            foreach (string name in files.ListFiles(paths.IntervalIntentsDirectory))
                                if (name.EndsWith(".intent", StringComparison.Ordinal) &&
                                    !referenced.Contains(name) &&
                                    CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files,
                                        storeRoot, Path.Combine(paths.IntervalIntentsDirectory, name),
                                        "orphan-interval-intent", "actor-operation interval"))
                                    moved++;
                        }
                    }
                    return moved > 0;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private bool TryRecoverInitializedCore(
                ActiveCampaignSelectionMutationLease selectionLease,
                out ActorOperationIntervalState state,
                out ActorOperationIntervalFailure failure)
            {
                {
                    state = null;
                    if (!IsOpen)
                    {
                        failure = ActorOperationIntervalFailure.WriterBusy;
                        return false;
                    }
                    object originalWriter = CaptureWriterIdentity();
                    // Recovery is the durability boundary for any unresolved
                    // interval transaction. Re-establish the selected store's
                    // committed sidecars before interpreting or completing it;
                    // subsequent same-lease interval checks are read-only.
                    if (selectionLease == null || !selectionLease.IsCurrent())
                    {
                        failure = ActorOperationIntervalFailure.SelectionChanged;
                        return false;
                    }
                    if (!TryReadBoundLifecycle(this, selectionLease,
                            out ActorOperationIntervalLifecycleRecord lifecycle,
                            out _, out ActorOperationIntervalEnrollmentSeed seed,
                            out byte[] selectionBytes, out failure) || lifecycle == null ||
                        lifecycle.State != ActorOperationIntervalLifecycleState.Initialized ||
                        !TryCompleteInitializationMarker(this, selectionLease, originalWriter,
                            lifecycle, seed, selectionBytes, out failure))
                    {
                        if (failure == ActorOperationIntervalFailure.None)
                            failure = ActorOperationIntervalFailure.InitializationRequired;
                        return false;
                    }
                    if (!TryLoadAnchoredCore(this, selectionLease, true, true, false,
                            out ActorOperationIntervalState anchored,
                            out byte[] anchorBytes,
                            out List<byte[]> anchorHistoryBytes, out _, out failure)) return false;
                    if (!TryFinishInitializedGate(this, selectionLease, anchored,
                            anchorHistoryBytes, out _, out failure)) return false;

                    Paths paths = CreatePaths(catalogRoot, storeRoot, campaignId,
                        anchored.Birth.IntervalId, anchored.Birth.BaseHead);
                    ulong nextSequence = anchored.Snapshot.Sequence + 1UL;
                    if (nextSequence == 0)
                    {
                        failure = ActorOperationIntervalFailure.CapacityExceeded;
                        return false;
                    }

                    string nextTransactionPath = TransactionPath(paths, nextSequence);
                    bool hasNextTransaction = EntityExists(files, nextTransactionPath);
                    ActorOperationIntervalMutationTransaction nextTransaction = null;
                    ActorOperationIntervalSnapshot nextSnapshot = null;
                    ActorOperationIntervalCatalogAnchor nextAnchor = null;
                    byte[] nextAnchorBytes = null;
                    byte[] nextTransactionBytes = null;
                    byte[] nextCompletionBytes = null;
                    if (hasNextTransaction)
                    {
                        ulong maximumSequence = 1UL +
                            (ulong)anchored.Birth.MaximumIntents * 4UL;
                        if (nextSequence > maximumSequence)
                        {
                            failure = ActorOperationIntervalFailure.RecoveryRequired;
                            return false;
                        }
                        if (!TryReadTransaction(this, selectionLease, paths, nextSequence,
                                out nextTransaction) ||
                            !ValidateNextTransaction(this, selectionLease, paths, anchored, anchorBytes,
                                nextTransaction, out nextSnapshot, out nextAnchor,
                                out nextAnchorBytes, out failure) ||
                            !ValidateSnapshotContents(anchored.Birth, nextSnapshot))
                        {
                            if (failure == ActorOperationIntervalFailure.None)
                                failure = ActorOperationIntervalFailure.RecoveryRequired;
                            return false;
                        }
                        if (!ActorOperationIntervalCodec.TryEncodeTransaction(nextTransaction,
                                out nextTransactionBytes) ||
                            !ActorOperationIntervalCodec.TryEncodeCompletion(nextTransaction,
                                out nextCompletionBytes))
                        {
                            failure = ActorOperationIntervalFailure.CorruptRecord;
                            return false;
                        }
                    }

                    var allowedAnchorHistory = new List<byte[]>(anchorHistoryBytes);
                    if (hasNextTransaction) allowedAnchorHistory.Add(nextAnchorBytes);
                    ActorOperationIntervalState expectedFinalState = hasNextTransaction
                        ? new ActorOperationIntervalState(anchored.Birth, nextSnapshot,
                            nextAnchor, allowedAnchorHistory)
                        : anchored;
                    if (!TryValidateAnchorPendingAgainstHistory(this, selectionLease,
                            AnchorPath(paths), allowedAnchorHistory, out failure) ||
                        !TryVerifyIntervalIdentityAndAnchor(this, selectionLease,
                            anchored.Birth, anchorBytes, out failure)) return false;

                    // Recovery re-establishes both file-content and installed-name
                    // durability for the active anchor and its transaction chain.
                    if (!TryReplaceAnchor(AnchorPath(paths), anchorBytes,
                            anchorBytes, allowedAnchorHistory, this,
                            selectionLease, out failure)) return false;
                    if (anchored.Snapshot.Sequence > 1)
                    {
                        if (!TryReadTransaction(this, selectionLease, paths, anchored.Snapshot.Sequence,
                                out ActorOperationIntervalMutationTransaction currentTransaction) ||
                            currentTransaction.TransactionId != anchored.Snapshot.TransactionId ||
                            !ActorOperationIntervalCodec.TryEncodeTransaction(currentTransaction,
                                out byte[] currentTransactionBytes) ||
                            !ActorOperationIntervalCodec.TryEncodeCompletion(currentTransaction,
                                out byte[] currentCompletionBytes) ||
                            !TryReaffirmRecord(TransactionPath(paths, anchored.Snapshot.Sequence),
                                currentTransactionBytes, MaximumRecordBytes, storeRoot,
                                this, selectionLease, out failure) ||
                            !TryReaffirmCompletionMarker(
                                CompletionPath(paths, anchored.Snapshot.Sequence),
                                currentCompletionBytes, this, selectionLease, out failure))
                        {
                            if (failure == ActorOperationIntervalFailure.None)
                                failure = ActorOperationIntervalFailure.RecoveryRequired;
                            return false;
                        }
                    }

                    if (hasNextTransaction)
                    {
                        if (!TryVerifyIntervalIdentityAndAnchor(this, selectionLease,
                                anchored.Birth, anchorBytes, out failure) ||
                            !TryReaffirmRecord(nextTransactionPath, nextTransactionBytes,
                                MaximumRecordBytes, storeRoot, this, selectionLease,
                                out failure) ||
                            !TryReaffirmCompletionMarker(CompletionPath(paths, nextSequence),
                                nextCompletionBytes, this, selectionLease, out failure) ||
                            !TryReplaceAnchor(AnchorPath(paths), anchorBytes,
                                nextAnchorBytes, allowedAnchorHistory, this,
                                selectionLease, out failure)) return false;
                    }

                    // Recovery writes can invoke storage callbacks. Preserve a
                    // durable selection/current-head re-establishment before the
                    // final read-only exact reopen and physical evidence pass.
                    if (!selectionLease.IsCurrent())
                    {
                        failure = ActorOperationIntervalFailure.SelectionChanged;
                        return false;
                    }
                    if (!TryOpenFinishedCore(this, selectionLease, originalWriter,
                            false, false, out state, out failure) ||
                        !StateExactlyEquals(expectedFinalState, state))
                    {
                        state = null;
                        if (failure == ActorOperationIntervalFailure.None)
                            failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    failure = ActorOperationIntervalFailure.None;
                    return true;
                }
            }

            internal bool TryAddPrepared(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationIntent intent,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.AddPrepared, intent, null,
                    out outcome, out failure);
            }

            internal bool TryCloseDescendants(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationKey rootKey,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.CloseDescendants, null, rootKey,
                    out outcome, out failure);
            }

            internal bool TryMarkStarted(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationKey key,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.MarkStarted, null, key,
                    out outcome, out failure);
            }

            internal bool TryRecordApplied(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationKey key,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.RecordApplied, null, key,
                    out outcome, out failure);
            }

            internal bool TryRecordUncertain(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationKey key,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.RecordUncertain, null, key,
                    out outcome, out failure);
            }

            internal bool TryRejectPrepared(ActiveCampaignSelectionMutationLease selectionLease,
                ulong expectedSequence, ActorOperationKey key,
                out ActorOperationIntervalMutationOutcome outcome,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate) return TryMutate(this, selectionLease, expectedSequence,
                    ActorOperationIntervalMutationKind.RejectPrepared, null, key,
                    out outcome, out failure);
            }

            internal bool IsOpen => writer != null;
            private object CaptureWriterIdentity() => writer;
            private bool OwnsWriterIdentity(object identity)
                => identity != null && ReferenceEquals(writer, identity);
            internal object CaptureWriterIdentityForBoundary() => CaptureWriterIdentity();
            internal bool OwnsWriterIdentityForBoundary(object identity)
                => OwnsWriterIdentity(identity);
            private void DisposeWriter()
            {
                ActorOperationJournalStore.WriterLease owned = writer;
                writer = null;
                if (owned != null) owned.Dispose();
            }

            public void Dispose()
            {
                lock (gate) DisposeWriter();
            }

            internal string CatalogRoot => catalogRoot;
            internal string StoreRoot => storeRoot;
            internal Guid CampaignId => campaignId;
            internal Guid StoreId => storeId;
            internal ICheckpointPublicationFiles Files => files;
        }

        private sealed class Paths
        {
            internal string CatalogDirectory;
            internal string CatalogAnchor;
            internal string CampaignDirectory;
            internal string BirthsDirectory;
            internal string BaseClaimsDirectory;
            internal string IntentsDirectory;
            internal string TransactionsDirectory;
            internal string CompletionsDirectory;
            internal string IntervalIntentsDirectory;
            internal string IntervalTransactionsDirectory;
            internal string IntervalCompletionsDirectory;
            internal string Birth;
            internal string BaseClaim;
        }

        private sealed class PendingEvidence
        {
            internal PendingEvidence(string path, byte[] ownedBytes)
            {
                Path = path;
                Bytes = ownedBytes;
            }

            internal string Path { get; }
            internal byte[] Bytes { get; }
        }

        private sealed class PhysicalRecord
        {
            internal PhysicalRecord(string path, byte[] bytes, int maximumBytes)
            {
                Path = path;
                Bytes = bytes;
                MaximumBytes = maximumBytes;
            }

            internal string Path { get; }
            internal byte[] Bytes { get; }
            internal int MaximumBytes { get; }
        }

        private sealed class PhysicalDigest
        {
            internal PhysicalDigest(string path, long exactLength, byte[] ownedDigest,
                long maximumBytes)
            {
                Path = path;
                ExactLength = exactLength;
                Digest = ownedDigest;
                MaximumBytes = maximumBytes;
            }

            internal string Path { get; }
            internal long ExactLength { get; }
            internal byte[] Digest { get; }
            internal long MaximumBytes { get; }
        }

        private sealed class PhysicalDirectory
        {
            internal PhysicalDirectory(string path, string trustedRoot,
                bool wasPresent,
                CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence evidence)
            {
                Path = path;
                TrustedRoot = trustedRoot;
                WasPresent = wasPresent;
                Evidence = evidence;
            }

            internal string Path { get; }
            internal string TrustedRoot { get; }
            internal bool WasPresent { get; }
            internal CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence Evidence { get; }
        }

        private sealed class PhysicalCheckpoint
        {
            internal string Root;
            internal string ContainerPath;
            internal CampaignRevisionReference Reference;
            internal byte[] ManifestBytes;
            internal ulong[] ComponentLengths;
            internal byte[][] ComponentDigests;
            internal long ContainerLength;
            internal string IndexPath;
            internal byte[] IndexBytes;
            internal string WitnessPath;
            internal byte[] WitnessBytes;
        }

        private sealed class PublicationStagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal PublicationStagingFiles(ICheckpointPublicationFiles ownedFiles)
                => files = ownedFiles ?? throw new ArgumentNullException(nameof(ownedFiles));
            public Stream CreateNew(string path)
                => throw new NotSupportedException("Checkpoint evidence capture is read-only.");
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream)
                => throw new NotSupportedException("Checkpoint evidence capture is read-only.");
            public void MoveNoReplace(string source, string destination)
                => throw new NotSupportedException("Checkpoint evidence capture is read-only.");
        }

        private sealed class IntervalPhysicalEvidence
        {
            internal readonly List<PhysicalRecord> Records = new List<PhysicalRecord>();
            internal readonly List<PhysicalRecord> PendingRecords = new List<PhysicalRecord>();
            internal readonly List<PhysicalDigest> Digests = new List<PhysicalDigest>();
            internal readonly List<PhysicalCheckpoint> Checkpoints = new List<PhysicalCheckpoint>();
            internal readonly List<PhysicalRecord> RetiredDispositions = new List<PhysicalRecord>();
            internal readonly List<string> AbsentPaths = new List<string>();
            internal readonly List<PhysicalDirectory> Directories = new List<PhysicalDirectory>();
            internal readonly List<Tuple<string, string>> InitializationPendingNamespaces =
                new List<Tuple<string, string>>();
            internal Paths Paths;
            internal byte[] SelectionBytes;
            internal byte[] HeadBytes;
        }

        private static Paths CreatePaths(string catalogRoot, string storeRoot,
            Guid campaignId, Guid intervalId, CampaignRevisionReference baseHead)
        {
            string catalogDirectory = Path.Combine(catalogRoot, CatalogDirectoryName);
            string storageRoot = Path.Combine(Path.Combine(storeRoot,
                ActorOperationJournalStore.ManagedDirectoryName), StorageDirectoryName);
            string campaignDirectory = Path.Combine(storageRoot, campaignId.ToString("N"));
            string birthsDirectory = Path.Combine(campaignDirectory, BirthDirectoryName);
            string claimsDirectory = Path.Combine(campaignDirectory, BaseClaimDirectoryName);
            string intentsDirectory = Path.Combine(campaignDirectory, IntentDirectoryName);
            string transactionsDirectory = Path.Combine(campaignDirectory, TransactionDirectoryName);
            string completionsDirectory = Path.Combine(campaignDirectory, CompletionDirectoryName);
            string intervalText = intervalId.ToString("N");
            string intervalIntents = Path.Combine(intentsDirectory, intervalText);
            string intervalTransactions = Path.Combine(transactionsDirectory, intervalText);
            string intervalCompletions = Path.Combine(completionsDirectory, intervalText);
            return new Paths
            {
                CatalogDirectory = catalogDirectory,
                CatalogAnchor = Path.Combine(catalogDirectory, campaignId.ToString("N") + ".active"),
                CampaignDirectory = campaignDirectory,
                BirthsDirectory = birthsDirectory,
                BaseClaimsDirectory = claimsDirectory,
                IntentsDirectory = intentsDirectory,
                TransactionsDirectory = transactionsDirectory,
                CompletionsDirectory = completionsDirectory,
                IntervalIntentsDirectory = intervalIntents,
                IntervalTransactionsDirectory = intervalTransactions,
                IntervalCompletionsDirectory = intervalCompletions,
                Birth = Path.Combine(birthsDirectory, intervalText + ".birth"),
                BaseClaim = Path.Combine(claimsDirectory, BaseClaimName(baseHead))
            };
        }

        internal static string BaseClaimName(CampaignRevisionReference reference)
            => reference == null ? null : reference.Revision.ToString("D20",
                CultureInfo.InvariantCulture) + "-" + reference.ManifestHashText + ".claim";

        internal static string CatalogAnchorPath(string catalogRoot, Guid campaignId)
            => Path.Combine(Path.Combine(catalogRoot, CatalogDirectoryName),
                campaignId.ToString("N") + ".active");

        internal static string CampaignStoragePath(string storeRoot, Guid campaignId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot,
                ActorOperationJournalStore.ManagedDirectoryName), StorageDirectoryName),
                campaignId.ToString("N"));

        private static string AnchorPath(Paths paths) => paths.CatalogAnchor;
        private static string IntentPath(Paths paths, ActorOperationKey key)
            => Path.Combine(paths.IntervalIntentsDirectory,
                key.ActorSteamId.ToString("D20", CultureInfo.InvariantCulture) + "-" +
                key.IntentId.ToString("N") + ".intent");
        private static string TransactionPath(Paths paths, ulong sequence)
            => Path.Combine(paths.IntervalTransactionsDirectory, SequenceName(sequence) + ".txn");
        private static string CompletionPath(Paths paths, ulong sequence)
            => Path.Combine(paths.IntervalCompletionsDirectory, SequenceName(sequence) + ".complete");
        private static string SequenceName(ulong sequence)
            => sequence.ToString("D20", CultureInfo.InvariantCulture);

        private static bool TryOpenFinishedCore(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            object originalWriter, bool allowCurrentCompletionMissing, bool allowPendingNext,
            out ActorOperationIntervalState state, out ActorOperationIntervalFailure failure)
        {
            if (!TryOpenCore(session, selectionLease,
                    allowCurrentCompletionMissing, allowPendingNext,
                    out state, out IntervalPhysicalEvidence evidence, out failure)) return false;
            if (!FinishWriterSelectionCheck(session, selectionLease, originalWriter,
                    evidence, out failure))
            {
                state = null;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryOpenCore(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            bool allowCurrentCompletionMissing, bool allowPendingNext,
            out ActorOperationIntervalState state,
            out IntervalPhysicalEvidence physicalEvidence,
            out ActorOperationIntervalFailure failure)
        {
            physicalEvidence = null;
            if (!TryReadBoundLifecycle(session, selectionLease,
                    out ActorOperationIntervalLifecycleRecord lifecycle, out _, out _,
                    out _, out failure) || lifecycle == null ||
                lifecycle.State != ActorOperationIntervalLifecycleState.Initialized)
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.InitializationRequired;
                state = null;
                return false;
            }
            if (!TryLoadAnchoredCore(session, selectionLease,
                    allowCurrentCompletionMissing, false, !allowPendingNext, out state,
                    out _, out List<byte[]> anchorHistoryBytes, out physicalEvidence, out failure))
                return false;
            if (!TryFinishInitializedGate(session, selectionLease, state,
                    anchorHistoryBytes, out _, out failure))
                return false;

            if (!FinishWriterCustodyCheck(session, selectionLease, out failure))
            {
                state = null;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryLoadAnchoredCore(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            bool allowCurrentCompletionMissing, bool allowUnmatchedAnchorPending,
            bool rejectUnanchoredTail,
            out ActorOperationIntervalState state, out byte[] anchorBytes,
            out List<byte[]> anchorHistoryBytes,
            out IntervalPhysicalEvidence physicalEvidence,
            out ActorOperationIntervalFailure failure)
        {
            state = null;
            anchorBytes = null;
            anchorHistoryBytes = null;
            physicalEvidence = null;
            if (!ValidateConcreteLease(session, selectionLease, out failure)) return false;
            Paths preliminary = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, Guid.Parse("00000000000000000000000000000001"),
                selectionLease.CurrentHead);
            bool anchorPresent = EntityExists(session.Files, preliminary.CatalogAnchor);
            bool campaignPresent = EntityExists(session.Files, preliminary.CampaignDirectory);
            if (!anchorPresent)
            {
                failure = campaignPresent ? ActorOperationIntervalFailure.RecoveryRequired :
                    ActorOperationIntervalFailure.InitializationRequired;
                if (!FinishSelectionCheck(selectionLease))
                    failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }

            if (!TryReadRecord(session.Files, selectionLease, preliminary.CatalogAnchor,
                    session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                    ActorOperationIntervalCodec.TryDecodeCatalogAnchor,
                    out ActorOperationIntervalCatalogAnchor anchor,
                    out bool anchorRead, out failure))
            {
                if (failure == ActorOperationIntervalFailure.CorruptRecord)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!anchorRead || anchor.CampaignId != session.CampaignId ||
                anchor.StoreId != session.StoreId || anchor.IntervalId == Guid.Empty)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }

            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, anchor.IntervalId, anchor.BaseHead);
            if (!TryReadRecord(session.Files, selectionLease, paths.Birth,
                    session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBirthBytes,
                    ActorOperationIntervalCodec.TryDecodeBirth,
                    out ActorOperationIntervalBirth birth,
                    out bool birthPresent, out failure) || !birthPresent)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!TryReadBytes(session.Files, selectionLease, paths.BaseClaim,
                    session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBaseClaimBytes,
                    out byte[] claimBytes, out bool claimPresent, out failure) || !claimPresent ||
                !ActorOperationIntervalCodec.TryDecodeBaseClaim(claimBytes,
                    out Guid claimCampaign, out Guid claimStore,
                    out CampaignRevisionReference claimHead, out Guid claimInterval,
                    out byte[] claimBirthDigest) || claimCampaign != birth.CampaignId ||
                claimStore != birth.StoreId || !claimHead.Equals(birth.BaseHead) ||
                claimInterval != birth.IntervalId ||
                !ActorOperationIntervalCodec.BytesEqual(claimBirthDigest,
                    ActorOperationIntervalBirth.Digest(birth)) ||
                !ActorOperationIntervalCodec.TryEncodeBaseClaim(birth, out byte[] canonicalClaim) ||
                !ActorOperationIntervalCodec.BytesEqual(claimBytes, canonicalClaim))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }

            if (!anchor.MatchesBirth(birth) || !MatchesSelection(birth, selectionLease) ||
                !selectionLease.CurrentHead.Equals(birth.BaseHead))
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            if (!TryVerifyBaseDescriptors(selectionLease, birth,
                    out PhysicalCheckpoint currentHeadEvidence, out failure)) return false;

            if (!TryReadHistory(session, selectionLease, paths, birth, anchor,
                    allowCurrentCompletionMissing,
                    out ActorOperationIntervalSnapshot latest,
                    out anchorBytes, out anchorHistoryBytes,
                    out List<PhysicalRecord> historyRecords,
                    out List<PhysicalRecord> historyPendingRecords, out failure)) return false;
            state = new ActorOperationIntervalState(birth, latest, anchor,
                anchorHistoryBytes);
            if (rejectUnanchoredTail && HasUnanchoredTail(session, selectionLease,
                    paths, latest,
                    out failure))
            {
                state = null;
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            List<PendingEvidence> anchorPendingEvidence = null;
            if (!allowUnmatchedAnchorPending &&
                    (!TryReadAnchorPendingEvidence(session, selectionLease, paths.CatalogAnchor,
                        out anchorPendingEvidence, out failure) ||
                     !AnchorPendingMatchesHistory(anchorPendingEvidence,
                        anchorHistoryBytes, out failure)))
            {
                state = null;
                return false;
            }
            if (!allowUnmatchedAnchorPending &&
                    !TryBuildPhysicalEvidence(session, selectionLease, paths, birth,
                        claimBytes, anchorBytes, state, currentHeadEvidence, historyRecords,
                        historyPendingRecords, anchorPendingEvidence,
                        out physicalEvidence, out failure))
            { state = null; return false; }
            if (!TryVerifyIntervalIdentityAndAnchor(session, selectionLease, birth,
                    anchorBytes, out failure) ||
                !FinishWriterCustodyCheck(session, selectionLease, out failure))
            {
                state = null;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryValidateAnchorPendingAgainstHistory(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            string anchorPath, IList<byte[]> allowedAnchorBytes,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (!TryReadAnchorPendingEvidence(session, selectionLease, anchorPath,
                    out List<PendingEvidence> pendingBytes, out failure)) return false;
            return AnchorPendingMatchesHistory(pendingBytes, allowedAnchorBytes, out failure);
        }

        private static bool AnchorPendingMatchesHistory(
            IList<PendingEvidence> pendingBytes, IList<byte[]> allowedAnchorBytes,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (pendingBytes == null || allowedAnchorBytes == null) return false;
            for (int i = 0; i < pendingBytes.Count; i++)
            {
                bool matched = false;
                for (int j = 0; j < allowedAnchorBytes.Count; j++)
                    matched |= ActorOperationIntervalCodec.BytesEqual(
                        pendingBytes[i].Bytes, allowedAnchorBytes[j]);
                if (!matched)
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryReadAnchorPendingEvidence(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            string anchorPath, out List<PendingEvidence> pendingBytes,
            out ActorOperationIntervalFailure failure)
        {
            pendingBytes = new List<PendingEvidence>();
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || string.IsNullOrEmpty(anchorPath)) return false;
            string directory = Path.GetDirectoryName(anchorPath);
            if (string.IsNullOrEmpty(directory) ||
                !TryValidateExistingPathReadOnly(directory, session.CatalogRoot,
                    selectionLease)) return false;
            string anchorName = Path.GetFileName(anchorPath);
            string broadPrefix = anchorName + ".pending";
            string exactPrefix = anchorName + ".pending-";
            try
            {
                string[] entries = session.Files.ListFiles(directory);
                if (entries == null)
                {
                    failure = ActorOperationIntervalFailure.StorageFailure;
                    return false;
                }
                for (int i = 0; i < entries.Length; i++)
                {
                    string name = Path.GetFileName(entries[i]);
                    if (!name.StartsWith(broadPrefix, StringComparison.Ordinal)) continue;
                    if (!name.StartsWith(exactPrefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name.Substring(exactPrefix.Length), "N", out _))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    if (pendingBytes.Count >= MaximumPendingEvidenceFiles)
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    string path = Path.Combine(directory, name);
                    if (!TryReadRecord(session.Files, selectionLease, path, session.CatalogRoot,
                            ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                            ActorOperationIntervalCodec.TryDecodeCatalogAnchor,
                            out ActorOperationIntervalCatalogAnchor _,
                            out bool present, out failure) || !present ||
                        !TryReadBytes(session.Files, selectionLease, path, session.CatalogRoot,
                            ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                            out byte[] bytes, out bool bytesPresent, out failure) || !bytesPresent)
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    pendingBytes.Add(new PendingEvidence(path, bytes));
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool IsOwnedIntervalPendingName(string name, string recordKind)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(recordKind)) return false;
            const string pendingMarker = ".pending-";
            int marker = name.LastIndexOf(pendingMarker, StringComparison.Ordinal);
            if (marker <= 0) return false;
            string temporaryId = name.Substring(marker + pendingMarker.Length);
            if (!Guid.TryParseExact(temporaryId, "N", out Guid parsedTemporaryId) ||
                parsedTemporaryId == Guid.Empty ||
                !string.Equals(temporaryId, parsedTemporaryId.ToString("N"),
                    StringComparison.Ordinal)) return false;
            string canonical = name.Substring(0, marker);
            if (string.Equals(recordKind, "intent", StringComparison.Ordinal))
            {
                const string intentSuffix = ".intent";
                if (!canonical.EndsWith(intentSuffix, StringComparison.Ordinal)) return false;
                string key = canonical.Substring(0, canonical.Length - intentSuffix.Length);
                int separator = key.IndexOf('-');
                if (separator != 20 || key.Length != 20 + 1 + 32) return false;
                string actor = key.Substring(0, separator);
                string intentId = key.Substring(separator + 1);
                return ulong.TryParse(actor, NumberStyles.None, CultureInfo.InvariantCulture,
                        out ulong actorId) &&
                    string.Equals(actorId.ToString("D20", CultureInfo.InvariantCulture),
                        actor, StringComparison.Ordinal) &&
                    Guid.TryParseExact(intentId, "N", out Guid parsedIntentId) &&
                    parsedIntentId != Guid.Empty &&
                    string.Equals(intentId, parsedIntentId.ToString("N"), StringComparison.Ordinal);
            }

            if (!string.Equals(recordKind, ".txn", StringComparison.Ordinal) &&
                !string.Equals(recordKind, ".complete", StringComparison.Ordinal) ||
                !canonical.EndsWith(recordKind, StringComparison.Ordinal)) return false;
            string sequence = canonical.Substring(0, canonical.Length - recordKind.Length);
            return sequence.Length == 20 &&
                ulong.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture,
                    out ulong sequenceValue) && sequenceValue != 0 &&
                string.Equals(sequenceValue.ToString("D20", CultureInfo.InvariantCulture),
                    sequence, StringComparison.Ordinal);
        }

        private static bool TryVerifyIntervalIdentityAndAnchor(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            ActorOperationIntervalBirth expectedBirth, byte[] expectedAnchorBytes,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || expectedBirth == null || expectedAnchorBytes == null ||
                selectionLease == null) return false;
            if (!selectionLease.IsCurrentForInitializedInterval())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, expectedBirth.IntervalId, expectedBirth.BaseHead);
            if (!ActorOperationIntervalCodec.TryEncodeBirth(expectedBirth,
                    out byte[] expectedBirthBytes) ||
                !ActorOperationIntervalCodec.TryEncodeBaseClaim(expectedBirth,
                    out byte[] expectedBaseClaimBytes) ||
                !TryReadBytes(session.Files, selectionLease, paths.Birth, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBirthBytes,
                    out byte[] actualBirthBytes, out bool birthPresent, out failure) ||
                !birthPresent || !ActorOperationIntervalCodec.BytesEqual(
                    actualBirthBytes, expectedBirthBytes) ||
                !TryReadBytes(session.Files, selectionLease, paths.BaseClaim, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBaseClaimBytes,
                    out byte[] actualBaseClaimBytes, out bool claimPresent, out failure) ||
                !claimPresent || !ActorOperationIntervalCodec.BytesEqual(
                    actualBaseClaimBytes, expectedBaseClaimBytes) ||
                !TryReadBytes(session.Files, selectionLease, paths.CatalogAnchor, session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                    out byte[] actualAnchorBytes, out bool anchorPresent, out failure) ||
                !anchorPresent || !ActorOperationIntervalCodec.BytesEqual(
                    actualAnchorBytes, expectedAnchorBytes))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!FinishWriterCustodyCheck(session, selectionLease, out failure)) return false;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryBuildPhysicalEvidence(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, Paths paths,
            ActorOperationIntervalBirth birth, byte[] baseClaimBytes,
            byte[] activeAnchorBytes, ActorOperationIntervalState state,
            PhysicalCheckpoint currentHeadEvidence,
            IList<PhysicalRecord> historyRecords,
            IList<PhysicalRecord> historyPendingRecords,
            IList<PendingEvidence> anchorPendingEvidence,
            out IntervalPhysicalEvidence evidence,
            out ActorOperationIntervalFailure failure)
        {
            evidence = null;
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || lease == null || paths == null || birth == null ||
                baseClaimBytes == null || activeAnchorBytes == null || state == null ||
                currentHeadEvidence == null ||
                historyRecords == null || historyPendingRecords == null ||
                anchorPendingEvidence == null) return false;

            var built = new IntervalPhysicalEvidence { Paths = paths };
            if (!ActorOperationIntervalCodec.TryEncodeBirth(birth,
                    out byte[] birthBytes) ||
                !ActorOperationIntervalCodec.TryEncodeBaseClaim(birth,
                    out byte[] canonicalClaim) ||
                !ActorOperationIntervalCodec.BytesEqual(baseClaimBytes, canonicalClaim) ||
                !AddPhysicalRecord(built.Records, paths.Birth, birthBytes,
                    ActorOperationIntervalCodec.MaximumBirthBytes) ||
                !AddPhysicalRecord(built.Records, paths.BaseClaim, baseClaimBytes,
                    ActorOperationIntervalCodec.MaximumBaseClaimBytes) ||
                !AddPhysicalRecord(built.Records, paths.CatalogAnchor, activeAnchorBytes,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes)) return false;

            for (int i = 0; i < historyRecords.Count; i++)
                if (historyRecords[i] == null ||
                    !AddPhysicalRecord(built.Records, historyRecords[i].Path,
                        historyRecords[i].Bytes, historyRecords[i].MaximumBytes)) return false;
            for (int i = 0; i < historyPendingRecords.Count; i++)
                if (historyPendingRecords[i] == null ||
                    !AddPhysicalRecord(built.PendingRecords, historyPendingRecords[i].Path,
                        historyPendingRecords[i].Bytes,
                        historyPendingRecords[i].MaximumBytes)) return false;

            for (int i = 0; i < state.Snapshot.Journal.Count; i++)
            {
                ActorOperationIntent intent = state.Snapshot.Journal.GetIntent(i);
                if (!ActorOperationIntervalCodec.TryEncodeIntent(intent,
                        out byte[] intentBytes) ||
                    !AddPhysicalRecord(built.Records, IntentPath(paths, intent.Key),
                        intentBytes,
                        ActorOperationIntervalCodec.MaximumIntentRecordBytes))
                {
                    if (failure == ActorOperationIntervalFailure.None)
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            }

            if (!TryAddInitializationPhysicalEvidence(session, lease, state,
                    built, out failure)) return false;

            for (int i = 0; i < anchorPendingEvidence.Count; i++)
            {
                PendingEvidence pending = anchorPendingEvidence[i];
                if (pending == null || !ActorOperationIntervalCodec.TryDecodeCatalogAnchor(
                        pending.Bytes, out ActorOperationIntervalCatalogAnchor decoded) ||
                    !decoded.CampaignId.Equals(birth.CampaignId) ||
                    !AddPhysicalRecord(built.PendingRecords, pending.Path, pending.Bytes,
                        ActorOperationIntervalCodec.MaximumCatalogAnchorBytes)) return false;
            }

            if (!lease.TryGetCapturedSelectionRecordBytes(out byte[] selectionBytes) ||
                !ActiveCampaignSelectionCodec.TryDecode(selectionBytes,
                    out ActiveCampaignSelectionRecord selected) ||
                selected.CampaignId != lease.CampaignId || selected.StoreId != lease.StoreId ||
                selected.Generation != lease.SelectionGeneration ||
                selected.AnchorKind != lease.AnchorKind ||
                !selected.AnchorReference.Equals(lease.SelectionAnchor))
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            built.SelectionBytes = selectionBytes;
            built.Checkpoints.Add(currentHeadEvidence);
            if (!AddCheckpointMetadataRecords(built, currentHeadEvidence)) return false;
            if (!CampaignLineageCodec.TryEncodeReference(lease.CurrentHead,
                    out byte[] headBytes, out _) ||
                !AddPhysicalRecord(built.Records,
                    CheckpointPublicationStore.HeadPath(lease.StoreRoot, lease.CampaignId),
                    headBytes, CampaignLineageCodec.ReferenceSize)) return false;
            if (!TryCaptureExactAdapterRecord(session, lease, built,
                    SelectionRecordPath(lease.CatalogRoot, lease.CampaignId),
                    selectionBytes, ActiveCampaignSelectionCodec.MaximumEncodedSize,
                    lease.CatalogRoot, out failure)) return false;
            if (!TryCaptureSelectedAnchor(session, lease, built,
                    currentHeadEvidence, out failure)) return false;
            built.HeadBytes = headBytes;

            built.AbsentPaths.Add(ActiveCampaignSelectionStore.JournalPath(
                lease.CatalogRoot, lease.CampaignId));
            built.AbsentPaths.Add(CheckpointPublicationStore.JournalPath(
                lease.StoreRoot, lease.CampaignId));
            built.AbsentPaths.Add(CheckpointReplicaInstallStore.JournalPath(lease.StoreRoot));
            if (!CaptureRetiredDisposition(session, lease,
                    ActiveCampaignSelectionStore.RetiredJournalPath(
                        lease.CatalogRoot, lease.CampaignId), lease.CatalogRoot,
                    4 + 1 + 16 + 1 + 4 +
                        ActiveCampaignSelectionCodec.MaximumEncodedSize * 2 + 32,
                    built, out failure) ||
                !CaptureRetiredDisposition(session, lease,
                    CheckpointReplicaInstallStore.RetiredJournalPath(lease.StoreRoot),
                    lease.StoreRoot, CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                    built, out failure)) return false;

            if (built.Records.Count > ActorOperationIntervalCodec.MaximumCanonicalIntervalRecordFiles + 16 ||
                built.PendingRecords.Count > ActorOperationIntervalCodec.MaximumAcceptedAndInFlightRecordFiles -
                    ActorOperationIntervalCodec.MaximumCanonicalIntervalRecordFiles)
            {
                failure = ActorOperationIntervalFailure.CapacityExceeded;
                return false;
            }
            if (!TryCapturePhysicalDirectories(session, built, out failure)) { Console.Error.WriteLine("build physical directories failed " + failure); return false; }
            evidence = built;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryCapturePhysicalDirectories(WriterSession session,
            IntervalPhysicalEvidence evidence, out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || evidence == null || evidence.Paths == null) return false;

            if (!AddPhysicalDirectoryChain(session, evidence, session.CatalogRoot,
                    session.CatalogRoot, true) ||
                !AddPhysicalDirectoryChain(session, evidence,
                    Path.GetDirectoryName(Path.GetFullPath(session.StoreRoot)),
                    session.CatalogRoot, true) ||
                !AddPhysicalDirectoryChain(session, evidence, session.StoreRoot,
                    session.StoreRoot, true)) return false;

            // Keep this list aligned with CheckpointPublicationStore's
            // initialized-interval managed-directory validation. Only these
            // known managed children are included; arbitrary ancestors above
            // the captured catalog root are not assigned marker semantics.
            string[] storeManagedDirectories =
            {
                "heads", "committed", "orphans",
                CheckpointTransitionWitnessStore.ManagedDirectoryName,
                CheckpointRevisionIndexStore.ManagedDirectoryName,
                CheckpointHistoryStore.ManagedDirectoryName,
                CheckpointPublicationReservationStore.ManagedDirectoryName,
                CheckpointReplicaInstallStore.ManagedDirectoryName,
                ActorOperationIntervalLifecycleStore.ManagedDirectoryName,
                ActiveCampaignSelectionStore.ManagedDirectoryName
            };
            for (int i = 0; i < storeManagedDirectories.Length; i++)
                if (!AddPhysicalDirectoryChain(session, evidence,
                        Path.Combine(session.StoreRoot, storeManagedDirectories[i]),
                        session.StoreRoot, false)) return false;

            Paths paths = evidence.Paths;
            string[] intervalDirectories =
            {
                paths.CatalogDirectory,
                Path.Combine(session.CatalogRoot, ActiveCampaignSelectionStore.ManagedDirectoryName),
                Path.Combine(session.CatalogRoot, CatalogDirectoryName),
                ActorOperationIntervalLifecycleStore.LifecycleDirectoryPath(session.CatalogRoot),
                Path.Combine(session.StoreRoot, ActorOperationJournalStore.ManagedDirectoryName),
                Path.Combine(session.StoreRoot, ActorOperationIntervalLifecycleStore.ManagedDirectoryName),
                Path.GetDirectoryName(ActorOperationIntervalLifecycleStore.SeedPath(
                    session.StoreRoot, session.CampaignId, Guid.Parse("00000000000000000000000000000001"))),
                Path.GetDirectoryName(paths.CampaignDirectory),
                paths.CampaignDirectory,
                paths.BirthsDirectory,
                paths.BaseClaimsDirectory,
                paths.IntentsDirectory,
                paths.TransactionsDirectory,
                paths.CompletionsDirectory,
                paths.IntervalIntentsDirectory,
                paths.IntervalTransactionsDirectory,
                paths.IntervalCompletionsDirectory
            };
            for (int i = 0; i < intervalDirectories.Length; i++)
            {
                string path = intervalDirectories[i];
                if (string.IsNullOrEmpty(path)) continue;
                string trustedRoot = IsSameOrChildPath(session.StoreRoot, path)
                    ? session.StoreRoot : session.CatalogRoot;
                if (!AddPhysicalDirectoryChain(session, evidence, path,
                        trustedRoot, false)) return false;
            }

            if (!AddParentDirectoryChainsForPhysicalFiles(session, evidence,
                    evidence.Records) ||
                !AddParentDirectoryChainsForPhysicalFiles(session, evidence,
                    evidence.PendingRecords) ||
                !AddParentDirectoryChainsForPhysicalFiles(session, evidence,
                    evidence.RetiredDispositions)) return false;
            for (int i = 0; i < evidence.Digests.Count; i++)
                if (evidence.Digests[i] == null ||
                    !AddParentDirectoryChainForPhysicalFile(session, evidence,
                        evidence.Digests[i].Path)) return false;
            for (int i = 0; i < evidence.Checkpoints.Count; i++)
            {
                PhysicalCheckpoint checkpoint = evidence.Checkpoints[i];
                if (checkpoint == null ||
                    !AddParentDirectoryChainForPhysicalFile(session, evidence,
                        checkpoint.ContainerPath) ||
                    !AddParentDirectoryChainForPhysicalFile(session, evidence,
                        checkpoint.IndexPath) ||
                    !AddParentDirectoryChainForPhysicalFile(session, evidence,
                        checkpoint.WitnessPath)) return false;
            }
            for (int i = 0; i < evidence.AbsentPaths.Count; i++)
                if (!AddParentDirectoryChainForPhysicalFile(session, evidence,
                        evidence.AbsentPaths[i])) return false;

            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool AddParentDirectoryChainsForPhysicalFiles(WriterSession session,
            IntervalPhysicalEvidence evidence, IList<PhysicalRecord> records)
        {
            for (int i = 0; i < records.Count; i++)
                if (records[i] == null ||
                    !AddParentDirectoryChainForPhysicalFile(session, evidence,
                        records[i].Path)) return false;
            return true;
        }

        private static bool AddParentDirectoryChainForPhysicalFile(WriterSession session,
            IntervalPhysicalEvidence evidence, string path)
        {
            if (string.IsNullOrEmpty(path) ||
                !TryGetTrustedPhysicalRoot(session, path, out string trustedRoot)) return false;
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            return AddPhysicalDirectoryChain(session, evidence, directory,
                trustedRoot, true);
        }

        private static bool AddPhysicalDirectoryChain(WriterSession session,
            IntervalPhysicalEvidence evidence, string directory, string trustedRoot,
            bool requirePresent)
        {
            if (session == null || evidence == null || string.IsNullOrEmpty(directory) ||
                string.IsNullOrEmpty(trustedRoot)) return false;
            try
            {
                string full = Path.GetFullPath(directory);
                string root = Path.GetFullPath(trustedRoot);
                if (!IsSameOrChildPath(root, full)) return false;
                while (true)
                {
                    if (!AddPhysicalDirectory(session, evidence, full, root,
                            requirePresent)) return false;
                    if (SamePath(full, root)) return true;
                    DirectoryInfo parent = Directory.GetParent(full);
                    if (parent == null || !IsSameOrChildPath(root, parent.FullName)) return false;
                    full = parent.FullName;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool AddPhysicalDirectory(WriterSession session,
            IntervalPhysicalEvidence evidence, string path, string trustedRoot,
            bool requirePresent)
        {
            bool present = PhysicalPathExists(path);
            for (int i = 0; i < evidence.Directories.Count; i++)
            {
                PhysicalDirectory existing = evidence.Directories[i];
                if (!SamePath(existing.Path, path)) continue;
                if (!SamePath(existing.TrustedRoot, trustedRoot) ||
                    (requirePresent && !existing.WasPresent)) return false;
                return true;
            }
            if (requirePresent && !present) return false;
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence captured = null;
            if (present &&
                (!IsSafePhysicalPath(path, trustedRoot, true) ||
                 !CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                    path, out captured))) return false;
            evidence.Directories.Add(new PhysicalDirectory(path, trustedRoot,
                present, captured));
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RecheckPhysicalDirectoryMarkersWithCallbacks(
            WriterSession session, ActiveCampaignSelectionMutationLease lease,
            IntervalPhysicalEvidence evidence)
        {
            if (session == null || lease == null || evidence == null) return false;
            for (int i = 0; i < evidence.Directories.Count; i++)
            {
                PhysicalDirectory directory = evidence.Directories[i];
                if (directory == null) return false;
                if (!directory.WasPresent)
                {
                    if (PhysicalPathExists(directory.Path)) return false;
                    continue;
                }
                if (!IsSafePhysicalPath(directory.Path, directory.TrustedRoot, true) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                        directory.Path) ||
                    !lease.IsLeaseCustodyCurrent()) return false;
            }
            return true;
        }

        private static bool TryCaptureSelectedAnchor(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            IntervalPhysicalEvidence evidence,
            PhysicalCheckpoint currentHeadEvidence,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (lease.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall)
            {
                string path = CheckpointReplicaInstallStore.InstallRecordPath(
                    lease.StoreRoot, lease.SelectionAnchor);
                if (!TryReadBytes(session.Files, lease, path, lease.StoreRoot,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                        out byte[] recordBytes, out bool present, out failure) || !present ||
                    !lease.TryGetCapturedSelectionRecordBytes(out byte[] selectedBytes) ||
                    !ActiveCampaignSelectionCodec.TryDecode(selectedBytes,
                        out ActiveCampaignSelectionRecord selected) ||
                    !CheckpointReplicaInstallRecordCodec.TryDecode(recordBytes,
                        out CheckpointReplicaInstallRecord record) ||
                    record.StoreId != lease.StoreId ||
                    !record.Reference.Equals(lease.SelectionAnchor) ||
                    !ActorOperationIntervalCodec.BytesEqual(
                        ActorOperationIntervalCodec.Sha256(recordBytes),
                        selected.GetInstallDigest()) ||
                    !AddPhysicalRecord(evidence.Records, path, recordBytes,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize)) return false;
                evidence.Digests.Add(new PhysicalDigest(
                    CheckpointPublicationStore.CommittedPath(lease.StoreRoot,
                        lease.SelectionAnchor), record.ContainerLength,
                    record.GetContainerDigest(),
                    CheckpointReplicaInstallRecordCodec.MaximumContainerBytes));
                evidence.Digests.Add(new PhysicalDigest(
                    CheckpointTransitionWitnessStore.WitnessPath(lease.StoreRoot,
                        lease.SelectionAnchor), -1, record.GetWitnessDigest(),
                    CheckpointTransitionWitnessCodec.MaximumEncodedBytes));
                evidence.Digests.Add(new PhysicalDigest(
                    CheckpointRevisionIndexStore.GetPath(lease.StoreRoot,
                        lease.SelectionAnchor), -1, record.GetIndexDigest(),
                    CheckpointRevisionIndexStore.MaximumIndexBytesForReplica));
            }
            else if (lease.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit)
            {
                if (!CheckpointLocalCommitAnchorStore.TryReopenReadOnlyForInitializedIntervalUnderLease(
                        lease, out CheckpointLocalCommitAnchorStore.ReopenedAnchor localAnchor) ||
                    localAnchor == null)
                    return false;
                if (!CheckpointLocalCommitAnchorCodec.TryEncode(lease.StoreId,
                        lease.SelectionAnchor, localAnchor.EnrollmentSeedId,
                        localAnchor.GetEnrollmentSeedDigest(), out byte[] anchorBytes,
                        out byte[] anchorDigest) ||
                    !lease.TryGetCapturedSelectionRecordBytes(out byte[] capturedBytes) ||
                    !ActiveCampaignSelectionCodec.TryDecode(capturedBytes,
                        out ActiveCampaignSelectionRecord captured) ||
                    localAnchor.EnrollmentSeedId != captured.InitializationLifecycleId ||
                    !ActorOperationIntervalCodec.BytesEqual(anchorDigest,
                        captured.GetInstallDigest()))
                    return false;
                string localAnchorPath = CheckpointLocalCommitAnchorStore.AnchorPath(
                    lease.StoreRoot, lease.SelectionAnchor);
                if (!TryCaptureExactAdapterRecord(session, lease, evidence, localAnchorPath,
                        anchorBytes, CheckpointLocalCommitAnchorCodec.MaximumEncodedSize,
                        lease.StoreRoot, out failure)) return false;
            }
            else return false;

            if (!lease.SelectionAnchor.Equals(currentHeadEvidence.Reference))
            {
                if (!TryCaptureSelectedCheckpoint(session, lease,
                        out PhysicalCheckpoint selectedCheckpoint) ||
                    selectedCheckpoint == null ||
                    !selectedCheckpoint.Reference.Equals(lease.SelectionAnchor))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                evidence.Checkpoints.Add(selectedCheckpoint);
                if (!AddCheckpointMetadataRecords(evidence, selectedCheckpoint)) return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryCaptureSelectedCheckpoint(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            out PhysicalCheckpoint checkpoint)
        {
            checkpoint = null;
            if (session == null || lease == null || lease.SelectionAnchor == null) return false;
            string path = CheckpointPublicationStore.CommittedPath(lease.StoreRoot,
                lease.SelectionAnchor);
            var stagingFiles = new PublicationStagingFiles(session.Files);
            if (!CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                    stagingFiles, lease.SelectionAnchor,
                    out CheckpointStagedCandidate candidate, out _) || candidate == null)
                return false;
            try
            {
                if (!CheckpointRevisionIndexStore.TryOpenExactVerifiedUnderLease(
                        lease.StoreRoot, candidate, session.Files,
                        out CheckpointRevisionIndex index) ||
                    !CheckpointTransitionWitnessStore.TryOpenExactUnderLease(
                        lease.StoreRoot, candidate.Manifest, candidate.Reference,
                        session.Files, out CheckpointTransitionWitness witness) ||
                    !witness.MatchesChild(candidate.Manifest)) return false;
                return TryCreatePhysicalCheckpoint(lease.StoreRoot, candidate.Reference,
                    candidate.Manifest, index, witness, candidate.ContainerLength,
                    out checkpoint);
            }
            finally
            {
                try { candidate.Dispose(); }
                catch (Exception) { checkpoint = null; }
            }
        }

        private static bool TryCreatePhysicalCheckpoint(string root,
            CampaignRevisionReference reference, CheckpointManifest manifest,
            CheckpointRevisionIndex index, CheckpointTransitionWitness witness,
            long capturedContainerLength, out PhysicalCheckpoint checkpoint)
        {
            checkpoint = null;
            if (string.IsNullOrWhiteSpace(root) || reference == null || manifest == null ||
                index == null || witness == null || !reference.Equals(index.Reference) ||
                !witness.ChildReference.Equals(reference) ||
                !witness.MatchesChild(manifest) ||
                !CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !reference.Equals(manifestReference) ||
                !CheckpointManifestCodec.TryEncode(manifest,
                    out byte[] manifestBytes, out _) ||
                !TryEncodeCheckpointIndex(manifest, reference, index,
                    out byte[] indexBytes) ||
                !CheckpointTransitionWitnessCodec.TryEncode(witness,
                    out byte[] witnessBytes, out _)) return false;

            var lengths = new ulong[manifest.ComponentCount];
            var digests = new byte[manifest.ComponentCount][];
            ulong total = 0;
            for (int i = 0; i < manifest.ComponentCount; i++)
            {
                CheckpointComponentReference component = manifest.GetComponent(i);
                if (component == null || component.Blob == null) return false;
                lengths[i] = component.Blob.ByteLength;
                digests[i] = component.Blob.GetHash();
                if (digests[i] == null || digests[i].Length != ActorOperationIntervalCodec.DigestBytes ||
                    lengths[i] > CheckpointManifest.MaxTotalContentBytes - total) return false;
                total += lengths[i];
            }
            long computedLength;
            try
            {
                computedLength = checked((long)CheckpointStagingStore.HeaderBytes +
                    manifestBytes.Length + (long)total);
            }
            catch (Exception) { return false; }
            if (computedLength != capturedContainerLength ||
                computedLength > CheckpointReplicaInstallRecordCodec.MaximumContainerBytes)
                return false;

            checkpoint = new PhysicalCheckpoint
            {
                Root = root,
                ContainerPath = CheckpointPublicationStore.CommittedPath(root, reference),
                Reference = reference,
                ManifestBytes = manifestBytes,
                ComponentLengths = lengths,
                ComponentDigests = digests,
                ContainerLength = capturedContainerLength,
                IndexPath = CheckpointRevisionIndexStore.GetPath(root, reference),
                IndexBytes = indexBytes,
                WitnessPath = CheckpointTransitionWitnessStore.WitnessPath(root, reference),
                WitnessBytes = witnessBytes
            };
            return true;
        }

        private static bool TryEncodeCheckpointIndex(CheckpointManifest manifest,
            CampaignRevisionReference reference, CheckpointRevisionIndex index,
            out byte[] bytes)
        {
            bytes = null;
            if (manifest == null || reference == null || index == null ||
                !reference.Equals(index.Reference) ||
                manifest.CharacterCount < 1 ||
                manifest.CharacterCount > CheckpointManifest.MaxCharacters ||
                index.CharacterCount != manifest.CharacterCount ||
                !CampaignLineageCodec.TryEncodeReference(reference,
                    out byte[] referenceBytes, out _)) return false;
            int length = 5 + referenceBytes.Length + 2 +
                manifest.CharacterCount * CheckpointManifestCodec.CharacterBodyBytes;
            if (length > CheckpointRevisionIndexStore.MaximumIndexBytesForReplica) return false;
            var encoded = new byte[length];
            encoded[0] = (byte)'G';
            encoded[1] = (byte)'K';
            encoded[2] = (byte)'C';
            encoded[3] = (byte)'I';
            encoded[4] = 1;
            int offset = 5;
            Buffer.BlockCopy(referenceBytes, 0, encoded, offset, referenceBytes.Length);
            offset += referenceBytes.Length;
            WriteUInt16(encoded, ref offset, checked((ushort)manifest.CharacterCount));
            ulong priorActor = 0;
            for (int i = 0; i < manifest.CharacterCount; i++)
            {
                CheckpointCharacterReference expected = manifest.GetCharacter(i);
                CheckpointCharacterReference actual = index.GetCharacter(i);
                if (expected == null || actual == null || !expected.Equals(actual) ||
                    expected.SteamId <= priorActor || expected.State == null) return false;
                WriteUInt64(encoded, ref offset, expected.SteamId);
                WriteUInt64(encoded, ref offset, expected.Revision);
                WriteUInt16(encoded, ref offset, expected.State.FormatVersion);
                WriteUInt64(encoded, ref offset, expected.State.ByteLength);
                byte[] digest = expected.State.GetHash();
                if (digest.Length != ActorOperationIntervalCodec.DigestBytes) return false;
                Buffer.BlockCopy(digest, 0, encoded, offset, digest.Length);
                offset += digest.Length;
                priorActor = expected.SteamId;
            }
            if (offset != encoded.Length) return false;
            bytes = encoded;
            return true;
        }

        private static bool AddCheckpointMetadataRecords(IntervalPhysicalEvidence evidence,
            PhysicalCheckpoint checkpoint)
        {
            return evidence != null && checkpoint != null &&
                AddPhysicalRecord(evidence.Records, checkpoint.IndexPath,
                    checkpoint.IndexBytes,
                    CheckpointRevisionIndexStore.MaximumIndexBytesForReplica) &&
                AddPhysicalRecord(evidence.Records, checkpoint.WitnessPath,
                    checkpoint.WitnessBytes,
                    CheckpointTransitionWitnessCodec.MaximumEncodedBytes);
        }

        private static bool TryCaptureExactAdapterRecord(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            IntervalPhysicalEvidence evidence, string path, byte[] expectedBytes,
            int maximumBytes, string trustedRoot,
            out ActorOperationIntervalFailure failure)
        {
            if (!TryReadBytes(session.Files, lease, path, trustedRoot, maximumBytes,
                    out byte[] actual, out bool present, out failure) || !present ||
                !ActorOperationIntervalCodec.BytesEqual(actual, expectedBytes) ||
                !AddPhysicalRecord(evidence.Records, path, expectedBytes, maximumBytes))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool CaptureRetiredDisposition(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            string path, string trustedRoot, int maximumBytes,
            IntervalPhysicalEvidence evidence,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (EntityExists(session.Files, path))
            {
                if (!TryReadBytes(session.Files, lease, path, trustedRoot, maximumBytes,
                        out byte[] bytes, out bool present, out failure) || !present ||
                    !AddPhysicalRecord(evidence.RetiredDispositions, path,
                        bytes, maximumBytes)) return false;
            }
            else evidence.AbsentPaths.Add(path);
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool VerifyPhysicalEvidence(WriterSession session,
            IntervalPhysicalEvidence evidence)
        {
            // This final pass intentionally uses only direct BCL filesystem
            // reads after all publication adapters and callback-capable stream
            // disposal have completed. Its trust boundary is the managed local
            // files tree plus the held cooperative writer/catalog/store leases;
            // it does not claim protection against an unrelated same-user
            // process changing those paths after this call returns.
            if (session == null || evidence == null || evidence.Paths == null ||
                evidence.SelectionBytes == null || evidence.HeadBytes == null ||
                evidence.InitializationPendingNamespaces.Count !=
                    MaximumInitializationPendingNamespaces ||
                MaximumInitializationPendingFiles >
                    MaximumInitializationPendingNamespaces *
                        MaximumInitializationPendingFilesPerNamespace ||
                !IsSafePhysicalDirectory(session.CatalogRoot) ||
                !IsSafePhysicalDirectory(session.StoreRoot)) return false;

            for (int i = 0; i < evidence.Directories.Count; i++)
            {
                PhysicalDirectory directory = evidence.Directories[i];
                if (directory == null) return false;
                if (!directory.WasPresent)
                {
                    if (PhysicalPathExists(directory.Path)) return false;
                    continue;
                }
                if (directory.Evidence == null ||
                    !SamePath(directory.Path, directory.Evidence.Path) ||
                    !IsSafePhysicalPath(directory.Path, directory.TrustedRoot, true) ||
                    !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                        directory.Evidence)) return false;
            }

            for (int i = 0; i < evidence.Records.Count; i++)
            {
                PhysicalRecord record = evidence.Records[i];
                if (record == null || !VerifyPhysicalBytes(session, record.Path,
                        record.Bytes, record.MaximumBytes)) return false;
            }
            for (int i = 0; i < evidence.PendingRecords.Count; i++)
            {
                PhysicalRecord record = evidence.PendingRecords[i];
                if (record == null || !VerifyPhysicalBytes(session, record.Path,
                        record.Bytes, record.MaximumBytes)) return false;
            }
            for (int i = 0; i < evidence.RetiredDispositions.Count; i++)
            {
                PhysicalRecord record = evidence.RetiredDispositions[i];
                if (record == null || !VerifyPhysicalBytes(session, record.Path,
                        record.Bytes, record.MaximumBytes)) return false;
            }
            for (int i = 0; i < evidence.Checkpoints.Count; i++)
                if (!VerifyPhysicalCheckpoint(session, evidence.Checkpoints[i])) return false;
            for (int i = 0; i < evidence.AbsentPaths.Count; i++)
                if (PhysicalPathExists(evidence.AbsentPaths[i])) return false;

            if (!VerifyExactDirectoryInventory(session,
                    evidence.Paths.IntervalIntentsDirectory,
                    evidence.Records, evidence.PendingRecords) ||
                !VerifyExactDirectoryInventory(session,
                    evidence.Paths.IntervalTransactionsDirectory,
                    evidence.Records, evidence.PendingRecords) ||
                !VerifyExactDirectoryInventory(session,
                    evidence.Paths.IntervalCompletionsDirectory,
                    evidence.Records, evidence.PendingRecords) ||
                !VerifyCampaignAnchorPendingInventory(session, evidence) ||
                !VerifyNoPendingNamespace(session, evidence.Paths.Birth,
                    session.StoreRoot) ||
                !VerifyNoPendingNamespace(session, evidence.Paths.BaseClaim,
                    session.StoreRoot)) return false;
            for (int i = 0; i < evidence.InitializationPendingNamespaces.Count; i++)
            {
                Tuple<string, string> pendingNamespace =
                    evidence.InitializationPendingNamespaces[i];
                if (pendingNamespace == null ||
                    !VerifyNoPendingNamespace(session, pendingNamespace.Item1,
                        pendingNamespace.Item2)) return false;
            }

            for (int i = 0; i < evidence.Digests.Count; i++)
            {
                PhysicalDigest digest = evidence.Digests[i];
                if (digest == null || !VerifyPhysicalDigest(session, digest)) return false;
            }
            return true;
        }

        private static bool VerifyPhysicalCheckpoint(WriterSession session,
            PhysicalCheckpoint checkpoint)
        {
            if (session == null || checkpoint == null || checkpoint.Reference == null ||
                checkpoint.ManifestBytes == null || checkpoint.ComponentLengths == null ||
                checkpoint.ComponentDigests == null ||
                checkpoint.ComponentLengths.Length != checkpoint.ComponentDigests.Length ||
                !SamePath(checkpoint.Root, session.StoreRoot) ||
                !string.Equals(checkpoint.ContainerPath,
                    CheckpointPublicationStore.CommittedPath(session.StoreRoot,
                        checkpoint.Reference), PathComparison) ||
                !IsSafePhysicalPath(checkpoint.ContainerPath, session.StoreRoot, false)) return false;

            try
            {
                if (checkpoint.ManifestBytes.Length == 0 ||
                    checkpoint.ManifestBytes.Length > CheckpointManifestCodec.MaxPayloadBytes ||
                    checkpoint.ContainerLength < CheckpointStagingStore.HeaderBytes +
                        checkpoint.ManifestBytes.Length ||
                    !TryGetPhysicalLengthBeforeOpen(checkpoint.ContainerPath,
                        CheckpointStagingStore.HeaderBytes + checkpoint.ManifestBytes.Length,
                        checkpoint.ContainerLength, checkpoint.ContainerLength, out _))
                    return false;
                using (var stream = new FileStream(checkpoint.ContainerPath,
                           FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != checkpoint.ContainerLength ||
                        stream.Length < CheckpointStagingStore.HeaderBytes +
                            checkpoint.ManifestBytes.Length) return false;
                    byte[] header = new byte[CheckpointStagingStore.HeaderBytes];
                    if (!ReadPhysicalExactly(stream, header) || header[0] != (byte)'G' ||
                        header[1] != (byte)'K' || header[2] != (byte)'C' ||
                        header[3] != (byte)'S' || header[4] != CheckpointStagingStore.Version ||
                        (header[5] | (header[6] << 8)) != checkpoint.ManifestBytes.Length) return false;

                    byte[] manifestBytes = new byte[checkpoint.ManifestBytes.Length];
                    if (!ReadPhysicalExactly(stream, manifestBytes) ||
                        !ActorOperationIntervalCodec.BytesEqual(manifestBytes,
                            checkpoint.ManifestBytes) ||
                        !CheckpointManifestCodec.TryDecode(manifestBytes,
                            out CheckpointManifest manifest, out _) ||
                        !CheckpointManifestCodec.TryEncode(manifest,
                            out byte[] canonicalManifest, out _) ||
                        !ActorOperationIntervalCodec.BytesEqual(manifestBytes,
                            canonicalManifest) ||
                        !CheckpointManifestCodec.TryGetReference(manifest,
                            out CampaignRevisionReference actualReference, out _) ||
                        !actualReference.Equals(checkpoint.Reference) ||
                        manifest.ComponentCount != checkpoint.ComponentLengths.Length) return false;

                    ulong contentLength = 0;
                    for (int i = 0; i < manifest.ComponentCount; i++)
                    {
                        CheckpointComponentReference component = manifest.GetComponent(i);
                        if (component == null || component.Blob == null ||
                            component.Blob.ByteLength != checkpoint.ComponentLengths[i] ||
                            !ActorOperationIntervalCodec.BytesEqual(component.Blob.GetHash(),
                                checkpoint.ComponentDigests[i]) ||
                            checkpoint.ComponentLengths[i] >
                                CheckpointManifest.MaxTotalContentBytes - contentLength) return false;
                        contentLength += checkpoint.ComponentLengths[i];
                    }
                    long expectedLength = checked((long)CheckpointStagingStore.HeaderBytes +
                        manifestBytes.Length + (long)contentLength);
                    if (expectedLength != checkpoint.ContainerLength ||
                        expectedLength != stream.Length) return false;

                    byte[] buffer = new byte[64 * 1024];
                    for (int i = 0; i < manifest.ComponentCount; i++)
                    {
                        ulong remaining = checkpoint.ComponentLengths[i];
                        using (SHA256 algorithm = SHA256.Create())
                        {
                            while (remaining > 0)
                            {
                                int requested = (int)Math.Min((ulong)buffer.Length, remaining);
                                int read = stream.Read(buffer, 0, requested);
                                if (read <= 0 || read > requested) return false;
                                algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                                remaining -= (ulong)read;
                            }
                            algorithm.TransformFinalBlock(new byte[0], 0, 0);
                            if (!ActorOperationIntervalCodec.BytesEqual(algorithm.Hash,
                                    checkpoint.ComponentDigests[i])) return false;
                        }
                    }
                    return stream.Position == expectedLength && stream.ReadByte() == -1;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool ReadPhysicalExactly(Stream stream, byte[] bytes)
        {
            if (stream == null || bytes == null) return false;
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0 || read > bytes.Length - offset) return false;
                offset += read;
            }
            return true;
        }

        private static bool VerifyPhysicalBytes(WriterSession session, string path,
            byte[] expected, int maximumBytes)
        {
            if (session == null || expected == null || expected.Length == 0 ||
                expected.Length > maximumBytes ||
                !TryGetTrustedPhysicalRoot(session, path, out string trustedRoot) ||
                !IsSafePhysicalPath(path, trustedRoot, false)) return false;
            if (!TryGetPhysicalLengthBeforeOpen(path, expected.Length,
                    expected.Length, expected.Length, out _)) return false;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != expected.Length || stream.Length > maximumBytes)
                        return false;
                    var actual = new byte[expected.Length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int read = stream.Read(actual, offset, actual.Length - offset);
                        if (read <= 0 || read > actual.Length - offset) return false;
                        offset += read;
                    }
                    return stream.ReadByte() == -1 &&
                        ActorOperationIntervalCodec.BytesEqual(actual, expected);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool VerifyPhysicalDigest(WriterSession session,
            PhysicalDigest expected)
        {
            if (expected == null || expected.Digest == null ||
                expected.Digest.Length != ActorOperationIntervalCodec.DigestBytes ||
                expected.MaximumBytes <= 0 || expected.ExactLength < -1 ||
                expected.ExactLength > expected.MaximumBytes ||
                !TryGetTrustedPhysicalRoot(session, expected.Path,
                    out string trustedRoot) ||
                !IsSafePhysicalPath(expected.Path, trustedRoot, false)) return false;
            long minimumLength = expected.ExactLength >= 0 ? expected.ExactLength : 1;
            long maximumLength = expected.ExactLength >= 0
                ? expected.ExactLength : expected.MaximumBytes;
            if (minimumLength <= 0 ||
                !TryGetPhysicalLengthBeforeOpen(expected.Path, minimumLength,
                    maximumLength, expected.ExactLength, out _)) return false;
            try
            {
                using (var stream = new FileStream(expected.Path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    long length = stream.Length;
                    if (length < 0 || length > expected.MaximumBytes ||
                        expected.ExactLength >= 0 && length != expected.ExactLength)
                        return false;
                    using (SHA256 algorithm = SHA256.Create())
                        return ActorOperationIntervalCodec.BytesEqual(
                            algorithm.ComputeHash(stream), expected.Digest);
                }
            }
            catch (Exception) { return false; }
        }

        // The final evidence pass runs under the original cooperative writer and
        // selection leases. Reject zero-length and over-bound filesystem entries
        // from passive BCL metadata before opening them; in particular, a Unix
        // FIFO may report FileAttributes.Normal but has length zero. The caller
        // still checks the opened stream's exact length and content to catch a
        // change between metadata inspection and open. This is not a guarantee
        // against a hostile process replacing a path after the check.
        private static bool TryGetPhysicalLengthBeforeOpen(string path,
            long minimumLength, long maximumLength, long exactLength,
            out long observedLength)
        {
            observedLength = -1;
            if (string.IsNullOrEmpty(path) || minimumLength <= 0 ||
                maximumLength < minimumLength || exactLength < -1 ||
                exactLength >= 0 && (exactLength < minimumLength ||
                    exactLength > maximumLength)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                var info = new FileInfo(path);
                long length = info.Length;
                if (length < minimumLength || length > maximumLength ||
                    exactLength >= 0 && length != exactLength) return false;
                observedLength = length;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool VerifyExactDirectoryInventory(WriterSession session,
            string directory, IList<PhysicalRecord> records,
            IList<PhysicalRecord> pendingRecords)
        {
            var expectedNames = new HashSet<string>(StringComparer.Ordinal);
            AddDirectoryNames(expectedNames, directory, records);
            AddDirectoryNames(expectedNames, directory, pendingRecords);
            if (!IsSafePhysicalPath(directory, session.StoreRoot, true))
                return expectedNames.Count == 0 && !PhysicalPathExists(directory);
            int seenCount = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++seenCount > expectedNames.Count ||
                        !string.Equals(Path.GetDirectoryName(entry), directory,
                            PathComparison)) return false;
                    string name = Path.GetFileName(entry);
                    if (!expectedNames.Contains(name) || !seen.Add(name) ||
                        !IsSafePhysicalPath(entry, session.StoreRoot, false)) return false;
                }
                return seenCount == expectedNames.Count;
            }
            catch (DirectoryNotFoundException) { return expectedNames.Count == 0; }
            catch (Exception) { return false; }
        }

        private static void AddDirectoryNames(HashSet<string> names, string directory,
            IList<PhysicalRecord> records)
        {
            for (int i = 0; i < records.Count; i++)
            {
                string path = records[i].Path;
                if (string.Equals(Path.GetDirectoryName(path), directory, PathComparison))
                    names.Add(Path.GetFileName(path));
            }
        }

        private static bool VerifyCampaignAnchorPendingInventory(WriterSession session,
            IntervalPhysicalEvidence evidence)
        {
            string anchorPath = evidence.Paths.CatalogAnchor;
            string directory = Path.GetDirectoryName(anchorPath);
            string prefix = Path.GetFileName(anchorPath) + ".pending";
            var expected = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < evidence.PendingRecords.Count; i++)
            {
                string path = evidence.PendingRecords[i].Path;
                if (string.Equals(Path.GetDirectoryName(path), directory, PathComparison))
                    expected.Add(Path.GetFileName(path));
            }
            if (!IsSafePhysicalPath(directory, session.CatalogRoot, true)) return false;
            int count = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(
                             directory, prefix + "*"))
                {
                    if (++count > MaximumPendingEvidenceFiles ||
                        !string.Equals(Path.GetDirectoryName(entry), directory,
                            PathComparison)) return false;
                    string name = Path.GetFileName(entry);
                    if (!expected.Contains(name) || !seen.Add(name) ||
                        !IsSafePhysicalPath(entry, session.CatalogRoot, false)) return false;
                }
                return count == expected.Count;
            }
            catch (DirectoryNotFoundException) { return expected.Count == 0; }
            catch (Exception) { return false; }
        }

        private static bool VerifyNoPendingNamespace(WriterSession session,
            string canonicalPath, string trustedRoot)
        {
            string directory = Path.GetDirectoryName(canonicalPath);
            if (!IsSafePhysicalPath(directory, trustedRoot, true))
                return !PhysicalPathExists(directory);
            string pattern = Path.GetFileName(canonicalPath) + ".pending*";
            try
            {
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                           directory, pattern).GetEnumerator())
                    return !entries.MoveNext();
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception) { return false; }
        }

        private static bool TryGetTrustedPhysicalRoot(WriterSession session,
            string path, out string trustedRoot)
        {
            trustedRoot = null;
            if (session == null || string.IsNullOrEmpty(path)) return false;
            if (IsSameOrChildPath(session.StoreRoot, path))
                trustedRoot = session.StoreRoot;
            else if (IsSameOrChildPath(session.CatalogRoot, path))
                trustedRoot = session.CatalogRoot;
            return trustedRoot != null;
        }

        private static bool IsSafePhysicalPath(string path, string trustedRoot,
            bool directory)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(trustedRoot)) return false;
            try
            {
                string fullPath = Path.GetFullPath(path);
                string root = Path.GetFullPath(trustedRoot);
                if (!IsSameOrChildPath(root, fullPath)) return false;
                if (directory)
                {
                    if (!Directory.Exists(fullPath)) return false;
                    FileAttributes attributes = File.GetAttributes(fullPath);
                    if ((attributes & FileAttributes.Directory) == 0 ||
                        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        return false;
                }
                else
                {
                    if (!File.Exists(fullPath)) return false;
                    FileAttributes attributes = File.GetAttributes(fullPath);
                    if ((attributes & FileAttributes.Directory) != 0 ||
                        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        return false;
                }
                DirectoryInfo cursor = new DirectoryInfo(directory
                    ? fullPath : Path.GetDirectoryName(fullPath));
                while (cursor != null && IsSameOrChildPath(root, cursor.FullName))
                {
                    if (Directory.Exists(cursor.FullName))
                    {
                        FileAttributes attributes = File.GetAttributes(cursor.FullName);
                        if ((attributes & FileAttributes.Directory) == 0 ||
                            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                            return false;
                    }
                    if (SamePath(cursor.FullName, root)) break;
                    cursor = cursor.Parent;
                }
                return cursor != null && SamePath(cursor.FullName, root) &&
                    Directory.Exists(root);
            }
            catch (Exception) { return false; }
        }

        private static bool IsSafePhysicalDirectory(string path)
            => IsSafePhysicalPath(path, path, true);

        private static bool PhysicalPathExists(string path)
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

        private static bool AddPhysicalRecord(IList<PhysicalRecord> records,
            string path, byte[] bytes, int maximumBytes)
        {
            if (records == null || string.IsNullOrEmpty(path) || bytes == null ||
                bytes.Length == 0 || bytes.Length > maximumBytes) return false;
            for (int i = 0; i < records.Count; i++)
                if (SamePath(records[i].Path, path))
                    return ActorOperationIntervalCodec.BytesEqual(records[i].Bytes, bytes);
            records.Add(new PhysicalRecord(path, bytes, maximumBytes));
            return true;
        }

        private static string SelectionRecordPath(string catalogRoot, Guid campaignId)
            => Path.Combine(Path.Combine(catalogRoot,
                ActiveCampaignSelectionStore.ManagedDirectoryName),
                campaignId.ToString("N") + ".selection");

        private static bool TryReadOptionalPhysicalExpectation(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            string path, string trustedRoot, int maximumBytes, out byte[] bytes,
            out bool present, out ActorOperationIntervalFailure failure)
        {
            bytes = null;
            present = EntityExists(session.Files, path);
            if (!present)
            {
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            return TryReadBytes(session.Files, lease, path, trustedRoot, maximumBytes,
                out bytes, out present, out failure) && present;
        }

        private static bool TryReadHistory(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, Paths paths,
            ActorOperationIntervalBirth birth, ActorOperationIntervalCatalogAnchor activeAnchor,
            bool allowCurrentCompletionMissing,
            out ActorOperationIntervalSnapshot latest, out byte[] activeAnchorBytes,
            out List<byte[]> anchorHistoryBytes,
            out List<PhysicalRecord> historyRecords,
            out List<PhysicalRecord> historyPendingRecords,
            out ActorOperationIntervalFailure failure)
        {
            latest = null;
            activeAnchorBytes = null;
            anchorHistoryBytes = null;
            historyRecords = new List<PhysicalRecord>();
            historyPendingRecords = new List<PhysicalRecord>();
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (!TryReadBytes(session.Files, selectionLease, AnchorPath(paths),
                    session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                    out activeAnchorBytes, out bool anchorPresent, out failure) || !anchorPresent ||
                !ActorOperationIntervalCodec.TryDecodeCatalogAnchor(activeAnchorBytes,
                    out ActorOperationIntervalCatalogAnchor decodedAnchor) ||
                !decodedAnchor.ExactlyEquals(activeAnchor)) return false;

            // Every accepted intent contributes at most one add, one exact
            // child-set close, one Started transition, and one provisional
            // terminal transition. Replays are no-ops and do not allocate a
            // new sequence. Reject hostile sequence values before iterating or
            // issuing sequence-derived storage reads.
            ulong maximumSequence = 1UL + (ulong)birth.MaximumIntents * 4UL;
            if (activeAnchor.SnapshotSequence == 0 ||
                activeAnchor.SnapshotSequence > maximumSequence)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }

            if (!ActorOperationIntervalSnapshot.TryCreate(birth.IntervalId, Guid.Empty, 1,
                    ActorOperationIntervalBirth.Digest(birth), new byte[32],
                    ActorOperationJournal.CreateEmpty(),
                    new ActorOperationIntervalChildBudget[0],
                    out latest) ||
                !ValidateSnapshotContents(birth, latest) ||
                !ActorOperationIntervalCatalogAnchor.TryCreate(birth, latest,
                    Guid.Empty, out ActorOperationIntervalCatalogAnchor priorAnchor) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(priorAnchor,
                    out byte[] previousAnchorBytes) ||
                EntityExists(session.Files, CompletionPath(paths, 1)))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            anchorHistoryBytes = new List<byte[]>
            {
                (byte[])previousAnchorBytes.Clone()
            };

            if (activeAnchor.SnapshotSequence == 1)
            {
                if (!priorAnchor.ExactlyEquals(activeAnchor))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }

            for (ulong sequence = 2; sequence <= activeAnchor.SnapshotSequence; sequence++)
            {
                if (!TryReadTransaction(session, selectionLease, paths, sequence,
                        out ActorOperationIntervalMutationTransaction transaction) ||
                    transaction.Sequence != sequence ||
                    !ValidateNextTransaction(session, selectionLease, paths,
                        new ActorOperationIntervalState(birth, latest, priorAnchor),
                        previousAnchorBytes, transaction,
                        out ActorOperationIntervalSnapshot nextSnapshot,
                        out ActorOperationIntervalCatalogAnchor nextAnchor,
                        out byte[] nextAnchorBytes, out failure))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }

                if (!ActorOperationIntervalCodec.TryEncodeTransaction(transaction,
                        out byte[] expectedTransaction))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                historyRecords.Add(new PhysicalRecord(TransactionPath(paths, sequence),
                    expectedTransaction, ActorOperationIntervalCodec.MaximumTransitionRecordBytes));
                if (!TryValidateFilePendingAgainstExpected(session, selectionLease,
                        TransactionPath(paths, sequence), expectedTransaction,
                        session.StoreRoot,
                        ActorOperationIntervalCodec.MaximumTransitionRecordBytes,
                        out List<PendingEvidence> transactionPending, out failure)) return false;
                for (int pendingIndex = 0; pendingIndex < transactionPending.Count; pendingIndex++)
                {
                    if (!ActorOperationIntervalCodec.BytesEqual(
                            transactionPending[pendingIndex].Bytes, expectedTransaction))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    historyPendingRecords.Add(new PhysicalRecord(
                        transactionPending[pendingIndex].Path,
                        transactionPending[pendingIndex].Bytes,
                        ActorOperationIntervalCodec.MaximumTransitionRecordBytes));
                }

                string completionPath = CompletionPath(paths, sequence);
                if (!ActorOperationIntervalCodec.TryEncodeCompletion(transaction,
                        out byte[] expectedCompletion))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (!EntityExists(session.Files, completionPath))
                {
                    if (!(allowCurrentCompletionMissing &&
                        sequence == activeAnchor.SnapshotSequence))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                }
                else if (!TryVerifyExactFile(session, selectionLease, completionPath, expectedCompletion,
                             session.StoreRoot,
                             ActorOperationIntervalCodec.MaximumCompletionRecordBytes,
                             out failure))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (!TryValidateFilePendingAgainstExpected(session, selectionLease, completionPath,
                        expectedCompletion, session.StoreRoot,
                        ActorOperationIntervalCodec.MaximumCompletionRecordBytes,
                        out List<PendingEvidence> completionPending, out failure)) return false;
                for (int pendingIndex = 0; pendingIndex < completionPending.Count; pendingIndex++)
                {
                    if (!ActorOperationIntervalCodec.BytesEqual(
                            completionPending[pendingIndex].Bytes, expectedCompletion))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    historyPendingRecords.Add(new PhysicalRecord(
                        completionPending[pendingIndex].Path,
                        completionPending[pendingIndex].Bytes,
                        ActorOperationIntervalCodec.MaximumCompletionRecordBytes));
                }
                if (EntityExists(session.Files, completionPath))
                    historyRecords.Add(new PhysicalRecord(completionPath, expectedCompletion,
                        ActorOperationIntervalCodec.MaximumCompletionRecordBytes));
                latest = nextSnapshot;
                priorAnchor = nextAnchor;
                previousAnchorBytes = nextAnchorBytes;
                anchorHistoryBytes.Add((byte[])nextAnchorBytes.Clone());
            }

            if (!ValidateSnapshotContents(birth, latest) ||
                !priorAnchor.ExactlyEquals(activeAnchor) ||
                !ActorOperationIntervalCodec.BytesEqual(activeAnchor.GetSnapshotDigest(),
                    ActorOperationIntervalSnapshot.Digest(latest)) ||
                activeAnchor.SnapshotSequence != latest.Sequence ||
                activeAnchor.TransactionId != latest.TransactionId)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryVerifyBaseDescriptors(
            ActiveCampaignSelectionMutationLease selectionLease,
            ActorOperationIntervalBirth birth,
            out PhysicalCheckpoint currentHeadEvidence,
            out ActorOperationIntervalFailure failure)
        {
            currentHeadEvidence = null;
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (!selectionLease.TryOpenCurrentSnapshotForInitializedInterval(
                    out CheckpointCommittedSnapshot committed) ||
                committed == null) return false;
            using (committed)
            {
                CheckpointManifest manifest = committed.Manifest;
                if (!committed.Reference.Equals(birth.BaseHead) ||
                    manifest.ActivePlayerCount != birth.EligibleActorCount ||
                    birth.EligibleActorCount > CheckpointManifest.MaxActivePlayers ||
                    birth.CharacterCount > CheckpointManifest.MaxActivePlayers)
                    return false;
                for (int i = 0; i < birth.EligibleActorCount; i++)
                {
                    ulong actor = birth.GetEligibleActor(i);
                    if (manifest.GetActivePlayer(i) != actor ||
                        !manifest.TryGetCharacter(actor, out CheckpointCharacterReference character) ||
                        !ActorOperationIntervalCharacterDescriptor.TryFromCheckpointCharacter(
                            character, out ActorOperationIntervalCharacterDescriptor actual) ||
                        !actual.ExactlyEquals(birth.GetCharacter(i))) return false;
                }
                if (!TryCreatePhysicalCheckpoint(selectionLease.StoreRoot,
                        committed.Reference, manifest, committed.RevisionIndex,
                        committed.TransitionWitness, committed.ContainerLength,
                        out currentHeadEvidence))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (!selectionLease.IsCurrentForInitializedInterval())
                {
                    currentHeadEvidence = null;
                    failure = ActorOperationIntervalFailure.SelectionChanged;
                    return false;
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
        }

        private static bool ValidateConcreteLease(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.WriterBusy;
            if (session == null || !session.IsOpen) return false;
            failure = ActorOperationIntervalFailure.SelectionChanged;
            if (lease == null || !ReferenceEquals(lease.Files, session.Files) ||
                lease.CampaignId != session.CampaignId || lease.StoreId != session.StoreId ||
                !SamePath(lease.CatalogRoot, session.CatalogRoot) ||
                !SamePath(lease.StoreRoot, session.StoreRoot) ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    lease.StoreRoot, out string catalog, out Guid selectedStore) ||
                selectedStore != session.StoreId || !SamePath(catalog, session.CatalogRoot) ||
                !lease.IsCurrentForInitializedInterval()) return false;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool MatchesSelection(ActorOperationIntervalBirth birth,
            ActiveCampaignSelectionMutationLease lease)
        {
            byte[] digest = ActorOperationIntervalCodec.DigestSelectionBinding(
                lease.CampaignId, lease.StoreId, lease.SelectionGeneration,
                lease.SelectionAnchor, lease.AnchorKind);
            return birth.CampaignId == lease.CampaignId && birth.StoreId == lease.StoreId &&
                birth.SelectionGeneration == lease.SelectionGeneration &&
                birth.SelectionAnchor.Equals(lease.SelectionAnchor) &&
                birth.SelectionAnchorKind == lease.AnchorKind && digest != null &&
                ActorOperationIntervalCodec.BytesEqual(digest,
                    birth.GetSelectionAnchorDigest());
        }

        private static bool ValidateSnapshotContents(ActorOperationIntervalBirth birth,
            ActorOperationIntervalSnapshot snapshot)
        {
            ActorOperationJournal journal = snapshot.Journal;
            if (journal == null || journal.Count > birth.MaximumIntents) return false;
            int payload = 0;
            for (int i = 0; i < journal.Count; i++)
            {
                ActorOperationIntent intent = journal.GetIntent(i);
                if (intent == null || intent.Key == null ||
                    intent.Key.OriginCampaignId != birth.CampaignId ||
                    !birth.IsEligibleActor(intent.Key.ActorSteamId) ||
                    !intent.BaseHead.Equals(birth.BaseHead) ||
                    !birth.TryGetCharacter(intent.Key.ActorSteamId,
                        out ActorOperationIntervalCharacterDescriptor descriptor) ||
                    intent.ExpectedCharacterRevision != descriptor.Revision ||
                    intent.PayloadLength > birth.MaximumAggregatePayloadBytes - payload)
                    return false;
                payload += intent.PayloadLength;
                for (int actorIndex = 0; actorIndex < intent.AffectedActorCount; actorIndex++)
                    if (!birth.IsEligibleActor(intent.GetAffectedActor(actorIndex))) return false;
            }

            if (payload > birth.MaximumAggregatePayloadBytes ||
                snapshot.ChildBudgetCount > birth.MaximumIntents) return false;
            for (int i = 0; i < snapshot.ChildBudgetCount; i++)
            {
                ActorOperationIntervalChildBudget budget = snapshot.GetChildBudget(i);
                if (budget == null || budget.RootKey == null ||
                    budget.RootKey.OriginCampaignId != birth.CampaignId ||
                    !birth.IsEligibleActor(budget.RootKey.ActorSteamId) ||
                    journal.GetIntent(budget.RootKey) == null) return false;
                byte[] digest = ActorOperationIntervalCodec.ComputeChildSetDigest(journal,
                    budget.RootKey, out ushort count, out uint bytes);
                if (digest == null || count != budget.DescendantCount ||
                    bytes != budget.DescendantPayloadBytes ||
                    count > birth.MaximumDescendants ||
                    !ActorOperationIntervalCodec.BytesEqual(digest,
                        budget.GetDescendantDigest())) return false;
            }

            for (int i = 0; i < journal.Count; i++)
            {
                ActorOperationIntent intent = journal.GetIntent(i);
                if (!journal.TryGetProgress(intent.Key, out ActorOperationProgress progress)) return false;
            if (progress.State == ActorOperationProgressState.Started ||
                    progress.State == ActorOperationProgressState.AppliedProvisional ||
                    progress.State == ActorOperationProgressState.Uncertain)
                {
                    if (!snapshot.TryGetChildBudget(intent.Key,
                            out ActorOperationIntervalChildBudget budget)) return false;
                    byte[] digest = ActorOperationIntervalCodec.ComputeChildSetDigest(journal,
                        intent.Key, out ushort count, out uint bytes);
                    if (digest == null || count != budget.DescendantCount ||
                        bytes != budget.DescendantPayloadBytes ||
                        !ActorOperationIntervalCodec.BytesEqual(digest,
                            budget.GetDescendantDigest())) return false;
                }
            }
            return true;
        }

        private static bool HasUnanchoredTail(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, Paths paths,
            ActorOperationIntervalSnapshot activeSnapshot,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.None;
            ulong activeSequence = activeSnapshot.Sequence;
            if (activeSequence == ulong.MaxValue) return true;
            string transaction = TransactionPath(paths, activeSequence + 1UL);
            if (EntityExists(session.Files, transaction))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return true;
            }
            if (ContainsUnexpectedFiles(session, selectionLease,
                    paths.IntervalTransactionsDirectory,
                    ".txn", activeSequence) ||
                ContainsUnexpectedFiles(session, selectionLease,
                    paths.IntervalCompletionsDirectory,
                    ".complete", activeSequence) ||
                !IntentFilesMatch(session, selectionLease, paths, activeSnapshot))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return true;
            }
            return false;
        }

        private static bool IntentFilesMatch(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, Paths paths,
            ActorOperationIntervalSnapshot currentSnapshot)
        {
            if (currentSnapshot == null) return false;
            if (!session.Files.DirectoryExists(paths.IntervalIntentsDirectory))
                return currentSnapshot.Journal.Count == 0 &&
                    !EntityExists(session.Files, paths.IntervalIntentsDirectory);
            if (!TryValidateExistingPathReadOnly(paths.IntervalIntentsDirectory,
                    session.StoreRoot, selectionLease)) return false;
            try
            {
                string[] entries = session.Files.ListFiles(paths.IntervalIntentsDirectory);
                if (entries == null || entries.Length != currentSnapshot.Journal.Count) return false;
                for (int i = 0; i < currentSnapshot.Journal.Count; i++)
                    if (!EntityExists(session.Files, IntentPath(paths,
                            currentSnapshot.Journal.GetIntent(i).Key))) return false;
                for (int i = 0; i < entries.Length; i++)
                {
                    string name = entries[i];
                    string path = Path.Combine(paths.IntervalIntentsDirectory, name);
                    if (!IsSafeRegularFile(path) || !TryValidateExistingPathReadOnly(
                            Path.GetDirectoryName(path), session.StoreRoot, selectionLease)) return false;
                    bool expected = false;
                    for (int j = 0; j < currentSnapshot.Journal.Count; j++)
                        expected |= string.Equals(name,
                            Path.GetFileName(IntentPath(paths,
                                currentSnapshot.Journal.GetIntent(j).Key)),
                            StringComparison.Ordinal);
                    if (!expected) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool ContainsUnexpectedFiles(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            string directory, string suffix, ulong maximumSequence)
        {
            ICheckpointPublicationFiles files = session?.Files;
            if (session == null || selectionLease == null) return true;
            if (!files.DirectoryExists(directory)) return EntityExists(files, directory);
            if (!TryValidateExistingPathReadOnly(directory, session.StoreRoot,
                    selectionLease)) return true;
            try
            {
                string[] entries = files.ListFiles(directory);
                if (entries == null) return true;
                for (int i = 0; i < entries.Length; i++)
                {
                string path = entries[i];
                string name = Path.GetFileName(path);
                    if (string.Equals(suffix, ".complete", StringComparison.Ordinal) ||
                        string.Equals(suffix, ".txn", StringComparison.Ordinal))
                    {
                        string pendingSuffix = suffix + ".pending-";
                        int pendingMarker = name.IndexOf(pendingSuffix,
                            StringComparison.Ordinal);
                        if (pendingMarker >= 0)
                        {
                            string pendingSequence = name.Substring(0, pendingMarker);
                            string pendingGuid = name.Substring(pendingMarker +
                                pendingSuffix.Length);
                            if (pendingSequence.Length != 20 ||
                                !ulong.TryParse(pendingSequence, NumberStyles.None,
                                    CultureInfo.InvariantCulture, out ulong pendingValue) ||
                                pendingValue == 0 || pendingValue > maximumSequence ||
                                !string.Equals(SequenceName(pendingValue), pendingSequence,
                                    StringComparison.Ordinal) ||
                                !Guid.TryParseExact(pendingGuid, "N", out _)) return true;
                            continue;
                        }
                    }
                    string expected = suffix;
                    if (!name.EndsWith(expected, StringComparison.Ordinal)) return true;
                    string number = name.Substring(0, name.Length - expected.Length);
                    if (number.Length != 20 || !ulong.TryParse(number,
                            NumberStyles.None, CultureInfo.InvariantCulture, out ulong sequence) ||
                        sequence == 0 || sequence > maximumSequence ||
                        !string.Equals(SequenceName(sequence), number, StringComparison.Ordinal)) return true;
                }
                return false;
            }
            catch (Exception) { return true; }
        }

        private static bool TryMutate(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, ulong expectedSequence,
            ActorOperationIntervalMutationKind kind, ActorOperationIntent suppliedIntent,
            ActorOperationKey key, out ActorOperationIntervalMutationOutcome outcome,
            out ActorOperationIntervalFailure failure)
        {
            outcome = ActorOperationIntervalMutationOutcome.None;
            if (!session.IsOpen)
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            object originalWriter = session.CaptureWriterIdentityForBoundary();
            if (!TryOpenFinishedCore(session, selectionLease, originalWriter,
                    false, false, out ActorOperationIntervalState current, out failure)) return false;
            if (current.Snapshot.Sequence != expectedSequence)
            {
                failure = ActorOperationIntervalFailure.ConflictingState;
                return false;
            }

            ActorOperationJournal journal = current.Snapshot.Journal;
            ActorOperationIntervalChildBudget[] budgets = CopyBudgets(current.Snapshot);
            ActorOperationKey operationKey = key;
            ActorOperationProgressState expectedState = ActorOperationProgressState.Prepared;
            ActorOperationProgressState nextState = ActorOperationProgressState.Prepared;
            ActorOperationIntervalSnapshot nextSnapshot = null;
            ActorOperationIntervalMutationKind committedKind = kind;

            if (kind == ActorOperationIntervalMutationKind.AddPrepared)
            {
                if (suppliedIntent == null || suppliedIntent.Key == null)
                {
                    failure = ActorOperationIntervalFailure.InvalidOperation;
                    return false;
                }
                operationKey = suppliedIntent.Key;
                ActorOperationIntent existing = journal.GetIntent(operationKey);
                if (existing != null)
                {
                    if (!existing.Matches(suppliedIntent))
                    {
                        failure = ActorOperationIntervalFailure.ConflictingState;
                        return false;
                    }
                    outcome = ActorOperationIntervalMutationOutcome.AlreadyRecorded;
                    failure = ActorOperationIntervalFailure.None;
                    if (!FinishAlreadyRecorded(session, selectionLease, originalWriter,
                            current, kind, operationKey, suppliedIntent, out failure))
                    {
                        outcome = ActorOperationIntervalMutationOutcome.None;
                        return false;
                    }
                    return true;
                }
                if (!IntentMatchesBirth(current.Birth, suppliedIntent) ||
                    HasClosedAncestor(current.Snapshot, suppliedIntent.Parent))
                {
                    failure = ActorOperationIntervalFailure.InvalidOperation;
                    return false;
                }
                if (!journal.TryAddPrepared(suppliedIntent, out journal,
                        out DurableOperationFailure journalFailure))
                {
                    failure = journalFailure == DurableOperationFailure.TooManyBytes ||
                        journalFailure == DurableOperationFailure.TooManyRecords
                        ? ActorOperationIntervalFailure.CapacityExceeded
                        : ActorOperationIntervalFailure.InvalidOperation;
                    return false;
                }
                expectedState = ActorOperationProgressState.Prepared;
                nextState = ActorOperationProgressState.Prepared;
            }
            else if (!TryGetKeyProgress(journal, key, out ActorOperationProgress oldProgress,
                         out failure)) return false;
            else
            {
                expectedState = oldProgress.State;
                switch (kind)
                {
                    case ActorOperationIntervalMutationKind.CloseDescendants:
                        if (oldProgress.State != ActorOperationProgressState.Prepared)
                        {
                            failure = ActorOperationIntervalFailure.ConflictingState;
                            return false;
                        }
                        if (current.Snapshot.TryGetChildBudget(key,
                                out ActorOperationIntervalChildBudget existingBudget))
                        {
                            outcome = ActorOperationIntervalMutationOutcome.AlreadyRecorded;
                            failure = ActorOperationIntervalFailure.None;
                            if (!FinishAlreadyRecorded(session, selectionLease, originalWriter,
                                    current, kind, operationKey, suppliedIntent, out failure))
                            {
                                outcome = ActorOperationIntervalMutationOutcome.None;
                                return false;
                            }
                            return true;
                        }
                        byte[] childDigest = ActorOperationIntervalCodec.ComputeChildSetDigest(
                            journal, key, out ushort descendants, out uint descendantPayload);
                        if (childDigest == null || descendants > current.Birth.MaximumDescendants ||
                            !ActorOperationIntervalChildBudget.TryCreate(key, descendants,
                                descendantPayload, childDigest,
                                out ActorOperationIntervalChildBudget newBudget))
                        {
                            failure = ActorOperationIntervalFailure.CapacityExceeded;
                            return false;
                        }
                        budgets = InsertBudget(budgets, newBudget);
                        nextState = ActorOperationProgressState.Prepared;
                        break;
                    case ActorOperationIntervalMutationKind.MarkStarted:
                        if (oldProgress.State == ActorOperationProgressState.Started &&
                            LastTransactionMatches(session, selectionLease, current, kind, key,
                                ActorOperationProgressState.Prepared,
                                ActorOperationProgressState.Started))
                        {
                            outcome = ActorOperationIntervalMutationOutcome.AlreadyRecorded;
                            failure = ActorOperationIntervalFailure.None;
                            if (!FinishAlreadyRecorded(session, selectionLease, originalWriter,
                                    current, kind, operationKey, suppliedIntent, out failure))
                            {
                                outcome = ActorOperationIntervalMutationOutcome.None;
                                return false;
                            }
                            return true;
                        }
                        if (oldProgress.State != ActorOperationProgressState.Prepared ||
                            !current.Snapshot.TryGetChildBudget(key,
                                out ActorOperationIntervalChildBudget closedBudget) ||
                            !BudgetMatches(journal, closedBudget, current.Birth.MaximumDescendants))
                        {
                            failure = ActorOperationIntervalFailure.ConflictingState;
                            return false;
                        }
                        nextState = ActorOperationProgressState.Started;
                        if (!journal.TryTransition(key, expectedState, nextState,
                                out journal, out _))
                        {
                            failure = ActorOperationIntervalFailure.ConflictingState;
                            return false;
                        }
                        break;
                    case ActorOperationIntervalMutationKind.RecordApplied:
                    case ActorOperationIntervalMutationKind.RecordUncertain:
                    case ActorOperationIntervalMutationKind.RejectPrepared:
                        nextState = kind == ActorOperationIntervalMutationKind.RecordApplied
                            ? ActorOperationProgressState.AppliedProvisional
                            : kind == ActorOperationIntervalMutationKind.RecordUncertain
                                ? ActorOperationProgressState.Uncertain
                                : ActorOperationProgressState.RejectedProvisional;
                        if (oldProgress.State == nextState && LastTransactionMatches(session,
                                selectionLease,
                                current, kind, key, ExpectedFor(kind), nextState))
                        {
                            outcome = ActorOperationIntervalMutationOutcome.AlreadyRecorded;
                            failure = ActorOperationIntervalFailure.None;
                            if (!FinishAlreadyRecorded(session, selectionLease, originalWriter,
                                    current, kind, operationKey, suppliedIntent, out failure))
                            {
                                outcome = ActorOperationIntervalMutationOutcome.None;
                                return false;
                            }
                            return true;
                        }
                        if (oldProgress.State != ExpectedFor(kind) ||
                            kind == ActorOperationIntervalMutationKind.RejectPrepared &&
                                oldProgress.State != ActorOperationProgressState.Prepared ||
                            kind == ActorOperationIntervalMutationKind.RecordUncertain &&
                                oldProgress.State != ActorOperationProgressState.Started)
                        {
                            failure = ActorOperationIntervalFailure.ConflictingState;
                            return false;
                        }
                        if (!journal.TryTransition(key, expectedState, nextState,
                                out journal, out _))
                        {
                            failure = ActorOperationIntervalFailure.ConflictingState;
                            return false;
                        }
                        break;
                    default:
                        failure = ActorOperationIntervalFailure.InvalidOperation;
                        return false;
                }
            }

            ActorOperationIntervalSnapshot transient = BuildTransientSnapshot(current,
                journal, budgets);
            if (operationKey == null || transient == null)
            {
                failure = ActorOperationIntervalFailure.InvalidOperation;
                return false;
            }
            if (!ValidateSnapshotContents(current.Birth, transient))
            {
                failure = GetAggregatePayloadBytes(journal) >
                    current.Birth.MaximumAggregatePayloadBytes
                    ? ActorOperationIntervalFailure.CapacityExceeded
                    : ActorOperationIntervalFailure.InvalidOperation;
                return false;
            }
            if (!TryPersistMutation(session, selectionLease, current,
                    committedKind, operationKey, expectedState, nextState,
                    journal, budgets, out nextSnapshot, out failure)) return false;
            if (!TryOpenFinishedCore(session, selectionLease, originalWriter,
                    false, false, out ActorOperationIntervalState verified, out failure) ||
                verified == null || nextSnapshot == null ||
                verified.Snapshot.Sequence != nextSnapshot.Sequence ||
                !ActorOperationIntervalCodec.BytesEqual(
                    ActorOperationIntervalSnapshot.Digest(verified.Snapshot),
                    ActorOperationIntervalSnapshot.Digest(nextSnapshot)) ||
                !ActorOperationIntervalCodec.BytesEqual(
                    ActorOperationIntervalBirth.Digest(verified.Birth),
                    ActorOperationIntervalBirth.Digest(current.Birth)))
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            outcome = ActorOperationIntervalMutationOutcome.Persisted;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static ActorOperationIntervalSnapshot BuildTransientSnapshot(
            ActorOperationIntervalState current, ActorOperationJournal journal,
            ActorOperationIntervalChildBudget[] budgets)
            => ActorOperationIntervalSnapshot.TryCreate(current.Birth.IntervalId,
                current.Snapshot.TransactionId, current.Snapshot.Sequence,
                ActorOperationIntervalBirth.Digest(current.Birth),
                current.Snapshot.GetPreviousSnapshotDigest(), journal, budgets,
                out ActorOperationIntervalSnapshot value) ? value : null;

        private static bool StateExactlyEquals(ActorOperationIntervalState expected,
            ActorOperationIntervalState actual)
        {
            if (expected == null || actual == null || expected.Birth == null ||
                actual.Birth == null || expected.Snapshot == null || actual.Snapshot == null ||
                expected.Anchor == null || actual.Anchor == null ||
                !ActorOperationIntervalCodec.TryEncodeBirth(expected.Birth,
                    out byte[] expectedBirth) ||
                !ActorOperationIntervalCodec.TryEncodeBirth(actual.Birth,
                    out byte[] actualBirth) ||
                !ActorOperationIntervalCodec.BytesEqual(expectedBirth, actualBirth) ||
                !ActorOperationIntervalCodec.TryEncodeSnapshot(expected.Snapshot,
                    out byte[] expectedSnapshot) ||
                !ActorOperationIntervalCodec.TryEncodeSnapshot(actual.Snapshot,
                    out byte[] actualSnapshot) ||
                !ActorOperationIntervalCodec.BytesEqual(expectedSnapshot, actualSnapshot) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(expected.Anchor,
                    out byte[] expectedAnchor) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(actual.Anchor,
                    out byte[] actualAnchor) ||
                !ActorOperationIntervalCodec.BytesEqual(expectedAnchor, actualAnchor) ||
                expected.AnchorHistoryBytes == null || actual.AnchorHistoryBytes == null ||
                expected.AnchorHistoryBytes.Count != actual.AnchorHistoryBytes.Count) return false;
            for (int i = 0; i < expected.AnchorHistoryBytes.Count; i++)
                if (!ActorOperationIntervalCodec.BytesEqual(
                        expected.AnchorHistoryBytes[i], actual.AnchorHistoryBytes[i])) return false;
            return true;
        }

        private static uint GetAggregatePayloadBytes(ActorOperationJournal journal)
        {
            uint total = 0;
            if (journal == null) return uint.MaxValue;
            for (int i = 0; i < journal.Count; i++)
            {
                int length = journal.GetIntent(i).PayloadLength;
                if (length < 0 || (uint)length > uint.MaxValue - total)
                    return uint.MaxValue;
                total += (uint)length;
            }
            return total;
        }

        private static bool TryPersistMutation(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            ActorOperationIntervalState current, ActorOperationIntervalMutationKind kind,
            ActorOperationKey key, ActorOperationProgressState expectedState,
            ActorOperationProgressState nextState, ActorOperationJournal journal,
            ActorOperationIntervalChildBudget[] budgets,
            out ActorOperationIntervalSnapshot nextSnapshot,
            out ActorOperationIntervalFailure failure)
        {
            nextSnapshot = null;
            failure = ActorOperationIntervalFailure.StorageFailure;
            ulong maximumSequence = 1UL + (ulong)current.Birth.MaximumIntents * 4UL;
            if (current.Snapshot.Sequence >= maximumSequence ||
                current.Snapshot.Sequence == ulong.MaxValue)
            {
                failure = ActorOperationIntervalFailure.CapacityExceeded;
                return false;
            }
            ulong sequence = current.Snapshot.Sequence + 1UL;
            Guid transactionId = Guid.NewGuid();
            if (!ActorOperationIntervalSnapshot.TryCreate(current.Birth.IntervalId,
                    transactionId, sequence, ActorOperationIntervalBirth.Digest(current.Birth),
                    ActorOperationIntervalSnapshot.Digest(current.Snapshot), journal, budgets,
                    out ActorOperationIntervalSnapshot proposed) ||
                !ActorOperationIntervalCodec.TryEncodeSnapshot(proposed,
                    out byte[] snapshotBytes) ||
                !ActorOperationIntervalCatalogAnchor.TryCreate(current.Birth, proposed,
                    transactionId, out ActorOperationIntervalCatalogAnchor nextAnchor) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(nextAnchor,
                    out byte[] nextAnchorBytes) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(current.Anchor,
                    out byte[] currentAnchorBytes))
            {
                failure = ActorOperationIntervalFailure.InvalidSnapshot;
                return false;
            }
            byte[] snapshotDigest = ActorOperationIntervalCodec.Sha256(snapshotBytes);
            byte[] anchorDigest = ActorOperationIntervalCodec.Sha256(nextAnchorBytes);
            if (!ActorOperationIntervalMutationTransaction.TryCreate(transactionId,
                    current.Birth.IntervalId, sequence,
                    current.Anchor.GetSnapshotDigest(),
                    ActorOperationIntervalCodec.Sha256(currentAnchorBytes),
                    snapshotDigest, anchorDigest, kind, key,
                    expectedState, nextState,
                    out ActorOperationIntervalMutationTransaction transaction) ||
                !ActorOperationIntervalCodec.TryEncodeTransaction(transaction,
                    out byte[] transactionBytes))
            {
                failure = ActorOperationIntervalFailure.InvalidOperation;
                return false;
            }

            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, current.Birth.IntervalId, current.Birth.BaseHead);
            if (!EnsureMutationDirectories(session, paths, selectionLease, out failure)) return false;
            string transactionPath = TransactionPath(paths, sequence);
            string completionPath = CompletionPath(paths, sequence);
            string intentPath = IntentPath(paths, key);
            if (EntityExists(session.Files, transactionPath) ||
                EntityExists(session.Files, completionPath))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            byte[] intentBytes = null;
            if (kind == ActorOperationIntervalMutationKind.AddPrepared)
            {
                if (EntityExists(session.Files, intentPath) ||
                    !ActorOperationIntervalCodec.TryEncodeIntent(
                        proposed.Journal.GetIntent(key), out intentBytes) ||
                    !TryWriteImmutable(intentPath, intentBytes,
                        session, selectionLease, out failure))
                {
                    if (failure == ActorOperationIntervalFailure.None)
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            }
            else if (!EntityExists(session.Files, intentPath))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            else if (!ActorOperationIntervalCodec.TryEncodeIntent(
                    proposed.Journal.GetIntent(key), out intentBytes))
            {
                failure = ActorOperationIntervalFailure.InvalidOperation;
                return false;
            }
            if (!TryWriteImmutable(transactionPath, transactionBytes,
                    session, selectionLease, out failure)) return false;

            if (!TryVerifyIntervalIdentityAndAnchor(session, selectionLease,
                    current.Birth, currentAnchorBytes, out failure) ||
                !TryVerifyExactFile(session, selectionLease, transactionPath, transactionBytes,
                    session.StoreRoot, MaximumRecordBytes, out failure) ||
                !TryVerifyExactFile(session, selectionLease, intentPath, intentBytes,
                    session.StoreRoot, ActorOperationIntervalCodec.MaximumIntentRecordBytes,
                    out failure)) return false;

            var allowedAnchors = new List<byte[]>(current.AnchorHistoryBytes);
            allowedAnchors.Add(nextAnchorBytes);
            if (!TryValidateAnchorPendingAgainstHistory(session, selectionLease,
                    AnchorPath(paths), allowedAnchors, out failure) ||
                !TryReplaceAnchor(AnchorPath(paths), currentAnchorBytes,
                    nextAnchorBytes, allowedAnchors, session,
                    selectionLease, out failure) ||
                !ActorOperationIntervalCodec.TryEncodeCompletion(transaction,
                    out byte[] completionBytes) ||
                !TryWriteImmutable(completionPath, completionBytes,
                    session, selectionLease, out failure)) return false;
            nextSnapshot = proposed;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool EnsureMutationDirectories(WriterSession session, Paths paths,
            ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            string[] directories = { paths.CampaignDirectory, paths.IntentsDirectory,
                paths.TransactionsDirectory, paths.CompletionsDirectory,
                paths.IntervalIntentsDirectory, paths.IntervalTransactionsDirectory,
                paths.IntervalCompletionsDirectory };
            for (int i = 0; i < directories.Length; i++)
            {
                string directory = directories[i];
                if (!session.Files.DirectoryExists(directory))
                {
                    if (session.Files.FileExists(directory))
                    {
                        failure = ActorOperationIntervalFailure.PathRejected;
                        return false;
                    }
                    string parent = Path.GetDirectoryName(directory);
                    if (parent == null || !session.Files.DirectoryExists(parent) ||
                        !IsSafeDirectory(parent))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    try { session.Files.CreateDirectory(directory); }
                    catch (Exception)
                    {
                        failure = ActorOperationIntervalFailure.StorageFailure;
                        return false;
                    }
                }
                if (!IsSafeDirectory(directory))
                {
                    failure = ActorOperationIntervalFailure.PathRejected;
                    return false;
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool ValidateNextTransaction(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, Paths paths,
            ActorOperationIntervalState current, byte[] currentAnchorBytes,
            ActorOperationIntervalMutationTransaction transaction,
            out ActorOperationIntervalSnapshot nextSnapshot,
            out ActorOperationIntervalCatalogAnchor nextAnchor,
            out byte[] nextAnchorBytes, out ActorOperationIntervalFailure failure)
        {
            nextSnapshot = null;
            nextAnchor = null;
            nextAnchorBytes = null;
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (transaction == null ||
                transaction.IntervalId != current.Birth.IntervalId ||
                transaction.Sequence != current.Snapshot.Sequence + 1UL ||
                !ActorOperationIntervalCodec.BytesEqual(
                    transaction.GetPreviousSnapshotDigest(),
                    ActorOperationIntervalSnapshot.Digest(current.Snapshot)) ||
                !ActorOperationIntervalCodec.BytesEqual(
                    transaction.GetPreviousCatalogAnchorDigest(),
                    ActorOperationIntervalCodec.Sha256(currentAnchorBytes))) return false;

            ActorOperationJournal journal = current.Snapshot.Journal;
            ActorOperationIntervalChildBudget[] budgets = CopyBudgets(current.Snapshot);
            if (transaction.Kind == ActorOperationIntervalMutationKind.AddPrepared)
            {
                if (transaction.ExpectedState != ActorOperationProgressState.Prepared ||
                    transaction.NextState != ActorOperationProgressState.Prepared ||
                    journal.GetIntent(transaction.Key) != null ||
                    !TryReadRecord(session.Files, selectionLease,
                        IntentPath(paths, transaction.Key),
                        session.StoreRoot,
                        ActorOperationIntervalCodec.MaximumIntentRecordBytes,
                        ActorOperationIntervalCodec.TryDecodeIntent,
                        out ActorOperationIntent intent, out bool intentPresent, out failure) ||
                    !intentPresent || intent == null || !intent.Key.Equals(transaction.Key) ||
                    !IntentMatchesBirth(current.Birth, intent) ||
                    HasClosedAncestor(current.Snapshot, intent.Parent) ||
                    !journal.TryAddPrepared(intent, out journal, out _))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            }
            else if (transaction.Kind == ActorOperationIntervalMutationKind.CloseDescendants)
            {
                if (!TryGetKeyProgress(journal, transaction.Key,
                        out ActorOperationProgress oldProgress, out _) ||
                    oldProgress.State != ActorOperationProgressState.Prepared ||
                    current.Snapshot.TryGetChildBudget(transaction.Key, out _) ||
                    transaction.ExpectedState != ActorOperationProgressState.Prepared ||
                    transaction.NextState != ActorOperationProgressState.Prepared)
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                byte[] digest = ActorOperationIntervalCodec.ComputeChildSetDigest(journal,
                    transaction.Key, out ushort descendants, out uint payloadBytes);
                if (digest == null || descendants > current.Birth.MaximumDescendants ||
                    !ActorOperationIntervalChildBudget.TryCreate(transaction.Key,
                        descendants, payloadBytes, digest,
                        out ActorOperationIntervalChildBudget budget))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                budgets = InsertBudget(budgets, budget);
            }
            else
            {
                if (!TryGetKeyProgress(journal, transaction.Key,
                        out ActorOperationProgress oldProgress, out _) ||
                    oldProgress.State != transaction.ExpectedState ||
                    !journal.TryTransition(transaction.Key, transaction.ExpectedState,
                        transaction.NextState, out journal, out _))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            }

            if (!ActorOperationIntervalSnapshot.TryCreate(current.Birth.IntervalId,
                    transaction.TransactionId, transaction.Sequence,
                    ActorOperationIntervalBirth.Digest(current.Birth),
                    ActorOperationIntervalSnapshot.Digest(current.Snapshot),
                    journal, budgets, out nextSnapshot) ||
                !ActorOperationIntervalCodec.BytesEqual(
                    transaction.GetNextSnapshotDigest(),
                    ActorOperationIntervalSnapshot.Digest(nextSnapshot)) ||
                !ActorOperationIntervalCatalogAnchor.TryCreate(current.Birth, nextSnapshot,
                    transaction.TransactionId, out nextAnchor) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(nextAnchor,
                    out nextAnchorBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(
                    transaction.GetNextCatalogAnchorDigest(),
                    ActorOperationIntervalCodec.Sha256(nextAnchorBytes))) return false;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool ValidateTransactionEffect(
            ActorOperationIntervalSnapshot prior,
            ActorOperationIntervalSnapshot next,
            ActorOperationIntervalMutationTransaction transaction)
        {
            if (prior == null || next == null || transaction == null ||
                prior.IntervalId != next.IntervalId || next.Sequence != prior.Sequence + 1UL ||
                transaction.Sequence != next.Sequence ||
                transaction.IntervalId != next.IntervalId ||
                !ActorOperationIntervalCodec.BytesEqual(next.GetBirthDigest(),
                    prior.GetBirthDigest())) return false;
            ActorOperationIntent oldIntent = prior.Journal.GetIntent(transaction.Key);
            ActorOperationIntent newIntent = next.Journal.GetIntent(transaction.Key);
            switch (transaction.Kind)
            {
                case ActorOperationIntervalMutationKind.AddPrepared:
                    return oldIntent == null && newIntent != null &&
                        next.Journal.TryGetProgress(transaction.Key, out ActorOperationProgress added) &&
                        added.State == ActorOperationProgressState.Prepared && added.Sequence == 1 &&
                        transaction.ExpectedState == ActorOperationProgressState.Prepared &&
                        transaction.NextState == ActorOperationProgressState.Prepared &&
                        SameJournalExceptIntent(prior.Journal, next.Journal, transaction.Key) &&
                        SameBudgets(prior, next);
                case ActorOperationIntervalMutationKind.CloseDescendants:
                    return oldIntent != null && newIntent != null && oldIntent.Matches(newIntent) &&
                        SameProgress(prior.Journal, next.Journal, transaction.Key) &&
                        AddedOnlyBudget(prior, next, transaction.Key) &&
                        transaction.ExpectedState == ActorOperationProgressState.Prepared &&
                        transaction.NextState == ActorOperationProgressState.Prepared;
                default:
                    return oldIntent != null && newIntent != null && oldIntent.Matches(newIntent) &&
                        SameBudgets(prior, next) &&
                        IsOnlyProgressChange(prior.Journal, next.Journal, transaction.Key,
                            transaction.ExpectedState, transaction.NextState);
            }
        }

        private static bool SameJournalExceptIntent(ActorOperationJournal left,
            ActorOperationJournal right, ActorOperationKey key)
        {
            if (right.Count != left.Count + 1) return false;
            for (int i = 0; i < left.Count; i++)
            {
                ActorOperationIntent oldIntent = left.GetIntent(i);
                ActorOperationIntent newIntent = right.GetIntent(oldIntent.Key);
                if (newIntent == null || !oldIntent.Matches(newIntent) ||
                    !SameProgress(left, right, oldIntent.Key)) return false;
            }
            return right.GetIntent(key) != null;
        }

        private static bool IsOnlyProgressChange(ActorOperationJournal prior,
            ActorOperationJournal next, ActorOperationKey key,
            ActorOperationProgressState expected, ActorOperationProgressState desired)
        {
            if (prior.Count != next.Count || !prior.TryGetProgress(key, out ActorOperationProgress oldValue) ||
                !next.TryGetProgress(key, out ActorOperationProgress newValue) ||
                oldValue.State != expected || newValue.State != desired ||
                newValue.Sequence != oldValue.Sequence + 1U) return false;
            for (int i = 0; i < prior.Count; i++)
            {
                ActorOperationIntent oldIntent = prior.GetIntent(i);
                ActorOperationIntent newIntent = next.GetIntent(oldIntent.Key);
                if (newIntent == null || !oldIntent.Matches(newIntent)) return false;
                if (oldIntent.Key.Equals(key)) continue;
                if (!SameProgress(prior, next, oldIntent.Key)) return false;
            }
            return true;
        }

        private static bool SameProgress(ActorOperationJournal left,
            ActorOperationJournal right, ActorOperationKey key)
            => left.TryGetProgress(key, out ActorOperationProgress a) &&
                right.TryGetProgress(key, out ActorOperationProgress b) &&
                a.State == b.State && a.Sequence == b.Sequence;

        private static bool SameBudgets(ActorOperationIntervalSnapshot left,
            ActorOperationIntervalSnapshot right)
        {
            if (left.ChildBudgetCount != right.ChildBudgetCount) return false;
            for (int i = 0; i < left.ChildBudgetCount; i++)
                if (!left.GetChildBudget(i).ExactlyEquals(right.GetChildBudget(i))) return false;
            return true;
        }

        private static bool AddedOnlyBudget(ActorOperationIntervalSnapshot left,
            ActorOperationIntervalSnapshot right, ActorOperationKey key)
        {
            if (right.ChildBudgetCount != left.ChildBudgetCount + 1 ||
                right.Journal.Count != left.Journal.Count) return false;
            if (!right.TryGetChildBudget(key, out ActorOperationIntervalChildBudget added)) return false;
            for (int i = 0; i < left.ChildBudgetCount; i++)
                if (!right.TryGetChildBudget(left.GetChildBudget(i).RootKey,
                        out ActorOperationIntervalChildBudget same) ||
                    !same.ExactlyEquals(left.GetChildBudget(i))) return false;
            for (int i = 0; i < left.Journal.Count; i++)
                if (!left.Journal.GetIntent(i).Matches(right.Journal.GetIntent(
                        left.Journal.GetIntent(i).Key)) ||
                    !SameProgress(left.Journal, right.Journal, left.Journal.GetIntent(i).Key))
                    return false;
            return added.RootKey.Equals(key);
        }

        private static bool TryGetKeyProgress(ActorOperationJournal journal,
            ActorOperationKey key, out ActorOperationProgress progress,
            out ActorOperationIntervalFailure failure)
        {
            progress = default(ActorOperationProgress);
            if (key == null || journal.GetIntent(key) == null ||
                !journal.TryGetProgress(key, out progress))
            {
                failure = ActorOperationIntervalFailure.InvalidOperation;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool IntentMatchesBirth(ActorOperationIntervalBirth birth,
            ActorOperationIntent intent)
        {
            if (birth == null || intent == null || intent.Key == null ||
                intent.Key.OriginCampaignId != birth.CampaignId ||
                !birth.IsEligibleActor(intent.Key.ActorSteamId) ||
                !intent.BaseHead.Equals(birth.BaseHead) ||
                !birth.TryGetCharacter(intent.Key.ActorSteamId,
                    out ActorOperationIntervalCharacterDescriptor descriptor) ||
                intent.ExpectedCharacterRevision != descriptor.Revision) return false;
            for (int i = 0; i < intent.AffectedActorCount; i++)
                if (!birth.IsEligibleActor(intent.GetAffectedActor(i))) return false;
            return true;
        }

        private static bool HasClosedAncestor(ActorOperationIntervalSnapshot snapshot,
            ActorOperationKey parent)
        {
            ActorOperationKey current = parent;
            int remaining = snapshot.Journal.Count;
            while (current != null && remaining-- > 0)
            {
                if (snapshot.TryGetChildBudget(current, out _)) return true;
                ActorOperationIntent intent = snapshot.Journal.GetIntent(current);
                if (intent == null) return true;
                current = intent.Parent;
            }
            return current != null;
        }

        private static bool BudgetMatches(ActorOperationJournal journal,
            ActorOperationIntervalChildBudget budget, ushort maximumDescendants)
        {
            if (budget == null) return false;
            byte[] digest = ActorOperationIntervalCodec.ComputeChildSetDigest(journal,
                budget.RootKey, out ushort count, out uint bytes);
            return digest != null && count == budget.DescendantCount &&
                bytes == budget.DescendantPayloadBytes && count <= maximumDescendants &&
                ActorOperationIntervalCodec.BytesEqual(digest,
                    budget.GetDescendantDigest());
        }

        private static ActorOperationIntervalChildBudget[] CopyBudgets(
            ActorOperationIntervalSnapshot snapshot)
        {
            var copy = new ActorOperationIntervalChildBudget[snapshot.ChildBudgetCount];
            for (int i = 0; i < copy.Length; i++) copy[i] = snapshot.GetChildBudget(i);
            return copy;
        }

        private static ActorOperationIntervalChildBudget[] InsertBudget(
            ActorOperationIntervalChildBudget[] current,
            ActorOperationIntervalChildBudget added)
        {
            var values = new ActorOperationIntervalChildBudget[current.Length + 1];
            int insert = 0;
            while (insert < current.Length &&
                   current[insert].RootKey.CompareTo(added.RootKey) < 0) insert++;
            Array.Copy(current, 0, values, 0, insert);
            values[insert] = added;
            Array.Copy(current, insert, values, insert + 1, current.Length - insert);
            return values;
        }

        private static ActorOperationProgressState ExpectedFor(
            ActorOperationIntervalMutationKind kind)
            => kind == ActorOperationIntervalMutationKind.RejectPrepared
                ? ActorOperationProgressState.Prepared : ActorOperationProgressState.Started;

        private static bool LastTransactionMatches(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            ActorOperationIntervalState state, ActorOperationIntervalMutationKind kind,
            ActorOperationKey key, ActorOperationProgressState expected,
            ActorOperationProgressState next)
        {
            if (state.Snapshot.Sequence <= 1) return false;
            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, state.Birth.IntervalId, state.Birth.BaseHead);
            return TryReadTransaction(session, selectionLease, paths, state.Snapshot.Sequence,
                    out ActorOperationIntervalMutationTransaction transaction) &&
                transaction.Kind == kind && transaction.Key.Equals(key) &&
                transaction.ExpectedState == expected && transaction.NextState == next;
        }

        private static bool TryReadTransaction(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, Paths paths,
            ulong sequence, out ActorOperationIntervalMutationTransaction transaction)
            => TryReadRecord(session.Files, selectionLease, TransactionPath(paths, sequence),
                session.StoreRoot,
                ActorOperationIntervalCodec.MaximumBaseClaimBytes,
                ActorOperationIntervalCodec.TryDecodeTransaction, out transaction,
                out bool present, out _) && present;

        private static bool TryReadRecord<T>(ICheckpointPublicationFiles files,
            ActiveCampaignSelectionMutationLease selectionLease,
            string path, string trustedRoot, int maximumBytes, TryDecode<T> decode, out T value,
            out bool present, out ActorOperationIntervalFailure failure) where T : class
        {
            value = null;
            if (!TryReadBytes(files, selectionLease, path, trustedRoot, maximumBytes, out byte[] bytes,
                    out present, out failure)) return false;
            if (!present)
            {
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            if (!decode(bytes, out value) || value == null)
            {
                failure = ActorOperationIntervalFailure.CorruptRecord;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private delegate bool TryDecode<T>(byte[] bytes, out T value) where T : class;

        private static bool TryReadBytes(ICheckpointPublicationFiles files,
            ActiveCampaignSelectionMutationLease selectionLease,
            string path, string trustedRoot, int maximumBytes, out byte[] bytes, out bool present,
            out ActorOperationIntervalFailure failure)
        {
            bytes = null;
            present = false;
            failure = ActorOperationIntervalFailure.PathRejected;
            if (files == null || string.IsNullOrEmpty(path)) return false;
            bool file = false;
            bool directory = false;
            try
            {
                file = files.FileExists(path);
                directory = files.DirectoryExists(path);
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
            present = file || directory;
            if (!present)
            {
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            if (directory || !file || !IsSafeRegularFile(path) ||
                !TryValidateExistingPathReadOnly(Path.GetDirectoryName(path), trustedRoot,
                    selectionLease)) return false;
            try
            {
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length < 0 || stream.Length > maximumBytes)
                    {
                        failure = ActorOperationIntervalFailure.CorruptRecord;
                        return false;
                    }
                    byte[] value = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < value.Length)
                    {
                        int read = stream.Read(value, offset, value.Length - offset);
                        if (read <= 0 || read > value.Length - offset)
                        {
                            failure = ActorOperationIntervalFailure.CorruptRecord;
                            return false;
                        }
                        offset += read;
                    }
                    if (stream.ReadByte() != -1)
                    {
                        failure = ActorOperationIntervalFailure.CorruptRecord;
                        return false;
                    }
                    bytes = value;
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryWriteImmutable(string path, byte[] bytes,
            WriterSession session, ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.StorageFailure;
            if (bytes == null || bytes.Length == 0 ||
                EntityExists(session.Files, path) ||
                !TryValidateExistingPath(Path.GetDirectoryName(path),
                    session.StoreRoot))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!TryReadFilePendingEvidence(path, session.StoreRoot, MaximumRecordBytes,
                    session, lease,
                    out List<PendingEvidence> pending, out failure) || pending.Count != 0)
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            string temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Stream stream = session.Files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite)
                        throw new IOException("Interval storage requires a writable exclusive stream.");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                    session.Files.FlushToDisk(stream);
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
                if (EntityExists(session.Files, path))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                session.Files.Move(temporary, path);
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
                if (!TryReadBytes(session.Files, lease, path, session.StoreRoot, MaximumRecordBytes,
                        out byte[] reopened, out bool present, out failure) || !present ||
                    !ActorOperationIntervalCodec.BytesEqual(reopened, bytes))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                // Keep the temporary name on ambiguous move/sync outcomes. It
                // remains evidence and prevents a future caller from inferring
                // an empty initialized state.
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryReaffirmCompletionMarker(string path, byte[] expectedBytes,
            WriterSession session, ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            return TryReaffirmRecord(path, expectedBytes,
                ActorOperationIntervalCodec.MaximumCompletionRecordBytes,
                session.StoreRoot, session, lease, out failure);
        }

        private static bool TryReaffirmRecord(string path, byte[] expectedBytes,
            int maximumBytes, string trustedRoot, WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure, bool requireCanonical = false,
            bool initializationNamespace = false)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            object originalWriter = session?.CaptureWriterIdentityForBoundary();
            if (string.IsNullOrEmpty(path) || expectedBytes == null || expectedBytes.Length == 0 ||
                session == null || lease == null || originalWriter == null ||
                expectedBytes.Length > maximumBytes ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !TryValidateExistingPath(Path.GetDirectoryName(path), trustedRoot)) return false;

            try
            {
                bool canonicalPresent = EntityExists(session.Files, path);
                if (requireCanonical && !canonicalPresent)
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (canonicalPresent && !TryVerifyExactFile(session, lease, path, expectedBytes,
                        trustedRoot, maximumBytes, out failure))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                // A sibling left by a write that never finished can never become this
                // record. Move it aside instead of refusing every later start on it.
                QuarantineTornPendingSiblings(session.Files, session.StoreRoot, path,
                    expectedBytes, maximumBytes, abandonedAttempt: false);
                if (!TryReadFilePendingEvidence(path, trustedRoot, maximumBytes, session, lease,
                        out List<PendingEvidence> pending, out failure)) return false;
                for (int i = 0; i < pending.Count; i++)
                    if (!ActorOperationIntervalCodec.BytesEqual(pending[i].Bytes, expectedBytes))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                if (initializationNamespace && pending.Count >
                        MaximumInitializationPendingFilesPerNamespace ||
                    pending.Count >= MaximumPendingEvidenceFiles)
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;

                // A single exact temporary can be the only surviving result of a
                // failed pre-replacement recovery. Re-flush its exact bytes through
                // a fresh writable sibling before consuming the retained name.
                if (initializationNamespace && pending.Count == 1)
                {
                    if (!TryRedurableInitializationPending(path, pending[0].Path,
                            expectedBytes, maximumBytes, trustedRoot, session, lease,
                            originalWriter, out failure)) return false;

                    bool currentlyPresent = EntityExists(session.Files, path);
                    if (requireCanonical && !currentlyPresent ||
                        canonicalPresent != currentlyPresent ||
                        currentlyPresent && !TryVerifyExactFile(session, lease, path,
                            expectedBytes, trustedRoot, maximumBytes, out failure))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    if (!FenceOriginalWriterAndSelection(session, lease, originalWriter,
                            out failure)) return false;
                    if (currentlyPresent) session.Files.Replace(pending[0].Path, path);
                    else session.Files.Move(pending[0].Path, path);
                    bool pendingInstalledExactly = TryVerifyExactFile(session, lease,
                        path, expectedBytes, trustedRoot, maximumBytes, out failure);
                    if (!CheckWriterSelectionDuringMutation(session, lease, out failure))
                        return false;
                    if (!pendingInstalledExactly)
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    failure = ActorOperationIntervalFailure.None;
                    return true;
                }

                string temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
                using (Stream stream = session.Files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite)
                        throw new IOException("Interval recovery requires an exclusive writable stream.");
                    stream.Write(expectedBytes, 0, expectedBytes.Length);
                    stream.Flush();
                    session.Files.FlushToDisk(stream);
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;

                // The name may have changed in a file callback while the
                // replacement bytes were flushed. Compare again immediately
                // before the atomic name operation; never overwrite conflict.
                bool finalPresent = EntityExists(session.Files, path);
                if (requireCanonical && !finalPresent ||
                    canonicalPresent != finalPresent ||
                    finalPresent && !TryVerifyExactFile(session, lease, path, expectedBytes,
                        trustedRoot, maximumBytes, out failure))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                // TryVerifyExactFile and EntityExists may invoke adapter callbacks.
                // This passive fence names the original writer/selection leases
                // and is the last operation before the canonical name changes.
                if (!FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure)) return false;
                if (finalPresent) session.Files.Replace(temporary, path);
                else session.Files.Move(temporary, path);
                bool installedExactly = TryVerifyExactFile(session, lease, path,
                    expectedBytes, trustedRoot, maximumBytes, out failure);
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure))
                    return false;
                if (!installedExactly)
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryRedurableInitializationPending(string canonicalPath,
            string retainedPath, byte[] expectedBytes, int maximumBytes,
            string trustedRoot, WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.StorageFailure;
            string durableTemporary = canonicalPath + ".pending-" +
                Guid.NewGuid().ToString("N");
            ICheckpointPublicationFiles files = session?.Files;
            try
            {
                if (files == null || session == null || lease == null ||
                    originalWriter == null) return false;
                bool custodyAfterFlush = false;
                using (Stream stream = files.CreateNew(durableTemporary))
                {
                    if (stream == null || !stream.CanWrite)
                        throw new IOException("Interval recovery requires an exclusive writable stream.");
                    custodyAfterFlush = FenceOriginalWriterAndSelection(session, lease,
                        originalWriter, out failure);
                    if (custodyAfterFlush)
                    {
                        stream.Write(expectedBytes, 0, expectedBytes.Length);
                        stream.Flush();
                        files.FlushToDisk(stream);
                        custodyAfterFlush = FenceOriginalWriterAndSelection(session, lease,
                            originalWriter, out failure);
                    }
                }
                if (!custodyAfterFlush ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure)) return false;

                if (!TryVerifyExactFile(session, lease, durableTemporary, expectedBytes,
                        trustedRoot, maximumBytes, out failure) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure) ||
                    !TryVerifyExactFile(session, lease, retainedPath, expectedBytes,
                        trustedRoot, maximumBytes, out failure) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure)) return false;

                files.Replace(durableTemporary, retainedPath);
                if (!FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure) ||
                    !TryVerifyExactFile(session, lease, retainedPath, expectedBytes,
                        trustedRoot, maximumBytes, out failure) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out failure)) return false;
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                TryDeleteExactRedurableInitializationCopy(files, durableTemporary,
                    retainedPath, expectedBytes, maximumBytes, trustedRoot,
                    session, lease, originalWriter);
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static void TryDeleteExactRedurableInitializationCopy(
            ICheckpointPublicationFiles files, string temporary, string retained,
            byte[] expectedBytes, int maximumBytes, string trustedRoot,
            WriterSession session, ActiveCampaignSelectionMutationLease lease,
            object originalWriter)
        {
            try
            {
                if (files == null || session == null || lease == null ||
                    originalWriter == null ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out _) ||
                    !TryVerifyExactFile(session, lease, temporary, expectedBytes,
                        trustedRoot, maximumBytes, out _) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out _) ||
                    !TryVerifyExactFile(session, lease, retained, expectedBytes,
                        trustedRoot, maximumBytes, out _) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out _) ||
                    !TryReadPhysicalExactForPendingCleanup(retained, expectedBytes,
                        maximumBytes) ||
                    !TryReadPhysicalExactForPendingCleanup(temporary, expectedBytes,
                        maximumBytes) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out _)) return;
                files.Delete(temporary);
                if (!TryReadPhysicalExactForPendingCleanup(retained, expectedBytes,
                        maximumBytes) ||
                    !FenceOriginalWriterAndSelection(session, lease, originalWriter,
                        out _))
                    return;
            }
            catch (Exception) { }
        }

        private static bool TryReadPhysicalExactForPendingCleanup(string path,
            byte[] expectedBytes, int maximumBytes)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || expectedBytes == null ||
                    expectedBytes.Length == 0 || expectedBytes.Length > maximumBytes ||
                    !File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != expectedBytes.Length ||
                        stream.Length > maximumBytes) return false;
                    byte[] actual = new byte[expectedBytes.Length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int count = stream.Read(actual, offset, actual.Length - offset);
                        if (count <= 0 || count > actual.Length - offset) return false;
                        offset += count;
                    }
                    return stream.ReadByte() == -1 &&
                        ActorOperationIntervalCodec.BytesEqual(actual, expectedBytes);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool FenceOriginalWriterAndSelection(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            out ActorOperationIntervalFailure failure)
        {
            if (session == null || originalWriter == null ||
                !session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (lease == null || !lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryReadFilePendingEvidence(string path, string trustedRoot,
            int maximumBytes, WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            out List<PendingEvidence> pendingBytes,
            out ActorOperationIntervalFailure failure)
        {
            pendingBytes = new List<PendingEvidence>();
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || string.IsNullOrEmpty(path)) return false;
            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory) ||
                !TryValidateExistingPathReadOnly(directory, trustedRoot, selectionLease)) return false;
            string fileName = Path.GetFileName(path);
            string broadPrefix = fileName + ".pending";
            string exactPrefix = fileName + ".pending-";
            try
            {
                string[] entries = session.Files.ListFiles(directory);
                if (entries == null)
                {
                    failure = ActorOperationIntervalFailure.StorageFailure;
                    return false;
                }
                for (int i = 0; i < entries.Length; i++)
                {
                    string name = Path.GetFileName(entries[i]);
                    if (!name.StartsWith(broadPrefix, StringComparison.Ordinal)) continue;
                    if (!name.StartsWith(exactPrefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name.Substring(exactPrefix.Length), "N", out _))
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    if (pendingBytes.Count >= MaximumPendingEvidenceFiles)
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    string pendingPath = Path.Combine(directory, name);
                    if (!TryReadBytes(session.Files, selectionLease, pendingPath, trustedRoot, maximumBytes,
                            out byte[] bytes, out bool present, out failure) || !present)
                    {
                        failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    pendingBytes.Add(new PendingEvidence(pendingPath, bytes));
                }
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryValidateFilePendingAgainstExpected(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            string path, byte[] expectedBytes, string trustedRoot, int maximumBytes,
            out ActorOperationIntervalFailure failure)
            => TryValidateFilePendingAgainstExpected(session, selectionLease, path, expectedBytes,
                trustedRoot, maximumBytes, out _, out failure);

        private static bool TryValidateFilePendingAgainstExpected(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            string path, byte[] expectedBytes, string trustedRoot, int maximumBytes,
            out List<PendingEvidence> pending, out ActorOperationIntervalFailure failure)
        {
            if (!TryReadFilePendingEvidence(path, trustedRoot, maximumBytes, session, selectionLease,
                    out pending, out failure)) return false;
            for (int i = 0; i < pending.Count; i++)
                if (!ActorOperationIntervalCodec.BytesEqual(pending[i].Bytes, expectedBytes))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryVerifyExactFile(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, string path,
            byte[] expectedBytes, string trustedRoot, int maximumBytes,
            out ActorOperationIntervalFailure failure)
        {
            if (expectedBytes == null ||
                !TryReadBytes(session.Files, selectionLease, path, trustedRoot, maximumBytes,
                    out byte[] actual, out bool present, out failure) || !present ||
                !ActorOperationIntervalCodec.BytesEqual(actual, expectedBytes))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryReplaceAnchor(string path, byte[] expectedCurrentBytes,
            byte[] bytes, IList<byte[]> allowedAnchorHistory,
            WriterSession session, ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (expectedCurrentBytes == null || bytes == null || allowedAnchorHistory == null ||
                !TryValidateExistingPath(Path.GetDirectoryName(path), session.CatalogRoot))
                return false;
            if (!TryVerifyExactFile(session, lease, path, expectedCurrentBytes,
                    session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes, out failure) ||
                !TryValidateAnchorPendingAgainstHistory(session, lease, path,
                    allowedAnchorHistory, out failure)) return false;
            if (!TryReadAnchorPendingEvidence(session, lease, path,
                    out List<PendingEvidence> pendingEvidence, out failure) ||
                pendingEvidence.Count >= MaximumPendingEvidenceFiles)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            string temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Stream stream = session.Files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite)
                        throw new IOException("Interval storage requires a writable exclusive stream.");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                    session.Files.FlushToDisk(stream);
                }
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
                if (!TryVerifyExactFile(session, lease, path, expectedCurrentBytes,
                        session.CatalogRoot,
                        ActorOperationIntervalCodec.MaximumCatalogAnchorBytes, out failure) ||
                    !TryValidateAnchorPendingAgainstHistory(session, lease, path,
                        allowedAnchorHistory, out failure)) return false;
                session.Files.Replace(temporary, path);
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure) ||
                    !TryVerifyExactFile(session, lease, path, bytes, session.CatalogRoot,
                        ActorOperationIntervalCodec.MaximumCatalogAnchorBytes,
                        out failure)) return false;
                failure = ActorOperationIntervalFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
        }

        private static bool FinishSelectionCheck(ActiveCampaignSelectionMutationLease lease)
            => lease != null && lease.IsCurrentForInitializedInterval() &&
                lease.IsLeaseCustodyCurrent();

        private static bool CheckWriterSelectionDuringMutation(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            object originalWriter = session?.CaptureWriterIdentityForBoundary();
            if (session == null || originalWriter == null ||
                !session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            bool current = lease != null && lease.IsCurrentForInitializedInterval();
            if (!session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (!current || lease == null || !lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool FinishWriterSelectionCheck(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            IntervalPhysicalEvidence evidence,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || originalWriter == null || evidence == null ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) || lease == null ||
                !lease.TryGetCapturedSelectionRecordBytes(out byte[] capturedSelectionBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(capturedSelectionBytes,
                    evidence.SelectionBytes))
            {
                failure = session == null || originalWriter == null ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter)
                    ? ActorOperationIntervalFailure.WriterBusy
                    : ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }

            // Finish every adapter and currentness callback first. The bounded
            // marker sweep below is the last callback-capable phase; its captured
            // directory and file evidence is then checked with direct BCL calls.
            // After that physical pass, only the original passive writer and
            // lease-identity fences may run.
            if (!lease.IsCurrentForInitializedInterval())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            if (!session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (!lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            if (!RecheckPhysicalDirectoryMarkersWithCallbacks(session, lease, evidence))
            {
                session.LateEvidenceFailure = true;
                failure = !lease.IsLeaseCustodyCurrent()
                    ? ActorOperationIntervalFailure.SelectionChanged
                    : ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (!lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            if (!VerifyPhysicalEvidence(session, evidence))
            {
                session.LateEvidenceFailure = true;
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (!lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool FinishWriterCustodyCheck(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            out ActorOperationIntervalFailure failure)
        {
            if (session == null || !session.IsOpen)
            {
                failure = ActorOperationIntervalFailure.WriterBusy;
                return false;
            }
            if (lease == null || !lease.IsLeaseCustodyCurrent())
            {
                failure = ActorOperationIntervalFailure.SelectionChanged;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool FinishAlreadyRecorded(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            ActorOperationIntervalState originalState,
            ActorOperationIntervalMutationKind kind, ActorOperationKey key,
            ActorOperationIntent suppliedIntent,
            out ActorOperationIntervalFailure failure)
        {
            if (!TryOpenFinishedCore(session, lease, originalWriter, false, false,
                    out ActorOperationIntervalState verified, out failure)) return false;
            if (!StateExactlyEquals(originalState, verified) ||
                !AlreadyRecordedOutcomeMatches(verified, kind, key, suppliedIntent))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool AlreadyRecordedOutcomeMatches(ActorOperationIntervalState state,
            ActorOperationIntervalMutationKind kind, ActorOperationKey key,
            ActorOperationIntent suppliedIntent)
        {
            if (state == null || state.Snapshot == null || state.Snapshot.Journal == null ||
                key == null) return false;
            ActorOperationJournal journal = state.Snapshot.Journal;
            if (kind == ActorOperationIntervalMutationKind.AddPrepared)
            {
                ActorOperationIntent stored = journal.GetIntent(key);
                return suppliedIntent != null && stored != null && stored.Matches(suppliedIntent);
            }
            if (!TryGetKeyProgress(journal, key, out ActorOperationProgress progress, out _))
                return false;
            if (kind == ActorOperationIntervalMutationKind.CloseDescendants)
                return progress.State == ActorOperationProgressState.Prepared &&
                    state.Snapshot.TryGetChildBudget(key,
                        out ActorOperationIntervalChildBudget budget) &&
                    BudgetMatches(journal, budget, state.Birth.MaximumDescendants);

            ActorOperationProgressState target = kind == ActorOperationIntervalMutationKind.MarkStarted
                ? ActorOperationProgressState.Started
                : kind == ActorOperationIntervalMutationKind.RecordApplied
                    ? ActorOperationProgressState.AppliedProvisional
                    : kind == ActorOperationIntervalMutationKind.RecordUncertain
                        ? ActorOperationProgressState.Uncertain
                        : kind == ActorOperationIntervalMutationKind.RejectPrepared
                            ? ActorOperationProgressState.RejectedProvisional
                            : (ActorOperationProgressState)byte.MaxValue;
            // The pre-final replay selected this key-specific transaction before
            // adapter callbacks. StateExactlyEquals and the final physical pass
            // then bind that original outcome without another adapter read.
            return progress.State == target;
        }

        private static bool EntityExists(ICheckpointPublicationFiles files, string path)
        {
            try { return files.FileExists(path) || files.DirectoryExists(path); }
            catch (Exception) { return true; }
        }

        private static bool IsSafeDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool IsSafeRegularFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) == 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateExistingPath(string path, string trustedRoot)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(trustedRoot);
                if (!IsSameOrChildPath(root, full)) return false;
                var cursor = new DirectoryInfo(full);
                while (cursor != null && IsSameOrChildPath(root, cursor.FullName))
                {
                    if (Directory.Exists(cursor.FullName) && !IsSafeDirectory(cursor.FullName)) return false;
                    if (!SamePath(cursor.FullName, root)) cursor = cursor.Parent;
                    else break;
                }
                return SamePath(cursor == null ? null : cursor.FullName, root) &&
                    IsSafeDirectory(root);
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateExistingPathReadOnly(string path, string trustedRoot,
            ActiveCampaignSelectionMutationLease selectionLease)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(trustedRoot);
                if (selectionLease == null ||
                    !selectionLease.IsLeaseCustodyCurrent() ||
                    !SamePath(root, selectionLease.CatalogRoot) &&
                        !SamePath(root, selectionLease.StoreRoot) ||
                    !IsSameOrChildPath(root, full)) return false;
                var cursor = new DirectoryInfo(full);
                while (cursor != null && IsSameOrChildPath(root, cursor.FullName))
                {
                    if (Directory.Exists(cursor.FullName) &&
                        (!selectionLease.IsLeaseCustodyCurrent() ||
                         !CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                             cursor.FullName) ||
                         !selectionLease.IsLeaseCustodyCurrent())) return false;
                    if (!SamePath(cursor.FullName, root)) cursor = cursor.Parent;
                    else break;
                }
                return SamePath(cursor == null ? null : cursor.FullName, root) &&
                    selectionLease.IsLeaseCustodyCurrent() &&
                    CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(root) &&
                    selectionLease.IsLeaseCustodyCurrent();
            }
            catch (Exception) { return false; }
        }

        private static bool IsSameOrChildPath(string root, string path)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
            if (SamePath(root, path)) return true;
            string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(),
                StringComparison.Ordinal) ? root : root + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, PathComparison);
        }

        private static bool SamePath(string left, string right)
        {
            if (left == null || right == null) return false;
            try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison); }
            catch (Exception) { return false; }
        }

        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }

        private static void WriteUInt64(byte[] bytes, ref int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                bytes[offset++] = (byte)(value >> (i * 8));
        }

        private static bool IsZeroDigest(byte[] value)
        {
            if (value == null || value.Length != ActorOperationIntervalCodec.DigestBytes) return false;
            for (int i = 0; i < value.Length; i++) if (value[i] != 0) return false;
            return true;
        }
    }
}
