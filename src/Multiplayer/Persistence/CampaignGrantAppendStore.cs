using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CampaignGrantAppendFailure
    {
        None,
        InvalidRoot,
        InvalidIdentity,
        InvalidReward,
        PublicationBusy,
        PublicationLockUnavailable,
        StorageFailure,
        HeadMissing,
        InvalidHead,
        HeadChanged,
        InvalidObligations,
        JournalInFlight,
        CorruptPending,
        NotPublished,
        PendingLimitReached,
        DuplicateEvent,
        DuplicateProducerOccurrence,
        TooManyEvents,
        TooManyBytes
    }

    /// <summary>
    /// The obligations successor for one exact parent head: the campaign's
    /// immutable event ledger after every durable pending append, plus the
    /// artifact custody the head already carried. It is candidate content for the
    /// next checkpoint, not a published revision or delivery authority.
    /// </summary>
    public sealed class CampaignGrantTip
    {
        internal CampaignGrantTip(CampaignRevisionReference parentHead,
            GrantEventLedger ledger, CampaignObligationsBundle obligations,
            byte[] encodedObligations, int pendingAppendCount,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor)
        {
            ParentHead = parentHead;
            Ledger = ledger;
            Obligations = obligations;
            EncodedObligations = encodedObligations;
            PendingAppendCount = pendingAppendCount;
            ExpiredDropReceipts = expiredDropReceipts == null
                ? Array.Empty<CampaignDropReceipt>()
                : new List<CampaignDropReceipt>(expiredDropReceipts);
            ProtectiveCursor = protectiveCursor;
        }

        public CampaignRevisionReference ParentHead { get; }
        public GrantEventLedger Ledger { get; }
        public CampaignObligationsBundle Obligations { get; }

        /// <summary>The exact encoded component a checkpoint builder installs.</summary>
        public byte[] EncodedObligations { get; }

        public int PendingAppendCount { get; }

        internal IReadOnlyCollection<CampaignDropReceipt> ExpiredDropReceipts { get; }
        internal CampaignProtectiveAppendCursor ProtectiveCursor { get; }
    }

    /// <summary>The result of one exact-head grant append.</summary>
    public sealed class CampaignGrantAppendResult
    {
        internal CampaignGrantAppendResult(CampaignGrantTip tip, GrantEventRecord appended,
            bool alreadyPresent)
        {
            Tip = tip;
            Appended = appended;
            AlreadyPresent = alreadyPresent;
        }

        public CampaignGrantTip Tip { get; }

        /// <summary>The event the caller asked to record, as held by the tip ledger.</summary>
        public GrantEventRecord Appended { get; }

        /// <summary>
        /// True when the identical semantic event was already recorded. The
        /// returned tip is unchanged and no additional canonical append record
        /// was created. The existing record may have been durably reaffirmed.
        /// </summary>
        public bool AlreadyPresent { get; }
    }

    /// <summary>
    /// Durable, serialized grant-event appends against one exact committed
    /// campaign head. Each append writes one immutable record under
    /// <c>.campaign-grants/&lt;campaign&gt;/&lt;revision&gt;_&lt;manifest-digest&gt;/</c>,
    /// numbered from one and named by the exact event id. Reading the directory
    /// replays every record onto the head's obligations ledger; a gap, duplicate
    /// sequence, wrong parent, undecodable record or changed event refuses the
    /// whole chain instead of silently skipping evidence.
    ///
    /// The root-wide publication lease serializes appends with publication,
    /// recovery and retention. The caller supplies the head it observed; the
    /// store reopens that exact committed checkpoint and refuses if the stored
    /// head moved. Nothing here captures native state, publishes a checkpoint or
    /// applies a reward: the returned encoded obligations belong in the next
    /// checkpoint, and delivery still needs its own receipt at the character
    /// revision.
    /// </summary>
    public static class CampaignGrantAppendStore
    {
        public const string ManagedDirectoryName = ".campaign-grants";

        /// <summary>
        /// Reviewed upper bound for distinct appends between two checkpoints of one
        /// head. The limit refuses new appends; it never evicts an obligation.
        /// </summary>
        public const int MaximumPendingAppends = 256;

        // A single exact-parent proof file is carried in that parent's pending directory. Its
        // entry count cannot exceed MaximumPendingAppends because the pending chain itself is
        // bounded to that size; failed candidate retries replace this one name in place.
        internal const string DropRetirementWitnessFileName = "drop-retirement.gkdw";
        private const string DropRetirementWitnessTemporaryName =
            "drop-retirement.gkdw.tmp-00000000000000000000000000000000";
        internal const int MaximumDropRetirementWitnessBytes = 128 * 1024;
        private const byte DropRetirementWitnessVersion = 1;
        private const int DropRetirementWitnessDigestBytes = 32;
        private static readonly byte[] DropRetirementWitnessMagic =
            { (byte)'G', (byte)'K', (byte)'D', (byte)'W' };

        private const byte RecordVersion = 1;

        /// <summary>
        /// The version of a protective pending record: one GKRS single-entry records body (drop receipt, craft
        /// effect or build placement) under the same header and digest as a grant record. Version 1 files are read
        /// unchanged, and a version byte outside 1 and 2 refuses the whole chain.
        /// </summary>
        public const byte ProtectiveRecordVersion = 2;
        private const int MaximumProtectiveBodyBytes = 4096;
        private const int RecordHeaderBytes = 4 + 1 + CampaignLineageCodec.ReferenceSize +
            sizeof(uint) + sizeof(int);
        private const int RecordDigestBytes = 32;
        private const int MaximumRecordBytes = RecordHeaderBytes +
            DurableGrantRecordCodec.MaximumEventLedgerBytes + RecordDigestBytes;
        private const int MaximumFileNameBytes = 8 + 1 + 32 + 5;
        private static readonly byte[] RecordMagic = { (byte)'G', (byte)'K', (byte)'P', (byte)'A' };

#if CHECKPOINT_DURABILITY_TEST_SEAM
        // Models a crash immediately before the retirement deletion pass. Production builds
        // have no callback inside the durable delete sequence.
        internal static Action BeforePendingRetirementForTesting = null;
        internal static Action<int> AfterPendingRetirementDeleteForTesting = null;
#endif

        /// <summary>
        /// Builds one candidate event for the exact parent campaign at the ledger's
        /// next free ordinal. The store refuses a candidate owned by another
        /// campaign or carrying a different ordinal, so the factory cannot choose
        /// its own placement.
        /// </summary>
        public delegate bool GrantEventCandidateFactory(Guid campaignId,
            uint ordinal, out GrantEventRecord record,
            out DurableGrantFailure failure);

        public static bool TryAppend(string root, CampaignRevisionReference expectedHead,
            string producerKey, string receiptId, string itemId, int count,
            out CampaignGrantAppendResult result, out CampaignGrantAppendFailure failure)
            => TryAppend(root, expectedHead, producerKey, receiptId, itemId, count,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out result, out failure);

        internal static bool TryAppend(string root, CampaignRevisionReference expectedHead,
            string producerKey, string receiptId, string itemId, int count,
            ICheckpointPublicationFiles files, out CampaignGrantAppendResult result,
            out CampaignGrantAppendFailure failure)
            => TryAppendEvent(root, expectedHead,
                (Guid campaignId, uint ordinal, out GrantEventRecord record,
                    out DurableGrantFailure createFailure) =>
                    StoryPersonalGrantEvent.TryCreate(campaignId, producerKey,
                        receiptId, itemId, count, ordinal, out record,
                        out createFailure),
                files, out result, out failure);

        /// <summary>
        /// Appends one event produced by any registered adapter to the exact head.
        /// The factory is called under the publication lease with the head's
        /// campaign and the next free ordinal; an event that reports another
        /// origin, another ordinal or no identity is refused before any record is
        /// written. Producer key and occurrence key are the adapter's semantic
        /// namespace: a quest, task milestone and cutscene may use the same
        /// identifier only if their events are genuinely the same obligation.
        /// </summary>
        public static bool TryAppendEvent(string root,
            CampaignRevisionReference expectedHead, GrantEventCandidateFactory create,
            out CampaignGrantAppendResult result, out CampaignGrantAppendFailure failure)
            => TryAppendEvent(root, expectedHead, create,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out result, out failure);

        internal static bool TryAppendEvent(string root,
            CampaignRevisionReference expectedHead, GrantEventCandidateFactory create,
            ICheckpointPublicationFiles files, out CampaignGrantAppendResult result,
            out CampaignGrantAppendFailure failure)
        {
            CampaignProtectiveRecords.CopyExpiredDropState(out IReadOnlyList<CampaignDropReceipt> expiredDropReceipts,
                out CampaignProtectiveAppendCursor protectiveCursor);
            result = null;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (!TryResolveStoreRoot(root, files, out string rootPath)) return false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (expectedHead == null || create == null) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryAppendEventUnderLease(rootPath, expectedHead, create,
                        files, expiredDropReceipts, protectiveCursor, out result, out failure);
                }
                catch (Exception)
                {
                    result = null;
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>
        /// Appends one protective single-entry record (a drop receipt, a craft effect or a build placement) to the exact
        /// head. It is durable before the caller applies its effect. A repeated key that does not move the state
        /// forward is refused as a duplicate. The returned tip carries the record folded into its records.
        /// </summary>
        public static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
            => TryAppendProtective(root, expectedHead, entry, Array.Empty<CampaignDropReceipt>(),
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, out tip, out failure);

        internal static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
            => TryAppendProtective(root, expectedHead, entry, expiredDropReceipts,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, out tip, out failure);

        internal static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, out CampaignGrantTip tip,
            out CampaignGrantAppendFailure failure)
            => TryAppendProtective(root, expectedHead, entry, expiredDropReceipts, protectiveCursor,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, out tip, out failure);

        internal static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            ICheckpointPublicationFiles files, out CampaignGrantTip tip,
            out CampaignGrantAppendFailure failure)
            => TryAppendProtective(root, expectedHead, entry, expiredDropReceipts, null, files,
                out tip, out failure);

        internal static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, ICheckpointPublicationFiles files,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
        {
            tip = null;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (!TryResolveStoreRoot(root, files, out string rootPath)) return false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (expectedHead == null || entry == null || entry.CampaignId != expectedHead.CampaignId ||
                !entry.TrySingleEntry(out _, out _, out _)) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryAppendProtectiveUnderLease(rootPath, expectedHead, entry, files,
                        expiredDropReceipts ?? Array.Empty<CampaignDropReceipt>(), protectiveCursor,
                        out tip, out failure);
                }
                catch (IOException) { failure = CampaignGrantAppendFailure.StorageFailure; return false; }
                catch (UnauthorizedAccessException) { failure = CampaignGrantAppendFailure.StorageFailure; return false; }
                catch (Exception) { failure = CampaignGrantAppendFailure.StorageFailure; return false; }
            }
        }

        internal static bool TryAppendProtective(string root, CampaignRevisionReference expectedHead,
            CampaignRecords entry, ICheckpointPublicationFiles files, out CampaignGrantTip tip,
            out CampaignGrantAppendFailure failure)
            => TryAppendProtective(root, expectedHead, entry, Array.Empty<CampaignDropReceipt>(),
                files, out tip, out failure);

        private static bool TryAppendProtectiveUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, CampaignRecords entry,
            ICheckpointPublicationFiles files, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, out CampaignGrantTip tip,
            out CampaignGrantAppendFailure failure)
        {
            tip = null;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (!TryOpenHeadObligations(rootPath, expectedHead, files,
                    out CampaignObligationsBundle headBundle, out failure)) return false;
            string directory = PendingDirectoryPath(rootPath, expectedHead);
            if (!TryReadPendingChain(files, directory, expectedHead, headBundle.GrantEvents,
                    out GrantEventLedger ledger, out int pendingCount,
                    out List<CampaignRecords> protective, out List<uint> protectiveSequences,
                    out Dictionary<string, uint> latestDropSequences,
                    out failure)) return false;
            if (pendingCount >= MaximumPendingAppends)
            {
                failure = CampaignGrantAppendFailure.PendingLimitReached;
                return false;
            }
            ulong nextRevision = expectedHead.Revision == ulong.MaxValue ? 0UL : expectedHead.Revision + 1UL;
            Dictionary<string, CampaignDropReceipt> persistedDropRows = PersistedDropRows(headBundle.Records, protective);
            IReadOnlyList<CampaignDropReceipt> authorizedExpired = CurrentExpiredDropReceipts(
                expectedHead, persistedDropRows, expiredDropReceipts, protectiveCursor,
                latestDropSequences, protective, protectiveSequences, allowLoadedPrefixExtensions: true);
            IReadOnlyList<CampaignDropReceipt> appendExpired = CurrentExpiredDropReceipts(
                expectedHead, persistedDropRows, expiredDropReceipts, protectiveCursor,
                latestDropSequences, protective, protectiveSequences, allowLoadedPrefixExtensions: false);
            if (!TryFoldCurrentProtectiveHistory(expectedHead, headBundle.Records, protective, protectiveSequences,
                    nextRevision, authorizedExpired, protectiveCursor,
                    out CampaignRecords history, out _))
            {
                failure = CampaignGrantAppendFailure.DuplicateEvent;
                return false;
            }
            var one = new List<CampaignRecords> { entry };
            if (!CampaignRecords.TryFold(history, one, nextRevision, appendExpired,
                    out CampaignRecords prospective, out _))
            {
                failure = CampaignGrantAppendFailure.DuplicateEvent;
                return false;
            }
            var successor = new List<CampaignRecords>(protective) { entry };
            int successorPendingCount = pendingCount + 1;
            uint sequence = (uint)successorPendingCount;
            IReadOnlyList<CampaignDropReceipt> successorExpired = WithoutDropReceipt(
                authorizedExpired, entry);
            if (!TryBuildTip(expectedHead, headBundle, ledger, successorPendingCount, successor, prospective,
                    successorExpired, protectiveCursor,
                    out CampaignGrantTip successorTip, out failure)) return false;
            if (!CampaignRecords.TryEncode(entry, out byte[] body, out _) ||
                !TryEncodeProtectiveRecord(expectedHead, sequence, body, out byte[] recordBytes))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
            if (!TryEnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName)) ||
                !TryEnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName,
                    expectedHead.CampaignId.ToString("N"))) ||
                !TryEnsureDirectory(files, directory))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
            string path = Path.Combine(directory, PendingFileName(sequence, ProtectiveEventId(body)));
            if (!TryInstallImmutable(files, path, recordBytes))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
            tip = successorTip;
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        /// <summary>
        /// Proves that every durable pending append for <paramref name="stateParent"/>
        /// is present in the committed <paramref name="publishedHead"/> and then
        /// removes those pending records. A missing event, changed reward content
        /// or corrupt chain keeps every record. The empty directories remain; later
        /// reads treat them as no pending evidence.
        /// </summary>
        public static bool TryRetirePublished(string root,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            out int retired, out CampaignGrantAppendFailure failure)
            => TryRetirePublished(root, stateParent, publishedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out retired, out failure);

        internal static bool TryRetirePublished(string root,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            ICheckpointPublicationFiles files, out int retired,
            out CampaignGrantAppendFailure failure)
            => TryRetirePublished(root, stateParent, publishedHead, files,
                Array.Empty<CampaignDropReceipt>(), null, out retired, out failure);

        internal static bool TryRetirePublished(string root,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, out int retired,
            out CampaignGrantAppendFailure failure)
            => TryRetirePublished(root, stateParent, publishedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                expiredDropReceipts, protectiveCursor, out retired, out failure);

        internal static bool TryRetirePublished(string root,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            ICheckpointPublicationFiles files,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, out int retired,
            out CampaignGrantAppendFailure failure)
        {
            retired = 0;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (!TryResolveStoreRoot(root, files, out string rootPath)) return false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (stateParent == null || publishedHead == null ||
                stateParent.CampaignId != publishedHead.CampaignId ||
                publishedHead.Revision <= stateParent.Revision) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryRetirePublishedUnderLease(rootPath, stateParent,
                        publishedHead, files, expiredDropReceipts, protectiveCursor,
                        out retired, out failure);
                }
                catch (Exception)
                {
                    retired = 0;
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>
        /// Reads the durable append chain for the exact head. With no appends the
        /// returned tip is the head's own ledger and encoded obligations.
        /// </summary>
        public static bool TryReadTip(string root, CampaignRevisionReference expectedHead,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
            => TryReadTip(root, expectedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out tip, out failure);

        internal static bool TryReadTip(string root, CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files, out CampaignGrantTip tip,
            out CampaignGrantAppendFailure failure)
        {
            CampaignProtectiveRecords.CopyExpiredDropState(out IReadOnlyList<CampaignDropReceipt> expiredDropReceipts,
                out CampaignProtectiveAppendCursor protectiveCursor);
            tip = null;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (!TryResolveStoreRoot(root, files, out string rootPath)) return false;
            if (expectedHead == null)
            {
                failure = CampaignGrantAppendFailure.InvalidIdentity;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryReadTipUnderLease(rootPath, expectedHead, files,
                        expiredDropReceipts, protectiveCursor, out tip, out failure);
                }
                catch (Exception)
                {
                    tip = null;
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>
        /// Reads the exact persisted protective cut for binding: committed rows plus the latest pending transitions,
        /// before any successor pruning. The cursor records which pending append last supplied each drop row.
        /// </summary>
        internal static bool TryReadProtectiveCut(string root, CampaignRevisionReference expectedHead,
            out CampaignRecords cut, out CampaignGrantAppendFailure failure)
        {
            bool read = TryReadProtectiveCut(root, expectedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out cut, out _, out failure);
            return read;
        }

        internal static bool TryReadProtectiveCut(string root, CampaignRevisionReference expectedHead,
            out CampaignRecords cut, out CampaignProtectiveAppendCursor cursor,
            out CampaignGrantAppendFailure failure)
            => TryReadProtectiveCut(root, expectedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out cut, out cursor, out failure);

        internal static bool TryReadProtectiveCut(string root, CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files, out CampaignRecords cut,
            out CampaignGrantAppendFailure failure)
        {
            bool read = TryReadProtectiveCut(root, expectedHead, files, out cut, out _, out failure);
            return read;
        }

        internal static bool TryReadProtectiveCut(string root, CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files, out CampaignRecords cut,
            out CampaignProtectiveAppendCursor cursor, out CampaignGrantAppendFailure failure)
        {
            cut = null;
            cursor = null;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (!TryResolveStoreRoot(root, files, out string rootPath)) return false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (expectedHead == null) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapRootFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    return TryReadProtectiveCutUnderLease(rootPath, expectedHead, files,
                        out cut, out cursor, out failure);
                }
                catch (Exception)
                {
                    cut = null;
                    cursor = null;
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
            }
        }

        /// <summary>Validates the bounded local retirement-proof frame for retention classification.</summary>
        internal static bool TryValidateDropRetirementWitnessForRetention(byte[] bytes,
            out CampaignRevisionReference parentHead)
        {
            parentHead = null;
            if (!TryDecodeDropRetirementWitness(bytes, out DropRetirementWitness witness) ||
                witness.ParentHead == null) return false;
            parentHead = witness.ParentHead;
            return true;
        }

        /// <summary>
        /// Persists the exact loaded drop-prefix proof before a checkpoint journal can be written. The proof is
        /// parent- and candidate-bound, stored under the existing pending-chain directory, and replaced at one
        /// stable name when a pre-commit attempt is abandoned. Call only while the root publication lease is held.
        /// </summary>
        internal static bool TryPrepareDropRetirementWitnessUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CampaignRevisionReference stateParent,
            CampaignRevisionReference candidateHead, CampaignRecords candidateRecords,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            out CampaignGrantAppendFailure failure)
        {
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (string.IsNullOrEmpty(rootPath) || files == null || stateParent == null || candidateHead == null ||
                candidateRecords == null || candidateRecords.CampaignId != stateParent.CampaignId ||
                candidateHead.CampaignId != stateParent.CampaignId ||
                stateParent.Revision == ulong.MaxValue || candidateHead.Revision != stateParent.Revision + 1UL ||
                expiredDropReceipts == null ||
                (protectiveCursor == null && expiredDropReceipts.Count != 0) ||
                (expiredDropReceipts.Count != 0 && protectiveCursor != null &&
                    (protectiveCursor.ParentHead == null ||
                     !protectiveCursor.ParentHead.Equals(stateParent)))) return false;
            if (!CheckpointPublicationStore.TryValidateHeadForReservationUnderLease(rootPath, stateParent,
                    files, out CheckpointPublicationFailure headFailure))
            {
                failure = MapRootFailure(headFailure);
                return false;
            }

            string directory = PendingDirectoryPath(rootPath, stateParent);
            if (!files.DirectoryExists(directory))
            {
                failure = CampaignGrantAppendFailure.None;
                return ClearDropRetirementWitness(files, directory, stateParent, out failure);
            }
            if (!TryReadPendingRecords(files, directory, stateParent,
                    out List<PendingEntry> records, out failure)) return false;
            if (records.Count > MaximumPendingAppends ||
                !TryBuildDropAppendEvents(records, out List<CampaignProtectiveAppendEvent> currentDropEvents))
            {
                failure = CampaignGrantAppendFailure.HeadChanged;
                return false;
            }

            if (!TryOpenHeadObligations(rootPath, stateParent, files,
                    out CampaignObligationsBundle headBundle, out failure)) return false;
            var pendingProtective = new List<CampaignRecords>();
            foreach (PendingEntry row in records)
                if (row.Protective != null) pendingProtective.Add(row.Protective);
            Dictionary<string, CampaignDropReceipt> persisted =
                PersistedDropRows(headBundle.Records, pendingProtective);

            var witness = new DropRetirementWitness
            {
                ParentHead = stateParent,
                PublishedHead = candidateHead,
                PendingAppendCount = records.Count
            };
            var pendingDropRows = new Dictionary<string, List<PendingEntry>>(StringComparer.Ordinal);
            foreach (PendingEntry row in records)
            {
                if (row.Protective == null ||
                    !row.Protective.TrySingleEntry(out byte kind, out string dropId, out _) || kind != 1)
                    continue;
                if (!pendingDropRows.TryGetValue(dropId, out List<PendingEntry> rows))
                {
                    rows = new List<PendingEntry>();
                    pendingDropRows.Add(dropId, rows);
                }
                rows.Add(row);
            }

            // Preserve exact custody for every loaded per-drop prefix whose old
            // rows the committed successor cannot prove directly. This covers a
            // same-ID reissue to another winner and crash recovery after deleting
            // only a suffix of the append chain.
            foreach (KeyValuePair<string, List<PendingEntry>> pair in pendingDropRows)
            {
                List<PendingEntry> rows = pair.Value;
                if (rows.Count < 2) continue;
                PendingEntry latest = rows[rows.Count - 1];
                if (!candidateRecords.CoversProtective(latest.Protective)) continue;
                bool needsWitness = false;
                foreach (PendingEntry row in rows)
                    if (!candidateRecords.CoversProtective(row.Protective))
                    {
                        needsWitness = true;
                        break;
                    }
                if (!needsWitness) continue;
                if (protectiveCursor != null && protectiveCursor.ParentHead != null &&
                    protectiveCursor.ParentHead.Equals(stateParent) &&
                    protectiveCursor.TryGetLoadedDropEvents(pair.Key,
                        out IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents) &&
                    !IsDropAppendPrefix(loadedEvents, currentDropEvents, pair.Key))
                {
                    failure = CampaignGrantAppendFailure.HeadChanged;
                    return false;
                }
                foreach (CampaignProtectiveAppendEvent appendEvent in currentDropEvents)
                    if (string.Equals(appendEvent.DropId, pair.Key, StringComparison.Ordinal))
                        witness.DropEvents.Add(appendEvent);
            }

            // Expiration may omit a complete old drop lifetime. Authorize that
            // removal only when the bound raw row and every pending event for it
            // still match the exact parent load cut.
            var witnessedDropIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (CampaignDropReceipt expired in expiredDropReceipts)
            {
                if (RecordsContainDrop(candidateRecords, expired.DropId) ||
                    !persisted.TryGetValue(expired.DropId, out CampaignDropReceipt loadedRow) ||
                    !CampaignRecords.SameDropReceipt(loadedRow, expired) ||
                    protectiveCursor == null ||
                    !CampaignRecords.ContainsExactDropReceipt(protectiveCursor.LoadedDropReceipts, expired))
                    continue;
                uint latestSequence = 0U;
                foreach (CampaignProtectiveAppendEvent appendEvent in currentDropEvents)
                    if (string.Equals(appendEvent.DropId, expired.DropId, StringComparison.Ordinal) &&
                        appendEvent.Sequence > latestSequence)
                        latestSequence = appendEvent.Sequence;
                if (latestSequence == 0U) continue; // A committed-only row has no pending prefix to retire.
                if (!protectiveCursor.TryGetDropSequence(expired.DropId, out uint cutSequence) ||
                    cutSequence != latestSequence ||
                    !protectiveCursor.TryGetLoadedDropEvents(expired.DropId,
                        out IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents) ||
                    !SameDropAppendEvents(loadedEvents, currentDropEvents, expired.DropId))
                {
                    failure = CampaignGrantAppendFailure.HeadChanged;
                    return false;
                }
                if (witnessedDropIds.Add(expired.DropId))
                    foreach (CampaignProtectiveAppendEvent appendEvent in loadedEvents)
                        witness.DropEvents.Add(appendEvent);
            }

            if (witness.DropEvents.Count == 0)
            {
                failure = CampaignGrantAppendFailure.None;
                return ClearDropRetirementWitness(files, directory, stateParent, out failure);
            }
            witness.DropEvents.Sort(CompareDropAppendEvent);
            if (!TryEncodeDropRetirementWitness(witness, out byte[] encoded))
            {
                failure = CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }
            if (!TryInstallDropRetirementWitness(files,
                    Path.Combine(directory, DropRetirementWitnessFileName), stateParent, encoded))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool TryAppendEventUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, GrantEventCandidateFactory create,
            ICheckpointPublicationFiles files, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            out CampaignGrantAppendResult result, out CampaignGrantAppendFailure failure)
        {
            result = null;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (!TryOpenHeadObligations(rootPath, expectedHead, files,
                    out CampaignObligationsBundle headBundle, out failure)) return false;
            GrantEventLedger headLedger = headBundle.GrantEvents;
            Guid campaignId = expectedHead.CampaignId;

            string headDirectory = PendingDirectoryPath(rootPath, expectedHead);
            if (!TryReadPendingChain(files, headDirectory, expectedHead, headLedger,
                    out GrantEventLedger tip, out int pendingCount,
                    out List<CampaignRecords> protective, out List<uint> protectiveSequences,
                    out Dictionary<string, uint> latestDropSequences,
                    out failure)) return false;
            ulong nextRevision = expectedHead.Revision == ulong.MaxValue ? 0UL : expectedHead.Revision + 1UL;
            Dictionary<string, CampaignDropReceipt> persistedDropRows = PersistedDropRows(headBundle.Records, protective);
            IReadOnlyList<CampaignDropReceipt> authorizedExpired = CurrentExpiredDropReceipts(
                expectedHead, persistedDropRows, expiredDropReceipts, protectiveCursor,
                latestDropSequences, protective, protectiveSequences, allowLoadedPrefixExtensions: true);
            if (!TryFoldCurrentProtectiveHistory(expectedHead, headBundle.Records, protective, protectiveSequences,
                    nextRevision, authorizedExpired, protectiveCursor, out CampaignRecords history,
                    out CampaignObligationsFailure historyFailure))
            {
                failure = CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }

            // The deterministic semantic event id does not depend on the ordinal,
            // so an exact retry can be recognised before choosing a new one.
            uint nextOrdinal = tip.LastOrdinal == uint.MaxValue
                ? 1U : tip.LastOrdinal + 1U;
            bool created = create(campaignId, nextOrdinal,
                out GrantEventRecord candidate, out DurableGrantFailure createFailure);
            if (!created || candidate == null ||
                candidate.OriginCampaignId != campaignId ||
                candidate.Ordinal != nextOrdinal ||
                candidate.EventId == Guid.Empty)
            {
                failure = Map(createFailure);
                if (failure == CampaignGrantAppendFailure.None)
                    failure = CampaignGrantAppendFailure.InvalidIdentity;
                return false;
            }

            if (tip.TryFind(candidate.OriginCampaignId, candidate.EventId,
                    out GrantEventRecord existing))
            {
                // Ordinals differ between the retry candidate and the stored
                // event, so compare the semantic fields and the payload-only
                // reward digest rather than the ordinal-bearing event digest.
                if (!MatchesEvent(existing, candidate))
                {
                    // The same semantic occurrence now carries different reward
                    // content; never replace or silently accept it.
                    failure = CampaignGrantAppendFailure.DuplicateEvent;
                    return false;
                }
                return TryBuildResult(expectedHead, headBundle, tip, pendingCount, protective,
                    history, authorizedExpired, protectiveCursor, existing, true,
                    out result, out failure);
            }

            if (tip.LastOrdinal == uint.MaxValue)
            {
                failure = CampaignGrantAppendFailure.TooManyEvents;
                return false;
            }
            if (!tip.TryAdd(candidate, out GrantEventLedger successor,
                    out DurableGrantFailure addFailure))
            {
                failure = Map(addFailure);
                return false;
            }

            if (pendingCount >= MaximumPendingAppends)
            {
                failure = CampaignGrantAppendFailure.PendingLimitReached;
                return false;
            }

            // Validate and encode the complete successor before creating any
            // durable append evidence. The grant ledger can fit its own limit
            // while the enclosing artifact-plus-grant bundle exceeds the
            // checkpoint component limit.
            int successorPendingCount = pendingCount + 1;
            uint sequence = (uint)successorPendingCount;
            if (!TryBuildTip(expectedHead, headBundle, successor,
                    successorPendingCount, protective, history,
                    authorizedExpired, protectiveCursor,
                    out CampaignGrantTip successorTip, out failure)) return false;
            if (!GrantEventLedger.TryCreate(campaignId, new[] { candidate },
                    out GrantEventLedger singleEvent, out _) ||
                !DurableGrantRecordCodec.TryEncodeLedger(singleEvent,
                    out byte[] eventBytes, out _) ||
                !TryEncodeRecord(expectedHead, sequence, eventBytes,
                    out byte[] recordBytes))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }

            string directory = PendingDirectoryPath(rootPath, expectedHead);
            if (!TryEnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName)) ||
                !TryEnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName,
                    campaignId.ToString("N"))) ||
                !TryEnsureDirectory(files, directory))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
            string path = Path.Combine(directory, PendingFileName(sequence, candidate.EventId));
            if (!TryInstallImmutable(files, path, recordBytes))
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }

            result = new CampaignGrantAppendResult(successorTip, candidate, false);
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool TryRetirePublishedUnderLease(string rootPath,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            ICheckpointPublicationFiles files,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, out int retired,
            out CampaignGrantAppendFailure failure)
        {
            retired = 0;
            if (!TryOpenHeadObligations(rootPath, publishedHead, files,
                    out CampaignObligationsBundle published, out failure)) return false;
            return TryRetireProvenUnderLease(rootPath, stateParent, publishedHead, published,
                false, files, expiredDropReceipts, protectiveCursor, null, out retired,
                out _, out _, out _, out failure);
        }

        /// <summary>
        /// Retires the pickup evidence an interrupted post-publish retirement left under
        /// <paramref name="stateParent"/> (revision P) after the campaign advanced past it. The
        /// caller holds the root-wide publication lease and names the exact successor
        /// <paramref name="successor"/> (revision P+1), which the caller found as the only
        /// committed container that claims that revision and proved to be in
        /// <paramref name="head"/>'s history. The store reopens that container itself and
        /// requires a direct Continue whose parent is exactly P. It then applies the same proof as
        /// <see cref="TryRetirePublished(string, CampaignRevisionReference, CampaignRevisionReference, out int, out CampaignGrantAppendFailure)"/>:
        /// the successor holds every grant event exactly and every protective record at its state
        /// or later, or its exact drop witness names this successor. There is no expired-drop set
        /// and no load cursor, so a record that needs the in-memory load cut keeps its parent. The
        /// head's own pending directory is never touched (a parent at or past the head is
        /// refused). <paramref name="mayDelete"/> is asked before every file removal; when it
        /// answers false the step stops with <see cref="CampaignGrantAppendFailure.PublicationBusy"/>
        /// and a later run retires the remaining prefix. Any refusal keeps every record.
        /// <paramref name="retired"/> counts removed append records; <paramref name="witnessRetired"/>
        /// says that the proof file was removed as well.
        /// <para>
        /// Scratch siblings of the append records (<c>.tmp-</c> and <c>.reaffirm-</c>) are what a kill
        /// during an append or a re-affirmation pass leaves. Under the held lease, with the parent no
        /// longer the head, nothing can finish or replay them (no reader opens a scratch name), so
        /// they are removed first when removing them can lose no record: a byte for byte copy of a
        /// canonical record, a complete record of this parent that the successor holds (the same
        /// exact proof as for the canonical records), or a file cut off inside a record (including an
        /// empty one), which holds no complete record by construction. A complete record the
        /// successor does not hold, and bytes this format does not recognize, stay and are counted in
        /// <paramref name="scratchKept"/>; such a directory keeps pinning its parent.
        /// <paramref name="scratchRetired"/> counts the removed scratch siblings.
        /// </para>
        /// </summary>
        internal static bool TryRetireLeftoverUnderLease(string root,
            ICheckpointPublicationFiles files, CampaignRevisionReference stateParent,
            CampaignRevisionReference successor, CampaignRevisionReference head,
            Func<bool> mayDelete, out int retired, out bool witnessRetired,
            out int scratchRetired, out int scratchKept, out CampaignGrantAppendFailure failure)
        {
            retired = 0;
            witnessRetired = false;
            scratchRetired = 0;
            scratchKept = 0;
            failure = CampaignGrantAppendFailure.InvalidRoot;
            if (mayDelete == null || !TryResolveStoreRoot(root, files, out string rootPath))
                return false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (stateParent == null || successor == null || head == null ||
                stateParent.CampaignId != successor.CampaignId ||
                stateParent.CampaignId != head.CampaignId ||
                stateParent.Revision >= head.Revision ||
                stateParent.Revision == ulong.MaxValue ||
                successor.Revision != stateParent.Revision + 1UL ||
                successor.Revision > head.Revision) return false;
            int deleted = 0;
            bool witnessDeleted = false;
            int scratchDeleted = 0;
            int scratchLeft = 0;
            try
            {
                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(rootPath,
                        successor, files, out CheckpointStagedCandidate verified))
                {
                    failure = CampaignGrantAppendFailure.InvalidHead;
                    return false;
                }
                CampaignObligationsBundle published;
                using (verified)
                {
                    CampaignLineage lineage = verified.Manifest?.Lineage;
                    if (lineage == null || !verified.Reference.Equals(successor) ||
                        lineage.Kind != CampaignLineageKind.Continue || lineage.Parent == null ||
                        !lineage.Parent.Equals(stateParent))
                    {
                        // Not a direct continuation of exactly this parent (another chain or
                        // another parent hash): its records prove nothing about this directory.
                        failure = CampaignGrantAppendFailure.InvalidIdentity;
                        return false;
                    }
                    if (!TryDecodeContainerObligations(verified.Manifest,
                            verified.OpenComponentRead, successor, out published, out failure))
                        return false;
                }
                bool done = TryRetireProvenUnderLease(rootPath, stateParent, successor, published,
                    true, files, Array.Empty<CampaignDropReceipt>(), null, mayDelete,
                    out deleted, out witnessDeleted, out scratchDeleted, out scratchLeft,
                    out failure);
                retired = deleted;
                witnessRetired = witnessDeleted;
                scratchRetired = scratchDeleted;
                scratchKept = scratchLeft;
                return done;
            }
            catch (Exception)
            {
                retired = deleted;
                witnessRetired = witnessDeleted;
                scratchRetired = scratchDeleted;
                scratchKept = scratchLeft;
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// The proof and deletion shared by both retirement paths: the pending directory of
        /// <paramref name="stateParent"/> is retired only when <paramref name="published"/> (the
        /// obligations of the exact committed successor <paramref name="publishedHead"/>) provably
        /// holds every record in it. A null <paramref name="mayDelete"/> is the post-publish path
        /// (the successor is the committed head and is probed for being a direct continuation).
        /// Otherwise the call is the leftover path: it re-affirms no record before reading it, knows
        /// the successor is a direct continuation, leaves scratch siblings to the gated cleanup
        /// below and asks the gate before every file removal.
        /// </summary>
        private static bool TryRetireProvenUnderLease(string rootPath,
            CampaignRevisionReference stateParent, CampaignRevisionReference publishedHead,
            CampaignObligationsBundle published, bool knownDirectContinuation,
            ICheckpointPublicationFiles files,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor, Func<bool> mayDelete,
            out int retired, out bool witnessRetired, out int scratchRetired,
            out int scratchKept, out CampaignGrantAppendFailure failure)
        {
            retired = 0;
            witnessRetired = false;
            scratchRetired = 0;
            scratchKept = 0;
            bool leftover = mayDelete != null;
            string directory = PendingDirectoryPath(rootPath, stateParent);
            if (!files.DirectoryExists(directory))
            {
                failure = CampaignGrantAppendFailure.None;
                return true;
            }
            if (!TryReadPendingRecords(files, directory, stateParent, !leftover, !leftover,
                    out List<PendingEntry> records, out failure)) return false;

            string witnessPath = DropRetirementWitnessPath(directory);
            if (!TryReadDropRetirementWitness(files, witnessPath, stateParent, publishedHead,
                    rootPath, knownDirectContinuation, out DropRetirementWitness durableDropWitness,
                    out bool hasDurableDropWitness, out failure)) return false;

            var latestDropSequences = new Dictionary<string, uint>(StringComparer.Ordinal);
            for (int i = 0; i < records.Count; i++)
                if (records[i].Protective != null &&
                    records[i].Protective.TrySingleEntry(out byte kind, out string key, out _) && kind == 1)
                    latestDropSequences[key] = records[i].Sequence;

            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Protective != null)
                {
                    // A protective record is retired only when the published head holds it at its state or
                    // later (the fold carried it into that head's records). A drop lifetime may instead be
                    // superseded by a later same-key receipt in this exact chain, if that exact receipt is published.
                    if (!published.Records.CoversProtective(records[i].Protective) &&
                        !HasDropLifetimeRetirementProof(records, i, published.Records) &&
                        !HasDropAppendWitness(stateParent, records[i], durableDropWitness) &&
                        !HasExpiredDropRetirementProof(stateParent, records, i, expiredDropReceipts,
                            protectiveCursor, latestDropSequences))
                    {
                        failure = CampaignGrantAppendFailure.NotPublished;
                        return false;
                    }
                    continue;
                }
                GrantEventRecord record = records[i].Grant;
                if (!published.GrantEvents.TryFind(record.OriginCampaignId,
                        record.EventId, out GrantEventRecord held) ||
                    !MatchesExactEvent(held, record))
                {
                    // The committed head does not carry this obligation. Keep every
                    // pending record so the append remains provable.
                    failure = CampaignGrantAppendFailure.NotPublished;
                    return false;
                }
            }

            string[] names = files.ListFiles(directory);
            Array.Sort(names, StringComparer.Ordinal);
            int canonical = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (IsTemporaryName(names[i])) continue;
                if (!TryParsePendingName(names[i], out _, out _))
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                canonical++;
            }
            if (canonical != records.Count)
            {
                // The directory changed between validation and deletion, or holds
                // records this proof did not cover.
                failure = CampaignGrantAppendFailure.CorruptPending;
                return false;
            }
            // Scratch siblings (leftover path only), judged while the canonical records they may
            // copy are still on disk, and removed before them: a stop after the records are gone
            // could no longer prove a copy of a record that only the lifetime proof covered.
            var abandonedScratch = new List<string>();
            if (leftover)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    if (!TryGetAppendScratchBase(names[i], out string baseName)) continue;
                    if (IsAbandonedScratch(files, directory, names[i], baseName, stateParent,
                            published)) abandonedScratch.Add(names[i]);
                    else scratchKept++;
                }
            }
#if CHECKPOINT_DURABILITY_TEST_SEAM
            Action beforeRetirement = BeforePendingRetirementForTesting;
            if (beforeRetirement != null) beforeRetirement();
#endif
            for (int i = 0; i < abandonedScratch.Count; i++)
            {
                string scratch = Path.Combine(directory, abandonedScratch[i]);
                if (!files.FileExists(scratch)) continue;
                if (!mayDelete())
                {
                    failure = CampaignGrantAppendFailure.PublicationBusy;
                    return false;
                }
                files.Delete(scratch);
                scratchRetired++;
            }
            // Delete the suffix first. If one deletion fails, the remaining
            // canonical chain still starts at sequence one and can be validated
            // and retired again without relaxing append replay.
            for (int i = names.Length - 1; i >= 0; i--)
            {
                if (IsTemporaryName(names[i])) continue;
                string path = Path.Combine(directory, names[i]);
                if (!files.FileExists(path)) continue;
                if (leftover && !mayDelete())
                {
                    failure = CampaignGrantAppendFailure.PublicationBusy;
                    return false;
                }
                files.Delete(path);
                retired++;
#if CHECKPOINT_DURABILITY_TEST_SEAM
                Action<int> afterDelete = AfterPendingRetirementDeleteForTesting;
                if (afterDelete != null) afterDelete(retired);
#endif
            }
            if (hasDurableDropWitness && files.FileExists(witnessPath))
            {
                if (leftover && !mayDelete())
                {
                    failure = CampaignGrantAppendFailure.PublicationBusy;
                    return false;
                }
                files.Delete(witnessPath);
                witnessRetired = true;
            }
            if (!leftover)
            {
                if (!TryCleanupDropRetirementWitnessSiblings(files, directory, files.ListFiles(directory)))
                {
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
            }
            else
            {
                // Scratch siblings are inert (they name nothing and pin nothing), so this cleanup is
                // best effort and stops quietly at the gate; the next read of the directory removes them.
                string[] leftovers = files.ListFiles(directory);
                for (int i = 0; i < leftovers.Length; i++)
                {
                    if (!IsDropRetirementWitnessScratchName(leftovers[i])) continue;
                    if (!mayDelete()) break;
                    string scratch = Path.Combine(directory, leftovers[i]);
                    if (files.FileExists(scratch)) files.Delete(scratch);
                }
            }
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool TryReadDropRetirementWitness(ICheckpointPublicationFiles files,
            string path, CampaignRevisionReference stateParent,
            CampaignRevisionReference publishedHead, string rootPath,
            bool knownDirectContinuation,
            out DropRetirementWitness witness, out bool exactWitness,
            out CampaignGrantAppendFailure failure)
        {
            witness = null;
            exactWitness = false;
            failure = CampaignGrantAppendFailure.None;
            try
            {
                if (files.DirectoryExists(path))
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                if (!files.FileExists(path)) return true;
                if (!TryReadFile(files, path, MaximumDropRetirementWitnessBytes,
                        out byte[] bytes) || !TryDecodeDropRetirementWitness(bytes,
                        out DropRetirementWitness decoded) || decoded.ParentHead == null ||
                    !decoded.ParentHead.Equals(stateParent))
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                if (!decoded.PublishedHead.Equals(publishedHead)) return true;
                // The leftover path has already opened its successor and proved the direct
                // continuation; the post-publish path asks the committed head.
                bool directContinuation = knownDirectContinuation;
                if (!knownDirectContinuation &&
                    !TryOpenCommittedContinuationUnderLease(rootPath, files, stateParent,
                        publishedHead, out directContinuation, out failure)) return false;
                if (!directContinuation) return true;
                witness = decoded;
                exactWitness = true;
                return true;
            }
            catch (Exception)
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryOpenCommittedContinuationUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CampaignRevisionReference stateParent,
            CampaignRevisionReference publishedHead, out bool directContinuation,
            out CampaignGrantAppendFailure failure)
        {
            directContinuation = false;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (stateParent == null || publishedHead == null ||
                stateParent.CampaignId != publishedHead.CampaignId ||
                stateParent.Revision == ulong.MaxValue ||
                publishedHead.Revision != stateParent.Revision + 1UL) return true;
            if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(rootPath, publishedHead,
                    files, out CheckpointCommittedSnapshot snapshot,
                    out CheckpointPublicationFailure openFailure))
            {
                failure = MapRootFailure(openFailure);
                return false;
            }
            using (snapshot)
            {
                CampaignLineage lineage = snapshot.Manifest?.Lineage;
                directContinuation = snapshot.Reference.Equals(publishedHead) && lineage != null &&
                    lineage.Kind == CampaignLineageKind.Continue && lineage.Parent != null &&
                    lineage.Parent.Equals(stateParent);
            }
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool HasDropAppendWitness(CampaignRevisionReference stateParent,
            PendingEntry pending, DropRetirementWitness witness)
        {
            if (stateParent == null || pending == null || pending.Protective == null || witness == null ||
                witness.ParentHead == null || !witness.ParentHead.Equals(stateParent) ||
                pending.Sequence == 0 || pending.Sequence > witness.PendingAppendCount ||
                !pending.Protective.TrySingleEntry(out byte kind, out string dropId, out _) || kind != 1 ||
                !CampaignRecords.TryEncode(pending.Protective, out byte[] body, out _)) return false;
            byte[] digest = Hash(body, body.Length);
            foreach (CampaignProtectiveAppendEvent entry in witness.DropEvents)
                if (entry != null && entry.Sequence == pending.Sequence &&
                    string.Equals(entry.DropId, dropId, StringComparison.Ordinal) &&
                    BytesEqual(entry.BodyDigest, digest)) return true;
            return false;
        }

        private static bool HasExpiredDropRetirementProof(CampaignRevisionReference stateParent,
            IReadOnlyList<PendingEntry> records, int retiredIndex,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            IReadOnlyDictionary<string, uint> latestDropSequences)
        {
            if (stateParent == null || records == null || retiredIndex < 0 || retiredIndex >= records.Count ||
                expiredDropReceipts == null || protectiveCursor == null || protectiveCursor.ParentHead == null ||
                !protectiveCursor.ParentHead.Equals(stateParent) || records[retiredIndex].Protective == null ||
                !records[retiredIndex].Protective.TrySingleEntry(out byte kind, out string dropId, out _) || kind != 1)
                return false;
            CampaignDropReceipt pending = records[retiredIndex].Protective.DropReceipts[0];
            if (!CampaignRecords.ContainsExactDropReceipt(expiredDropReceipts, pending) ||
                !protectiveCursor.TryGetDropSequence(dropId, out uint cutSequence)) return false;
            uint currentSequence = 0U;
            if (latestDropSequences != null && latestDropSequences.TryGetValue(dropId, out uint latestSequence))
                currentSequence = latestSequence;
            if (cutSequence == 0U || currentSequence != cutSequence ||
                !protectiveCursor.TryGetLoadedDropEvents(dropId,
                    out IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents)) return false;
            var currentEvents = new List<CampaignProtectiveAppendEvent>();
            CampaignDropReceipt finalReceipt = default(CampaignDropReceipt);
            bool foundFinalReceipt = false;
            for (int i = 0; i < records.Count; i++)
            {
                CampaignRecords entry = records[i].Protective;
                if (entry == null || !entry.TrySingleEntry(out byte entryKind, out string key, out _) ||
                    entryKind != 1 || !string.Equals(key, dropId, StringComparison.Ordinal)) continue;
                if (!CampaignRecords.TryEncode(entry, out byte[] body, out _)) return false;
                currentEvents.Add(new CampaignProtectiveAppendEvent(dropId, records[i].Sequence,
                    Hash(body, body.Length)));
                if (records[i].Sequence == cutSequence)
                {
                    finalReceipt = entry.DropReceipts[0];
                    foundFinalReceipt = true;
                }
            }
            if (!foundFinalReceipt || !CampaignRecords.SameDropReceipt(finalReceipt, pending) ||
                !SameDropAppendEvents(loadedEvents, currentEvents, dropId)) return false;
            if (!CampaignRecords.TryEncode(records[retiredIndex].Protective,
                    out byte[] retiredBody, out _)) return false;
            byte[] retiredDigest = Hash(retiredBody, retiredBody.Length);
            foreach (CampaignProtectiveAppendEvent loadedEvent in loadedEvents)
                if (loadedEvent.Sequence == records[retiredIndex].Sequence &&
                    BytesEqual(loadedEvent.BodyDigest, retiredDigest))
                    return true;
            return false;
        }

        private static bool HasDropLifetimeRetirementProof(IReadOnlyList<PendingEntry> records,
            int retiredIndex, CampaignRecords published)
        {
            if (records == null || published == null || retiredIndex < 0 || retiredIndex >= records.Count ||
                records[retiredIndex].Protective == null ||
                !records[retiredIndex].Protective.TrySingleEntry(out byte kind, out string dropId, out _) || kind != 1)
                return false;
            for (int i = retiredIndex + 1; i < records.Count; i++)
            {
                CampaignRecords later = records[i].Protective;
                if (later == null || !later.TrySingleEntry(out byte laterKind, out string laterDropId, out _) ||
                    laterKind != 1 || !string.Equals(dropId, laterDropId, StringComparison.Ordinal)) continue;
                CampaignDropReceipt successor = later.DropReceipts[0];
                if (records[i].Sequence <= records[retiredIndex].Sequence) continue;
                foreach (CampaignDropReceipt held in published.DropReceipts)
                    if (CampaignRecords.SameDropReceipt(held, successor)) return true;
            }
            return false;
        }

        /// <summary>
        /// Replays the exact current-head append chain while the caller holds the
        /// publication root lease. This internal form deliberately does not
        /// acquire a second lease; specialized publication guards use it before
        /// creating their journal.
        /// </summary>
        internal static bool TryReadTipUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
            => TryReadTipUnderLease(rootPath, expectedHead, files,
                Array.Empty<CampaignDropReceipt>(), null, out tip, out failure);

        internal static bool TryReadTipUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
        {
            tip = null;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (!TryOpenHeadObligations(rootPath, expectedHead, files,
                    out CampaignObligationsBundle headBundle, out failure)) return false;
            if (!TryReadPendingChain(files, PendingDirectoryPath(rootPath, expectedHead),
                    expectedHead, headBundle.GrantEvents,
                    out GrantEventLedger ledger, out int pendingCount,
                    out List<CampaignRecords> protective, out List<uint> protectiveSequences,
                    out Dictionary<string, uint> latestDropSequences,
                    out failure))
                return false;
            ulong nextRevision = expectedHead.Revision == ulong.MaxValue ? 0UL : expectedHead.Revision + 1UL;
            Dictionary<string, CampaignDropReceipt> persistedDropRows = PersistedDropRows(headBundle.Records, protective);
            IReadOnlyList<CampaignDropReceipt> authorizedExpired = CurrentExpiredDropReceipts(
                expectedHead, persistedDropRows, expiredDropReceipts, protectiveCursor,
                latestDropSequences, protective, protectiveSequences, allowLoadedPrefixExtensions: true);
            if (!TryFoldCurrentProtectiveHistory(expectedHead, headBundle.Records, protective, protectiveSequences,
                    nextRevision, authorizedExpired, protectiveCursor,
                    out CampaignRecords history, out _))
            {
                failure = CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }
            // WP-6 stage 2 (iv-b): this attempt's cut of the retire notices. It is taken before TryBuildTip reads the craft custody,
            // and it is bound to the grant ledger bytes this tip carries, the bytes a checkpoint of this attempt publishes.
            CraftRetireNoticeBook.Cut retireCut = CraftRetireNoticeBook.Shared.TakeCut();
            if (!TryBuildTip(expectedHead, headBundle, ledger, pendingCount, protective,
                    history, authorizedExpired, protectiveCursor, out tip, out failure))
                return false;
            CraftRetireNoticeBook.Shared.Bind(retireCut, tip.EncodedObligations);
            return true;
        }

        private static bool TryReadProtectiveCutUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CampaignRecords cut, out CampaignProtectiveAppendCursor cursor,
            out CampaignGrantAppendFailure failure)
        {
            cut = null;
            cursor = null;
            if (!TryOpenHeadObligations(rootPath, expectedHead, files,
                    out CampaignObligationsBundle headBundle, out failure)) return false;
            if (!TryReadPendingRecords(files, PendingDirectoryPath(rootPath, expectedHead),
                    expectedHead, reaffirmFiles: false,
                    out List<PendingEntry> records, out failure)) return false;

            var pendingProtective = new List<CampaignRecords>();
            var pendingSequences = new List<uint>();
            var dropSequences = new Dictionary<string, uint>(StringComparer.Ordinal);
            foreach (CampaignDropReceipt row in headBundle.Records.DropReceipts)
                dropSequences[row.DropId] = 0U;
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Protective == null) continue;
                pendingProtective.Add(records[i].Protective);
                pendingSequences.Add(records[i].Sequence);
                if (records[i].Protective.TrySingleEntry(out byte kind, out string key, out _) && kind == 1)
                    dropSequences[key] = records[i].Sequence;
            }
            Dictionary<string, CampaignDropReceipt> rawDropRows = PersistedDropRows(headBundle.Records, pendingProtective);
            if (!TryBuildDropAppendEvents(records, out List<CampaignProtectiveAppendEvent> dropAppendEvents))
            {
                failure = CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }
            var loadCursor = new CampaignProtectiveAppendCursor(expectedHead, records.Count, dropSequences,
                rawDropRows.Values, dropAppendEvents);
            ulong nextRevision = expectedHead.Revision == ulong.MaxValue ? 0UL : expectedHead.Revision + 1UL;
            if (!TryFoldPersistedProtectiveHistory(headBundle.Records, pendingProtective,
                    nextRevision, out cut, out CampaignObligationsFailure foldFailure))
            {
                if (foldFailure != CampaignObligationsFailure.TooManyRecords ||
                    !TryFoldCurrentProtectiveHistory(expectedHead, headBundle.Records, pendingProtective,
                        pendingSequences, nextRevision, rawDropRows.Values, loadCursor, out cut, out _))
                {
                    cut = null;
                    failure = CampaignGrantAppendFailure.InvalidObligations;
                    return false;
                }
            }
            cursor = loadCursor;
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool TryBuildDropAppendEvents(IReadOnlyList<PendingEntry> records,
            out List<CampaignProtectiveAppendEvent> events)
        {
            events = new List<CampaignProtectiveAppendEvent>();
            if (records == null) return false;
            try
            {
                for (int i = 0; i < records.Count; i++)
                {
                    CampaignRecords entry = records[i].Protective;
                    if (entry == null || !entry.TrySingleEntry(out byte kind, out string key, out _) || kind != 1)
                        continue;
                    if (!CampaignRecords.TryEncode(entry, out byte[] body, out _) || body == null ||
                        body.Length == 0 || body.Length > MaximumProtectiveBodyBytes) return false;
                    events.Add(new CampaignProtectiveAppendEvent(key, records[i].Sequence,
                        Hash(body, body.Length)));
                }
                return true;
            }
            catch (Exception)
            {
                events.Clear();
                return false;
            }
        }

        private static bool SameDropAppendEvents(IReadOnlyList<CampaignProtectiveAppendEvent> expected,
            IReadOnlyList<CampaignProtectiveAppendEvent> current, string dropId)
        {
            if (expected == null || current == null || string.IsNullOrEmpty(dropId)) return false;
            var currentForDrop = new List<CampaignProtectiveAppendEvent>();
            foreach (CampaignProtectiveAppendEvent entry in current)
                if (entry != null && string.Equals(entry.DropId, dropId, StringComparison.Ordinal))
                    currentForDrop.Add(entry);
            if (expected.Count != currentForDrop.Count) return false;
            for (int i = 0; i < expected.Count; i++)
                if (expected[i] == null || currentForDrop[i] == null ||
                    !string.Equals(expected[i].DropId, dropId, StringComparison.Ordinal) ||
                    expected[i].Sequence != currentForDrop[i].Sequence ||
                    !BytesEqual(expected[i].BodyDigest, currentForDrop[i].BodyDigest)) return false;
            return true;
        }

        private static bool IsDropAppendPrefix(IReadOnlyList<CampaignProtectiveAppendEvent> expected,
            IReadOnlyList<CampaignProtectiveAppendEvent> current, string dropId)
        {
            if (expected == null || current == null || string.IsNullOrEmpty(dropId)) return false;
            var currentForDrop = new List<CampaignProtectiveAppendEvent>();
            foreach (CampaignProtectiveAppendEvent entry in current)
                if (entry != null && string.Equals(entry.DropId, dropId, StringComparison.Ordinal))
                    currentForDrop.Add(entry);
            if (expected.Count > currentForDrop.Count) return false;
            for (int i = 0; i < expected.Count; i++)
                if (expected[i] == null || currentForDrop[i] == null ||
                    !string.Equals(expected[i].DropId, dropId, StringComparison.Ordinal) ||
                    expected[i].Sequence != currentForDrop[i].Sequence ||
                    !BytesEqual(expected[i].BodyDigest, currentForDrop[i].BodyDigest)) return false;
            return true;
        }

        private static int CompareDropAppendEvent(CampaignProtectiveAppendEvent left,
            CampaignProtectiveAppendEvent right)
        {
            int key = string.CompareOrdinal(left == null ? null : left.DropId,
                right == null ? null : right.DropId);
            if (key != 0) return key;
            uint leftSequence = left == null ? 0U : left.Sequence;
            uint rightSequence = right == null ? 0U : right.Sequence;
            return leftSequence < rightSequence ? -1 : leftSequence > rightSequence ? 1 : 0;
        }

        private static bool RecordsContainDrop(CampaignRecords records, string dropId)
        {
            if (records == null || string.IsNullOrEmpty(dropId)) return false;
            foreach (CampaignDropReceipt row in records.DropReceipts)
                if (string.Equals(row.DropId, dropId, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string DropRetirementWitnessPath(string pendingDirectory)
            => Path.Combine(pendingDirectory, DropRetirementWitnessFileName);

        private static string DropRetirementWitnessTemporaryPath(string path)
            => path + ".tmp-00000000000000000000000000000000";

        private static bool ClearDropRetirementWitness(ICheckpointPublicationFiles files,
            string directory, CampaignRevisionReference stateParent,
            out CampaignGrantAppendFailure failure)
        {
            failure = CampaignGrantAppendFailure.None;
            string path = DropRetirementWitnessPath(directory);
            string temporary = DropRetirementWitnessTemporaryPath(path);
            try
            {
                if (!files.DirectoryExists(directory)) return true;
                if (files.DirectoryExists(path) ||
                    (files.FileExists(path) &&
                     (!TryReadFile(files, path, MaximumDropRetirementWitnessBytes, out byte[] bytes) ||
                      !TryDecodeDropRetirementWitness(bytes, out DropRetirementWitness existing) ||
                      existing.ParentHead == null || !existing.ParentHead.Equals(stateParent))))
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                if (files.FileExists(path)) files.Delete(path);
                if (files.FileExists(temporary)) files.Delete(temporary);
                if (!TryCleanupDropRetirementWitnessSiblings(files, directory, files.ListFiles(directory)))
                {
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                failure = CampaignGrantAppendFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryCleanupDropRetirementWitnessSiblings(
            ICheckpointPublicationFiles files, string directory, string[] names)
        {
            if (files == null || string.IsNullOrEmpty(directory) || names == null) return false;
            try
            {
                for (int i = 0; i < names.Length; i++)
                {
                    if (!IsDropRetirementWitnessScratchName(names[i])) continue;
                    string path = Path.Combine(directory, names[i]);
                    if (files.FileExists(path)) files.Delete(path);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryInstallDropRetirementWitness(ICheckpointPublicationFiles files,
            string path, CampaignRevisionReference stateParent, byte[] bytes)
        {
            if (files == null || string.IsNullOrEmpty(path) || stateParent == null || bytes == null ||
                bytes.Length == 0 || bytes.Length > MaximumDropRetirementWitnessBytes) return false;
            if (!TryDecodeDropRetirementWitness(bytes, out DropRetirementWitness incoming) ||
                incoming.ParentHead == null || !incoming.ParentHead.Equals(stateParent)) return false;
            string temporary = DropRetirementWitnessTemporaryPath(path);
            try
            {
                if (files.FileExists(path))
                {
                    if (!TryReadFile(files, path, MaximumDropRetirementWitnessBytes,
                            out byte[] existing) ||
                        !TryDecodeDropRetirementWitness(existing, out DropRetirementWitness prior) ||
                        prior.ParentHead == null || !prior.ParentHead.Equals(stateParent)) return false;
                    if (BytesEqual(existing, bytes))
                    {
                        if (!TryCleanupDropRetirementWitnessSiblings(files,
                                Path.GetDirectoryName(path), files.ListFiles(Path.GetDirectoryName(path))))
                            return false;
                        return CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                            path, bytes, MaximumDropRetirementWitnessBytes);
                    }
                    // The publication lease caller has already rechecked that this parent is still current.
                    files.Delete(path);
                }
                if (files.FileExists(temporary)) files.Delete(temporary);
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                    files.FlushToDisk(stream);
                }
                try { files.Move(temporary, path); }
                catch (Exception)
                {
                    return TryReadFile(files, path, MaximumDropRetirementWitnessBytes,
                            out byte[] uncertain) && BytesEqual(uncertain, bytes) &&
                        CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                            path, bytes, MaximumDropRetirementWitnessBytes);
                }
                return TryReadFile(files, path, MaximumDropRetirementWitnessBytes,
                        out byte[] stored) && BytesEqual(stored, bytes) &&
                    CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        path, bytes, MaximumDropRetirementWitnessBytes);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryEncodeDropRetirementWitness(DropRetirementWitness witness,
            out byte[] bytes)
        {
            bytes = null;
            if (witness == null || witness.ParentHead == null || witness.PublishedHead == null ||
                witness.ParentHead.CampaignId != witness.PublishedHead.CampaignId ||
                witness.ParentHead.Revision == ulong.MaxValue ||
                witness.PublishedHead.Revision != witness.ParentHead.Revision + 1UL ||
                witness.PendingAppendCount < 1 || witness.PendingAppendCount > MaximumPendingAppends ||
                witness.DropEvents.Count < 1 || witness.DropEvents.Count > MaximumPendingAppends ||
                !CampaignLineageCodec.TryEncodeReference(witness.ParentHead,
                    out byte[] parent, out _) ||
                !CampaignLineageCodec.TryEncodeReference(witness.PublishedHead,
                    out byte[] published, out _)) return false;

            witness.DropEvents.Sort(CompareDropAppendEvent);
            var byDrop = new SortedDictionary<string, List<CampaignProtectiveAppendEvent>>(StringComparer.Ordinal);
            foreach (CampaignProtectiveAppendEvent entry in witness.DropEvents)
            {
                if (entry == null || !IsCanonicalDropId(entry.DropId) || entry.Sequence == 0 ||
                    entry.Sequence > witness.PendingAppendCount || entry.BodyDigest == null ||
                    entry.BodyDigest.Length != DropRetirementWitnessDigestBytes) return false;
                if (!byDrop.TryGetValue(entry.DropId, out List<CampaignProtectiveAppendEvent> events))
                {
                    events = new List<CampaignProtectiveAppendEvent>();
                    byDrop.Add(entry.DropId, events);
                }
                if (events.Count > 0 && events[events.Count - 1].Sequence >= entry.Sequence) return false;
                events.Add(entry);
            }
            if (byDrop.Count > MaximumPendingAppends) return false;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(DropRetirementWitnessMagic);
                    writer.Write(DropRetirementWitnessVersion);
                    writer.Write(parent);
                    writer.Write(published);
                    writer.Write((uint)witness.PendingAppendCount);
                    writer.Write((uint)byDrop.Count);
                    foreach (KeyValuePair<string, List<CampaignProtectiveAppendEvent>> group in byDrop)
                    {
                        byte[] key = Encoding.ASCII.GetBytes(group.Key);
                        writer.Write((byte)key.Length);
                        writer.Write(key);
                        writer.Write((ushort)group.Value.Count);
                        foreach (CampaignProtectiveAppendEvent entry in group.Value)
                        {
                            writer.Write(entry.Sequence);
                            writer.Write(entry.BodyDigest);
                        }
                    }
                    writer.Flush();
                    byte[] payload = stream.ToArray();
                    if (payload.Length + DropRetirementWitnessDigestBytes >
                        MaximumDropRetirementWitnessBytes) return false;
                    byte[] digest = Hash(payload, payload.Length);
                    bytes = new byte[payload.Length + digest.Length];
                    Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
                    Buffer.BlockCopy(digest, 0, bytes, payload.Length, digest.Length);
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryDecodeDropRetirementWitness(byte[] bytes,
            out DropRetirementWitness witness)
        {
            witness = null;
            if (bytes == null || bytes.Length < 5 + 2 * CampaignLineageCodec.ReferenceSize + 8 +
                    DropRetirementWitnessDigestBytes || bytes.Length > MaximumDropRetirementWitnessBytes)
                return false;
            int payloadLength = bytes.Length - DropRetirementWitnessDigestBytes;
            byte[] digest = Hash(bytes, payloadLength);
            for (int i = 0; i < digest.Length; i++)
                if (bytes[payloadLength + i] != digest[i]) return false;
            for (int i = 0; i < DropRetirementWitnessMagic.Length; i++)
                if (bytes[i] != DropRetirementWitnessMagic[i]) return false;
            if (bytes[4] != DropRetirementWitnessVersion) return false;

            try
            {
                int offset = 5;
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(bytes, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference parent, out _)) return false;
                Buffer.BlockCopy(bytes, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference published, out _)) return false;
                uint pendingCount = ReadUInt32(bytes, offset);
                offset += sizeof(uint);
                uint groupCount = ReadUInt32(bytes, offset);
                offset += sizeof(uint);
                if (pendingCount < 1 || pendingCount > MaximumPendingAppends || groupCount < 1 ||
                    groupCount > pendingCount || parent.CampaignId != published.CampaignId ||
                    parent.Revision == ulong.MaxValue || published.Revision != parent.Revision + 1UL)
                    return false;
                var result = new DropRetirementWitness
                {
                    ParentHead = parent,
                    PublishedHead = published,
                    PendingAppendCount = (int)pendingCount
                };
                string previousId = null;
                int totalEvents = 0;
                for (uint i = 0; i < groupCount; i++)
                {
                    if (offset >= payloadLength) return false;
                    int keyLength = bytes[offset++];
                    if (keyLength < 1 || keyLength > CampaignRecords.MaximumDropIdBytes ||
                        offset + keyLength + sizeof(ushort) > payloadLength) return false;
                    string key = Encoding.ASCII.GetString(bytes, offset, keyLength);
                    offset += keyLength;
                    if (!IsCanonicalDropId(key) ||
                        (previousId != null && string.CompareOrdinal(previousId, key) >= 0)) return false;
                    previousId = key;
                    int eventCount = ReadUInt16(bytes, offset);
                    offset += sizeof(ushort);
                    if (eventCount < 1 || eventCount > pendingCount - totalEvents) return false;
                    uint previousSequence = 0U;
                    for (int j = 0; j < eventCount; j++)
                    {
                        if (offset + sizeof(uint) + DropRetirementWitnessDigestBytes > payloadLength) return false;
                        uint sequence = ReadUInt32(bytes, offset);
                        offset += sizeof(uint);
                        if (sequence == 0 || sequence > pendingCount || sequence <= previousSequence) return false;
                        previousSequence = sequence;
                        var bodyDigest = new byte[DropRetirementWitnessDigestBytes];
                        Buffer.BlockCopy(bytes, offset, bodyDigest, 0, bodyDigest.Length);
                        offset += bodyDigest.Length;
                        result.DropEvents.Add(new CampaignProtectiveAppendEvent(key, sequence, bodyDigest));
                        totalEvents++;
                    }
                }
                if (offset != payloadLength || totalEvents == 0) return false;
                witness = result;
                return true;
            }
            catch (Exception)
            {
                witness = null;
                return false;
            }
        }

        private static bool IsCanonicalDropId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > CampaignRecords.MaximumDropIdBytes) return false;
            foreach (char c in value)
                if (c < 0x21 || c > 0x7E) return false;
            return Encoding.ASCII.GetByteCount(value) == value.Length;
        }

        /// <summary>
        /// Opens the exact committed head named by the caller and decodes its
        /// obligations component. The publication lease serializes this read with
        /// every cooperative writer.
        /// </summary>
        private static bool TryOpenHeadObligations(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CampaignObligationsBundle bundle, out CampaignGrantAppendFailure failure)
        {
            bundle = null;
            failure = CampaignGrantAppendFailure.InvalidHead;
            if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(rootPath,
                    expectedHead, files, out CheckpointCommittedSnapshot snapshot,
                    out CheckpointPublicationFailure openFailure))
            {
                failure = openFailure == CheckpointPublicationFailure.HeadMissing
                    ? CampaignGrantAppendFailure.HeadMissing
                    : MapRootFailure(openFailure);
                return false;
            }
            using (snapshot)
                return TryDecodeContainerObligations(snapshot.Manifest, snapshot.OpenComponentRead,
                    expectedHead, out bundle, out failure);
        }

        /// <summary>
        /// Decodes the obligations component of one already verified container and
        /// checks that it names the exact campaign and revision the caller expects.
        /// </summary>
        private static bool TryDecodeContainerObligations(CheckpointManifest manifest,
            Func<CheckpointComponentReference, Stream> openComponent,
            CampaignRevisionReference expected, out CampaignObligationsBundle bundle,
            out CampaignGrantAppendFailure failure)
        {
            bundle = null;
            failure = CampaignGrantAppendFailure.InvalidObligations;
            if (manifest == null || manifest.Lineage == null ||
                manifest.Lineage.CampaignId != expected.CampaignId ||
                manifest.Lineage.Revision != expected.Revision ||
                manifest.GetComponent(3) == null) return false;
            if (!TryReadComponent(openComponent, manifest.GetComponent(3),
                    (int)CheckpointManifest.MaxGrantLedgerBytes, out byte[] bytes)) return false;
            if (!CampaignObligationsCodec.TryDecode(bytes,
                    out CampaignObligationsBundle decoded, out _) ||
                decoded == null || decoded.CampaignId != expected.CampaignId ||
                decoded.GrantEvents == null ||
                decoded.GrantEvents.CampaignId != expected.CampaignId ||
                decoded.ArtifactCustody == null ||
                decoded.ArtifactCustody.CampaignId != expected.CampaignId) return false;
            bundle = decoded;
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        /// <summary>
        /// Replays every pending append file onto the exact head ledger. Any gap,
        /// duplicate, wrong-parent record or undecodable byte refuses the chain.
        /// </summary>
        private static bool TryReadPendingChain(ICheckpointPublicationFiles files,
            string directory, CampaignRevisionReference expectedHead,
            GrantEventLedger baseLedger, out GrantEventLedger tip, out int pendingCount,
            out List<CampaignRecords> protective, out List<uint> protectiveSequences,
            out Dictionary<string, uint> latestDropSequences,
            out CampaignGrantAppendFailure failure)
        {
            tip = baseLedger;
            pendingCount = 0;
            protective = new List<CampaignRecords>();
            protectiveSequences = new List<uint>();
            latestDropSequences = new Dictionary<string, uint>(StringComparer.Ordinal);
            if (!TryReadPendingRecords(files, directory, expectedHead,
                    out List<PendingEntry> records, out failure)) return false;
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Grant != null)
                {
                    if (!tip.TryAdd(records[i].Grant, out GrantEventLedger extended,
                            out DurableGrantFailure addFailure))
                    {
                        failure = Map(addFailure);
                        return false;
                    }
                    tip = extended;
                }
                else
                {
                    protective.Add(records[i].Protective);
                    protectiveSequences.Add(records[i].Sequence);
                    if (records[i].Protective.TrySingleEntry(out byte kind, out string key, out _) && kind == 1)
                        latestDropSequences[key] = records[i].Sequence;
                }
                pendingCount = i + 1;
            }
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        /// <summary>One pending file, read: a grant event (version 1) or a protective single-entry set (version 2).</summary>
        private sealed class PendingEntry
        {
            public GrantEventRecord Grant;
            public CampaignRecords Protective;
            public uint Sequence;
        }

        private sealed class DropRetirementWitness
        {
            internal CampaignRevisionReference ParentHead;
            internal CampaignRevisionReference PublishedHead;
            internal int PendingAppendCount;
            internal readonly List<CampaignProtectiveAppendEvent> DropEvents =
                new List<CampaignProtectiveAppendEvent>();
        }

        /// <summary>
        /// Reads and shape-checks every pending record without replaying ordinals.
        /// This is the retirement proof's input: each record is self-contained, and
        /// the committed head must hold the same event.
        /// </summary>
        private static bool TryReadPendingRecords(ICheckpointPublicationFiles files,
            string directory, CampaignRevisionReference expectedHead,
            out List<PendingEntry> records, out CampaignGrantAppendFailure failure)
            => TryReadPendingRecords(files, directory, expectedHead, reaffirmFiles: true,
                out records, out failure);

        private static bool TryReadPendingRecords(ICheckpointPublicationFiles files,
            string directory, CampaignRevisionReference expectedHead, bool reaffirmFiles,
            out List<PendingEntry> records, out CampaignGrantAppendFailure failure)
            => TryReadPendingRecords(files, directory, expectedHead, reaffirmFiles,
                true, out records, out failure);

        /// <summary>
        /// <paramref name="cleanScratch"/> false leaves the inert witness scratch siblings alone: the
        /// leftover retirement asks its gate before it removes any file, so it reads without
        /// removing anything.
        /// </summary>
        private static bool TryReadPendingRecords(ICheckpointPublicationFiles files,
            string directory, CampaignRevisionReference expectedHead, bool reaffirmFiles,
            bool cleanScratch, out List<PendingEntry> records,
            out CampaignGrantAppendFailure failure)
        {
            records = new List<PendingEntry>();
            failure = CampaignGrantAppendFailure.None;
            if (!files.DirectoryExists(directory)) return true;
            string campaignDirectory = Path.GetDirectoryName(directory);
            if (!IsSafeDirectory(campaignDirectory) || !IsSafeDirectory(directory))
            {
                failure = CampaignGrantAppendFailure.CorruptPending;
                return false;
            }

            string[] names = files.ListFiles(directory);
            if (cleanScratch)
            {
                if (!TryCleanupDropRetirementWitnessSiblings(files, directory, names))
                {
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
                names = files.ListFiles(directory);
            }
            if (names.Length > MaximumPendingAppends + 64)
            {
                failure = CampaignGrantAppendFailure.PendingLimitReached;
                return false;
            }
            Array.Sort(names, StringComparer.Ordinal);
            var seenEventIds = new HashSet<Guid>();
            var seenDropBodies = new Dictionary<Guid, byte[]>();
            int position = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], DropRetirementWitnessFileName, StringComparison.Ordinal))
                {
                    string witnessPath = Path.Combine(directory, names[i]);
                    if (!TryReadFile(files, witnessPath, MaximumDropRetirementWitnessBytes,
                            out byte[] witnessBytes) ||
                        !TryDecodeDropRetirementWitness(witnessBytes,
                            out DropRetirementWitness witness) || witness.ParentHead == null ||
                        !witness.ParentHead.Equals(expectedHead))
                    {
                        failure = CampaignGrantAppendFailure.CorruptPending;
                        return false;
                    }
                    continue;
                }
                // A crashed writer may leave its flushed sibling behind. It is inert
                // evidence: only an exact temporary name is skipped, never an unknown
                // record name.
                if (IsTemporaryName(names[i])) continue;
                position++;
                if (!TryParsePendingName(names[i], out uint sequence, out Guid eventId) ||
                    sequence != (uint)position)
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                string path = Path.Combine(directory, names[i]);
                if (!TryReadFile(files, path, MaximumRecordBytes, out byte[] bytes) || bytes == null ||
                    bytes.Length < 5)
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                if (bytes[4] == ProtectiveRecordVersion)
                {
                    // Drop identity counters restart at load. The same exact old receipt may therefore be appended
                    // again at a later sequence, while every other duplicate id or body collision remains corrupt.
                    if (!TryDecodeProtectiveRecord(bytes, out CampaignRevisionReference protectiveParent,
                            out uint protectiveSequence, out byte[] body, out CampaignRecords entry) ||
                        !protectiveParent.Equals(expectedHead) || protectiveSequence != sequence ||
                        entry.CampaignId != expectedHead.CampaignId || ProtectiveEventId(body) != eventId ||
                        !entry.TrySingleEntry(out byte protectiveKind, out _, out _))
                    {
                        failure = CampaignGrantAppendFailure.CorruptPending;
                        return false;
                    }
                    if (!seenEventIds.Add(eventId))
                    {
                        if (protectiveKind != 1 || !seenDropBodies.TryGetValue(eventId, out byte[] previousBody) ||
                            !BytesEqual(previousBody, body))
                        {
                            failure = CampaignGrantAppendFailure.CorruptPending;
                            return false;
                        }
                    }
                    else if (protectiveKind == 1)
                    {
                        seenDropBodies.Add(eventId, (byte[])body.Clone());
                    }
                    if (reaffirmFiles && !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                            path, bytes, MaximumRecordBytes))
                    {
                        failure = CampaignGrantAppendFailure.StorageFailure;
                        return false;
                    }
                    records.Add(new PendingEntry { Protective = entry, Sequence = sequence });
                    continue;
                }
                if (!TryDecodeRecord(bytes, out CampaignRevisionReference parent,
                        out uint storedSequence, out GrantEventLedger eventLedger) ||
                    !parent.Equals(expectedHead) || storedSequence != sequence ||
                    eventLedger.CampaignId != expectedHead.CampaignId ||
                    eventLedger.Count != 1)
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                GrantEventRecord grant = eventLedger.GetEvent(0);
                if (grant == null || grant.EventId != eventId ||
                    grant.OriginCampaignId != expectedHead.CampaignId || !seenEventIds.Add(eventId))
                {
                    failure = CampaignGrantAppendFailure.CorruptPending;
                    return false;
                }
                if (reaffirmFiles && !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        path, bytes, MaximumRecordBytes))
                {
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    return false;
                }
                records.Add(new PendingEntry { Grant = grant, Sequence = sequence });
            }
            return true;
        }

        private static bool TryBuildResult(CampaignRevisionReference parentHead,
            CampaignObligationsBundle headBundle, GrantEventLedger ledger, int pendingCount,
            IReadOnlyList<CampaignRecords> protective,
            CampaignRecords protectiveOverride,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            GrantEventRecord appended, bool alreadyPresent,
            out CampaignGrantAppendResult result, out CampaignGrantAppendFailure failure)
        {
            result = null;
            if (!TryBuildTip(parentHead, headBundle, ledger, pendingCount, protective,
                    protectiveOverride, expiredDropReceipts, protectiveCursor,
                    out CampaignGrantTip tip, out failure)) return false;
            result = new CampaignGrantAppendResult(tip, appended, alreadyPresent);
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        private static bool TryBuildTip(CampaignRevisionReference parentHead,
            CampaignObligationsBundle headBundle, GrantEventLedger ledger,
            int pendingCount, IReadOnlyList<CampaignRecords> protective,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
            => TryBuildTip(parentHead, headBundle, ledger, pendingCount, protective, null,
                Array.Empty<CampaignDropReceipt>(), null, out tip, out failure);

        private static bool TryBuildTip(CampaignRevisionReference parentHead,
            CampaignObligationsBundle headBundle, GrantEventLedger ledger,
            int pendingCount, IReadOnlyList<CampaignRecords> protective, CampaignRecords protectiveOverride,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            out CampaignGrantTip tip, out CampaignGrantAppendFailure failure)
        {
            tip = null;
            failure = CampaignGrantAppendFailure.InvalidObligations;
            if (headBundle == null || ledger == null ||
                ledger.CampaignId != headBundle.CampaignId) return false;
            // The story-item and craft custody sections are the head's own unless this process runs
            // the host's game of this campaign, whose live record and live held materials are then the
            // next checkpoint's.
            // The host's records are the head's unless this process has live ones, which the next checkpoint
            // then carries. A parent at the last revision has no next revision to floor the records at.
            // The head's protective records first take every pending protective append in sequence order. A
            // refused fold (duplicate key or backward state) refuses the tip, so no checkpoint carries it.
            ulong nextRevision = parentHead == null || parentHead.Revision == ulong.MaxValue
                ? 0UL : parentHead.Revision + 1UL;
            CampaignRecords headRecords = protectiveOverride;
            if (headRecords == null && !TryFoldPersistedProtectiveHistory(headBundle.Records, protective,
                    nextRevision, out headRecords, out CampaignObligationsFailure foldFailure))
            {
                failure = CampaignGrantAppendFailure.InvalidObligations;
                tip = null;
                return false;
            }
            CampaignRecords records = parentHead == null || parentHead.Revision == ulong.MaxValue
                ? headRecords
                : CampaignRecordsTipSource.Merge(headRecords, parentHead.Revision + 1UL);
            // Finished protective rows that the published head already holds are pruned (save design 3.5 step 5).
            // Rows whose completion the published head does not hold are kept.
            if (records != null && CampaignProtectiveRecords.TryPrune(records, headBundle.Records,
                    expiredDropReceipts, out CampaignRecords pruned))
                records = pruned;
            if (!CraftPayerCustodyTipSource.TryMerge(headBundle.CraftCustody,
                    out CraftPayerCustodyLedger craftCustody))
            {
                // Keep the last committed checkpoint usable. Publishing the stale head section after a partial native refund
                // could save the personal credit while still carrying the original refundable materials.
                failure = CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }
            if (!CampaignObligationsBundle.TryCreate(headBundle.CampaignId, ledger,
                    headBundle.ArtifactCustody, StoryQuestItemTipSource.Merge(headBundle.StoryItems),
                    craftCustody, records,
                    out CampaignObligationsBundle obligations,
                    out CampaignObligationsFailure bundleFailure))
            {
                failure = bundleFailure == CampaignObligationsFailure.TooManyBytes
                    ? CampaignGrantAppendFailure.TooManyBytes
                    : CampaignGrantAppendFailure.InvalidObligations;
                return false;
            }
            if (!CampaignObligationsCodec.TryEncode(obligations,
                    out byte[] encoded, out _))
            {
                failure = CampaignGrantAppendFailure.TooManyBytes;
                return false;
            }
            tip = new CampaignGrantTip(parentHead, ledger, obligations, encoded,
                pendingCount, expiredDropReceipts, protectiveCursor);
            failure = CampaignGrantAppendFailure.None;
            return true;
        }

        // Every pending protective row being replayed here predates the current runtime, which has not yet bound its
        // pickup lifetime. For drop keys only, retain the most recent persisted receipt as the load snapshot. Non-drop
        // transitions still use the strict forward-only fold. New in-session writes use TryAppendProtectiveUnderLease's
        // separate exact-snapshot check before this historical replay is extended.
        private static bool TryFoldPersistedProtectiveHistory(CampaignRecords head,
            IReadOnlyList<CampaignRecords> pending, ulong nextRevision,
            out CampaignRecords folded, out CampaignObligationsFailure failure)
        {
            folded = head;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (head == null || pending == null) return false;
            foreach (CampaignRecords entry in pending)
            {
                if (entry == null || !entry.TrySingleEntry(out byte kind, out string key, out _) ||
                    entry.CampaignId != head.CampaignId) return false;
                if (kind == 1)
                {
                    CampaignDropReceipt incoming = entry.DropReceipts[0];
                    bool identical = false;
                    foreach (CampaignDropReceipt existing in folded.DropReceipts)
                        if (existing.DropId == key && CampaignRecords.SameDropReceipt(existing, incoming))
                        { identical = true; break; }
                    if (identical) continue;
                }
                IReadOnlyCollection<CampaignDropReceipt> replaceable = kind == 1
                    ? folded.DropReceipts : Array.Empty<CampaignDropReceipt>();
                if (!CampaignRecords.TryFold(folded, new[] { entry }, nextRevision, replaceable,
                        out folded, out failure)) return false;
            }
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static IReadOnlyList<CampaignDropReceipt> CurrentExpiredDropReceipts(
            CampaignRevisionReference expectedHead, IReadOnlyDictionary<string, CampaignDropReceipt> persistedDropRows,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            IReadOnlyDictionary<string, uint> latestDropSequences,
            IReadOnlyList<CampaignRecords> protective,
            IReadOnlyList<uint> protectiveSequences,
            bool allowLoadedPrefixExtensions)
        {
            var authorized = new List<CampaignDropReceipt>();
            if (expectedHead == null || persistedDropRows == null || expiredDropReceipts == null ||
                protectiveCursor == null || protectiveCursor.ParentHead == null ||
                !protectiveCursor.ParentHead.Equals(expectedHead)) return authorized;
            if (protective == null || protectiveSequences == null || protective.Count != protectiveSequences.Count)
                return authorized;
            var currentEvents = new List<CampaignProtectiveAppendEvent>();
            try
            {
                for (int i = 0; i < protective.Count; i++)
                {
                    CampaignRecords entry = protective[i];
                    if (entry == null || !entry.TrySingleEntry(out byte kind, out string dropId, out _) || kind != 1)
                        continue;
                    if (!CampaignRecords.TryEncode(entry, out byte[] body, out _) || body == null || body.Length == 0)
                        return Array.Empty<CampaignDropReceipt>();
                    currentEvents.Add(new CampaignProtectiveAppendEvent(dropId, protectiveSequences[i],
                        Hash(body, body.Length)));
                }
            }
            catch (Exception) { return Array.Empty<CampaignDropReceipt>(); }

            var candidates = new Dictionary<string, CampaignDropReceipt>(StringComparer.Ordinal);
            foreach (CampaignDropReceipt requested in expiredDropReceipts)
                if (CampaignRecords.ContainsExactDropReceipt(protectiveCursor.LoadedDropReceipts, requested))
                    candidates[requested.DropId] = requested;
            if (allowLoadedPrefixExtensions)
                foreach (CampaignDropReceipt loaded in protectiveCursor.LoadedDropReceipts)
                    candidates[loaded.DropId] = loaded;

            foreach (CampaignDropReceipt candidate in candidates.Values)
            {
                if (!protectiveCursor.TryGetDropSequence(candidate.DropId, out uint cutSequence) ||
                    !persistedDropRows.TryGetValue(candidate.DropId, out CampaignDropReceipt persisted)) continue;
                uint currentSequence = 0U;
                if (latestDropSequences != null && latestDropSequences.TryGetValue(candidate.DropId,
                        out uint pendingSequence)) currentSequence = pendingSequence;
                if (currentSequence == cutSequence && CampaignRecords.SameDropReceipt(persisted, candidate))
                {
                    authorized.Add(candidate);
                    continue;
                }
                if (!allowLoadedPrefixExtensions || currentSequence <= cutSequence) continue;
                IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents =
                    Array.Empty<CampaignProtectiveAppendEvent>();
                if (protectiveCursor.TryGetLoadedDropEvents(candidate.DropId,
                        out IReadOnlyList<CampaignProtectiveAppendEvent> foundEvents)) loadedEvents = foundEvents;
                else if (cutSequence != 0U) continue;
                if (loadedEvents.Count > 0 && loadedEvents[loadedEvents.Count - 1].Sequence != cutSequence) continue;
                if (!IsDropAppendPrefix(loadedEvents, currentEvents, candidate.DropId)) continue;
                authorized.Add(candidate);
            }
            return authorized;
        }

        private static IReadOnlyList<CampaignDropReceipt> WithoutDropReceipt(
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts, CampaignRecords entry)
        {
            if (expiredDropReceipts == null || expiredDropReceipts.Count == 0 || entry == null ||
                !entry.TrySingleEntry(out byte kind, out string key, out _) || kind != 1)
                return expiredDropReceipts == null
                    ? Array.Empty<CampaignDropReceipt>()
                    : new List<CampaignDropReceipt>(expiredDropReceipts);
            var remaining = new List<CampaignDropReceipt>();
            foreach (CampaignDropReceipt row in expiredDropReceipts)
                if (!string.Equals(row.DropId, key, StringComparison.Ordinal)) remaining.Add(row);
            return remaining;
        }

        private static Dictionary<string, CampaignDropReceipt> PersistedDropRows(CampaignRecords head,
            IReadOnlyList<CampaignRecords> pending)
        {
            var rows = new Dictionary<string, CampaignDropReceipt>(StringComparer.Ordinal);
            if (head != null)
                foreach (CampaignDropReceipt row in head.DropReceipts) rows[row.DropId] = row;
            if (pending != null)
                foreach (CampaignRecords entry in pending)
                    if (entry != null && entry.TrySingleEntry(out byte kind, out _, out _) && kind == 1)
                    {
                        CampaignDropReceipt row = entry.DropReceipts[0];
                        rows[row.DropId] = row;
                    }
            return rows;
        }

        private static bool TryFoldCurrentProtectiveHistory(CampaignRevisionReference expectedHead,
            CampaignRecords head,
            IReadOnlyList<CampaignRecords> pending, IReadOnlyList<uint> pendingSequences,
            ulong nextRevision, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor protectiveCursor,
            out CampaignRecords folded, out CampaignObligationsFailure failure)
        {
            folded = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (expectedHead == null || head == null || expectedHead.CampaignId != head.CampaignId ||
                pending == null || pendingSequences == null || pending.Count != pendingSequences.Count ||
                expiredDropReceipts == null) return false;
            var expiredRows = new Dictionary<string, CampaignDropReceipt>(StringComparer.Ordinal);
            foreach (CampaignDropReceipt row in expiredDropReceipts)
                if (protectiveCursor != null && protectiveCursor.ParentHead != null &&
                    protectiveCursor.ParentHead.Equals(expectedHead) &&
                    CampaignRecords.ContainsExactDropReceipt(protectiveCursor.LoadedDropReceipts, row))
                    expiredRows[row.DropId] = row;
            var currentDropEvents = new List<CampaignProtectiveAppendEvent>();
            for (int i = 0; i < pending.Count; i++)
            {
                CampaignRecords entry = pending[i];
                if (entry == null || !entry.TrySingleEntry(out byte kind, out string key, out _) || kind != 1)
                    continue;
                if (!CampaignRecords.TryEncode(entry, out byte[] body, out _) || body == null || body.Length == 0 ||
                    pendingSequences[i] == 0U)
                {
                    failure = CampaignObligationsFailure.InvalidContainer;
                    return false;
                }
                currentDropEvents.Add(new CampaignProtectiveAppendEvent(key, pendingSequences[i],
                    Hash(body, body.Length)));
            }
            var expiredKeys = new HashSet<string>(StringComparer.Ordinal);
            if (protectiveCursor != null && protectiveCursor.ParentHead != null &&
                protectiveCursor.ParentHead.Equals(expectedHead))
                foreach (KeyValuePair<string, CampaignDropReceipt> expired in expiredRows)
                {
                    if (!protectiveCursor.TryGetDropSequence(expired.Key, out uint cutSequence)) continue;
                    IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents =
                        Array.Empty<CampaignProtectiveAppendEvent>();
                    if (protectiveCursor.TryGetLoadedDropEvents(expired.Key,
                            out IReadOnlyList<CampaignProtectiveAppendEvent> foundEvents))
                        loadedEvents = foundEvents;
                    else if (cutSequence != 0U) continue;
                    if (loadedEvents.Count > 0 && loadedEvents[loadedEvents.Count - 1].Sequence != cutSequence)
                        continue;
                    if (!IsDropAppendPrefix(loadedEvents, currentDropEvents, expired.Key)) continue;
                    expiredKeys.Add(expired.Key);
                }
            var drops = new List<CampaignDropReceipt>();
            foreach (CampaignDropReceipt row in head.DropReceipts)
                if (!expiredKeys.Contains(row.DropId)) drops.Add(row);
            if (!CampaignRecords.TryCreate(head.CampaignId, head.Floor, head.HasTombstoneTruncation,
                    head.TombstoneTruncatedBeforeRevision, head.Tombstones, head.DeathVerdicts,
                    head.WatermarkDay, head.PartialDays, drops, head.CraftEffects, head.BuildPlacements,
                    out CampaignRecords baseWithoutExpired, out failure)) return false;

            var filtered = new List<CampaignRecords>(pending.Count);
            for (int i = 0; i < pending.Count; i++)
            {
                CampaignRecords entry = pending[i];
                if (entry != null && entry.TrySingleEntry(out byte kind, out string key, out _) && kind == 1 &&
                    expiredRows.ContainsKey(key) && protectiveCursor.TryGetLoadedDropEvents(key,
                        out IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents) &&
                    IsLoadedDropAppend(loadedEvents, entry, pendingSequences[i], key)) continue;
                filtered.Add(entry);
            }
            return TryFoldPersistedProtectiveHistory(baseWithoutExpired, filtered,
                nextRevision, out folded, out failure);
        }

        private static bool IsLoadedDropAppend(IReadOnlyList<CampaignProtectiveAppendEvent> loadedEvents,
            CampaignRecords entry, uint sequence, string dropId)
        {
            if (loadedEvents == null || entry == null || sequence == 0 || string.IsNullOrEmpty(dropId) ||
                !CampaignRecords.TryEncode(entry, out byte[] body, out _)) return false;
            byte[] digest = Hash(body, body.Length);
            foreach (CampaignProtectiveAppendEvent loaded in loadedEvents)
                if (loaded != null && loaded.Sequence == sequence &&
                    string.Equals(loaded.DropId, dropId, StringComparison.Ordinal) &&
                    BytesEqual(loaded.BodyDigest, digest)) return true;
            return false;
        }

        private static bool TryEnsureDirectory(ICheckpointPublicationFiles files,
            string path)
        {
            if (files.DirectoryExists(path)) return IsSafeDirectory(path);
            files.CreateDirectory(path);
            return IsSafeDirectory(path);
        }

        /// <summary>
        /// Rejects a link, device or unmarked managed directory before the store
        /// lists, creates or writes beneath it.
        /// </summary>
        private static bool IsSafeDirectory(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != FileAttributes.Directory ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                return CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryInstallImmutable(ICheckpointPublicationFiles files,
            string path, byte[] bytes)
        {
            if (files.FileExists(path))
            {
                return TryReadFile(files, path, MaximumRecordBytes, out byte[] existing) &&
                    BytesEqual(existing, bytes) &&
                    CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        path, bytes, MaximumRecordBytes);
            }

            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    created = true;
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                    files.FlushToDisk(stream);
                }
                try
                {
                    files.Move(temporary, path);
                }
                catch (Exception)
                {
                    // An uncertain rename may already have installed the name.
                    // Visible matching bytes alone do not prove the directory
                    // entry survived the platform durability boundary.
                    bool reaffirmed = CheckpointPublicationStore
                        .TryReaffirmExactFileUnderLease(files, path, bytes,
                            MaximumRecordBytes);
                    TryDeleteQuiet(files, temporary);
                    return reaffirmed;
                }
                if (!TryReadFile(files, path, MaximumRecordBytes, out byte[] stored) ||
                    !BytesEqual(stored, bytes)) return false;
                TryDeleteQuiet(files, temporary);
                return true;
            }
            catch (Exception)
            {
                if (created) TryDeleteQuiet(files, temporary);
                return false;
            }
        }

        /// <summary>
        /// A scratch sibling of an append record: <c>&lt;canonical name&gt;.tmp-&lt;32 hex&gt;</c> (an
        /// append that never finished) or <c>.reaffirm-&lt;32 hex&gt;</c> (a re-affirmation copy).
        /// </summary>
        private static bool TryGetAppendScratchBase(string name, out string baseName)
        {
            baseName = null;
            if (string.IsNullOrEmpty(name) || name.Length <= MaximumFileNameBytes ||
                !IsTemporaryName(name)) return false;
            string candidate = name.Substring(0, MaximumFileNameBytes);
            if (!TryParsePendingName(candidate, out _, out _)) return false;
            baseName = candidate;
            return true;
        }

        /// <summary>
        /// True when removing this scratch sibling of a leftover directory can lose no record (see
        /// <see cref="TryRetireLeftoverUnderLease"/>). Unreadable, oversized or unrecognized files
        /// are never abandoned.
        /// </summary>
        private static bool IsAbandonedScratch(ICheckpointPublicationFiles files, string directory,
            string name, string baseName, CampaignRevisionReference stateParent,
            CampaignObligationsBundle published)
        {
            try
            {
                string path = Path.Combine(directory, name);
                if (!TryReadFileAllowEmpty(files, path, MaximumRecordBytes, out byte[] bytes))
                    return false;
                if (IsTornRecordPrefix(bytes)) return true;
                if (TryReadFile(files, Path.Combine(directory, baseName), MaximumRecordBytes,
                        out byte[] canonical) && BytesEqual(bytes, canonical)) return true;
                if (!TryParsePendingName(baseName, out uint sequence, out Guid eventId)) return false;
                if (bytes.Length > RecordMagic.Length && bytes[RecordMagic.Length] == ProtectiveRecordVersion)
                    return TryDecodeProtectiveRecord(bytes, out CampaignRevisionReference protectiveParent,
                            out uint protectiveSequence, out byte[] body, out CampaignRecords entry) &&
                        protectiveParent.Equals(stateParent) && protectiveSequence == sequence &&
                        entry.CampaignId == stateParent.CampaignId &&
                        ProtectiveEventId(body) == eventId &&
                        published.Records.CoversProtective(entry);
                if (!TryDecodeRecord(bytes, out CampaignRevisionReference parent,
                        out uint storedSequence, out GrantEventLedger ledger) ||
                    !parent.Equals(stateParent) || storedSequence != sequence ||
                    ledger.CampaignId != stateParent.CampaignId || ledger.Count != 1) return false;
                GrantEventRecord grant = ledger.GetEvent(0);
                return grant != null && grant.EventId == eventId &&
                    grant.OriginCampaignId == stateParent.CampaignId &&
                    published.GrantEvents.TryFind(grant.OriginCampaignId, grant.EventId,
                        out GrantEventRecord held) && MatchesExactEvent(held, grant);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True when the bytes are a strict prefix of a record of this format: nothing, or the
        /// magic, a known version and a header (and body) that stop before the length the header
        /// declares. Such a file was cut off by a crash and holds no complete record.
        /// </summary>
        private static bool IsTornRecordPrefix(byte[] bytes)
        {
            if (bytes == null) return false;
            if (bytes.Length == 0) return true;
            int magic = Math.Min(bytes.Length, RecordMagic.Length);
            for (int i = 0; i < magic; i++)
                if (bytes[i] != RecordMagic[i]) return false;
            if (bytes.Length == RecordMagic.Length) return true;
            byte version = bytes[RecordMagic.Length];
            if (version != RecordVersion && version != ProtectiveRecordVersion) return false;
            if (bytes.Length < RecordHeaderBytes) return true;
            int declared = ReadInt32(bytes, RecordHeaderBytes - sizeof(int));
            int maximum = version == ProtectiveRecordVersion
                ? MaximumProtectiveBodyBytes : DurableGrantRecordCodec.MaximumEventLedgerBytes;
            if (declared <= 0 || declared > maximum) return false;
            return bytes.Length < RecordHeaderBytes + declared + RecordDigestBytes;
        }

        /// <summary><see cref="TryReadFile"/>, except that an empty file is a valid (empty) read.</summary>
        private static bool TryReadFileAllowEmpty(ICheckpointPublicationFiles files, string path,
            int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[64 * 1024];
                        while (true)
                        {
                            int read = stream.Read(chunk, 0, chunk.Length);
                            if (read < 0) return false;
                            if (read == 0) break;
                            if (buffer.Length + read > maximumBytes) return false;
                            buffer.Write(chunk, 0, read);
                        }
                        bytes = buffer.ToArray();
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryReadFile(ICheckpointPublicationFiles files, string path,
            int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    using (var buffer = new MemoryStream())
                    {
                        var chunk = new byte[64 * 1024];
                        while (true)
                        {
                            int read = stream.Read(chunk, 0, chunk.Length);
                            if (read < 0) return false;
                            if (read == 0) break;
                            if (buffer.Length + read > maximumBytes) return false;
                            buffer.Write(chunk, 0, read);
                        }
                        bytes = buffer.ToArray();
                        return bytes.Length != 0;
                    }
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryReadComponent(Func<CheckpointComponentReference, Stream> openComponent,
            CheckpointComponentReference component, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (openComponent == null || component == null || component.Blob == null ||
                component.Blob.ByteLength == 0 ||
                component.Blob.ByteLength > (ulong)maximumBytes) return false;
            int length = checked((int)component.Blob.ByteLength);
            try
            {
                using (Stream stream = openComponent(component))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var buffer = new byte[length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = buffer;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryEncodeProtectiveRecord(CampaignRevisionReference parent,
            uint sequence, byte[] body, out byte[] bytes)
        {
            bytes = null;
            if (parent == null || sequence == 0 || body == null || body.Length == 0 ||
                body.Length > MaximumProtectiveBodyBytes ||
                !CampaignLineageCodec.TryEncodeReference(parent,
                    out byte[] encodedReference, out _)) return false;
            int bodyLength = RecordHeaderBytes + body.Length;
            var payload = new byte[bodyLength + RecordDigestBytes];
            Buffer.BlockCopy(RecordMagic, 0, payload, 0, RecordMagic.Length);
            payload[4] = ProtectiveRecordVersion;
            Buffer.BlockCopy(encodedReference, 0, payload, RecordMagic.Length + 1,
                encodedReference.Length);
            int offset = RecordMagic.Length + 1 + encodedReference.Length;
            WriteUInt32(payload, offset, sequence);
            WriteInt32(payload, offset + sizeof(uint), body.Length);
            Buffer.BlockCopy(body, 0, payload, RecordHeaderBytes, body.Length);
            byte[] digest = Hash(payload, bodyLength);
            Buffer.BlockCopy(digest, 0, payload, bodyLength, RecordDigestBytes);
            bytes = payload;
            return true;
        }

        private static bool TryDecodeProtectiveRecord(byte[] bytes,
            out CampaignRevisionReference parent, out uint sequence, out byte[] body,
            out CampaignRecords entry)
        {
            parent = null;
            sequence = 0;
            body = null;
            entry = null;
            if (bytes == null || bytes.Length < RecordHeaderBytes + RecordDigestBytes ||
                bytes.Length > MaximumRecordBytes) return false;
            for (int i = 0; i < RecordMagic.Length; i++)
                if (bytes[i] != RecordMagic[i]) return false;
            if (bytes[4] != ProtectiveRecordVersion) return false;
            var encodedReference = new byte[CampaignLineageCodec.ReferenceSize];
            Buffer.BlockCopy(bytes, RecordMagic.Length + 1, encodedReference, 0,
                encodedReference.Length);
            if (!CampaignLineageCodec.TryDecodeReference(encodedReference,
                    out parent, out _)) return false;
            int offset = RecordMagic.Length + 1 + encodedReference.Length;
            uint storedSequence = ReadUInt32(bytes, offset);
            int bodyLength = ReadInt32(bytes, offset + sizeof(uint));
            if (storedSequence == 0 || bodyLength <= 0 || bodyLength > MaximumProtectiveBodyBytes ||
                bytes.Length != RecordHeaderBytes + bodyLength + RecordDigestBytes) return false;
            int covered = RecordHeaderBytes + bodyLength;
            byte[] digest = Hash(bytes, covered);
            for (int i = 0; i < RecordDigestBytes; i++)
                if (bytes[covered + i] != digest[i]) return false;
            var bodyBytes = new byte[bodyLength];
            Buffer.BlockCopy(bytes, RecordHeaderBytes, bodyBytes, 0, bodyLength);
            if (!CampaignRecords.TryDecode(bodyBytes, out CampaignRecords decoded, out _) ||
                decoded == null || !decoded.TrySingleEntry(out _, out _, out _)) return false;
            sequence = storedSequence;
            body = bodyBytes;
            entry = decoded;
            return true;
        }

        /// <summary>The name of a protective record: the first 16 bytes of the digest of its body.</summary>
        private static Guid ProtectiveEventId(byte[] body)
        {
            byte[] digest = Hash(body, body.Length);
            var id = new byte[16];
            Buffer.BlockCopy(digest, 0, id, 0, id.Length);
            return new Guid(id);
        }

        private static bool TryEncodeRecord(CampaignRevisionReference parent,
            uint sequence, byte[] eventLedgerBytes, out byte[] bytes)
        {
            bytes = null;
            if (parent == null || sequence == 0 || eventLedgerBytes == null ||
                eventLedgerBytes.Length == 0 ||
                eventLedgerBytes.Length > DurableGrantRecordCodec.MaximumEventLedgerBytes ||
                !CampaignLineageCodec.TryEncodeReference(parent,
                    out byte[] encodedReference, out _)) return false;
            int bodyLength = RecordHeaderBytes + eventLedgerBytes.Length;
            var payload = new byte[bodyLength + RecordDigestBytes];
            Buffer.BlockCopy(RecordMagic, 0, payload, 0, RecordMagic.Length);
            payload[4] = RecordVersion;
            Buffer.BlockCopy(encodedReference, 0, payload, RecordMagic.Length + 1,
                encodedReference.Length);
            int offset = RecordMagic.Length + 1 + encodedReference.Length;
            WriteUInt32(payload, offset, sequence);
            WriteInt32(payload, offset + sizeof(uint), eventLedgerBytes.Length);
            Buffer.BlockCopy(eventLedgerBytes, 0, payload, RecordHeaderBytes,
                eventLedgerBytes.Length);
            byte[] digest = Hash(payload, bodyLength);
            Buffer.BlockCopy(digest, 0, payload, bodyLength, RecordDigestBytes);
            bytes = payload;
            return true;
        }

        private static bool TryDecodeRecord(byte[] bytes,
            out CampaignRevisionReference parent, out uint sequence,
            out GrantEventLedger eventLedger)
        {
            parent = null;
            sequence = 0;
            eventLedger = null;
            if (bytes == null || bytes.Length < RecordHeaderBytes + RecordDigestBytes ||
                bytes.Length > MaximumRecordBytes) return false;
            for (int i = 0; i < RecordMagic.Length; i++)
                if (bytes[i] != RecordMagic[i]) return false;
            if (bytes[4] != RecordVersion) return false;
            var encodedReference = new byte[CampaignLineageCodec.ReferenceSize];
            Buffer.BlockCopy(bytes, RecordMagic.Length + 1, encodedReference, 0,
                encodedReference.Length);
            if (!CampaignLineageCodec.TryDecodeReference(encodedReference,
                    out parent, out _)) return false;
            int offset = RecordMagic.Length + 1 + encodedReference.Length;
            uint storedSequence = ReadUInt32(bytes, offset);
            int ledgerLength = ReadInt32(bytes, offset + sizeof(uint));
            if (storedSequence == 0 || ledgerLength <= 0 ||
                ledgerLength > DurableGrantRecordCodec.MaximumEventLedgerBytes ||
                bytes.Length != RecordHeaderBytes + ledgerLength + RecordDigestBytes)
                return false;
            int bodyLength = RecordHeaderBytes + ledgerLength;
            byte[] digest = Hash(bytes, bodyLength);
            for (int i = 0; i < RecordDigestBytes; i++)
                if (bytes[bodyLength + i] != digest[i]) return false;
            var ledgerBytes = new byte[ledgerLength];
            Buffer.BlockCopy(bytes, RecordHeaderBytes, ledgerBytes, 0, ledgerLength);
            if (!DurableGrantRecordCodec.TryDecodeLedger(ledgerBytes,
                    out eventLedger, out _) || eventLedger == null) return false;
            sequence = storedSequence;
            return true;
        }

        private static bool TryParsePendingName(string name, out uint sequence,
            out Guid eventId)
        {
            sequence = 0;
            eventId = Guid.Empty;
            const string suffix = ".gkpa";
            if (string.IsNullOrEmpty(name) ||
                name.Length != MaximumFileNameBytes ||
                !name.EndsWith(suffix, StringComparison.Ordinal) ||
                name[8] != '_') return false;
            string sequenceText = name.Substring(0, 8);
            for (int i = 0; i < sequenceText.Length; i++)
                if (sequenceText[i] < '0' || sequenceText[i] > '9') return false;
            if (!uint.TryParse(sequenceText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out sequence) || sequence == 0 ||
                !string.Equals(sequenceText,
                    sequence.ToString("D8", CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            string eventText = name.Substring(9, 32);
            return Guid.TryParseExact(eventText, "N", out eventId) &&
                eventId != Guid.Empty &&
                string.Equals(eventText, eventId.ToString("N"), StringComparison.Ordinal);
        }

        private static string PendingFileName(uint sequence, Guid eventId)
            => sequence.ToString("D8", CultureInfo.InvariantCulture) + "_" +
                eventId.ToString("N") + ".gkpa";

        private static bool IsTemporaryName(string name)
        {
            if (string.Equals(name, DropRetirementWitnessFileName, StringComparison.Ordinal)) return true;
            if (IsDropRetirementWitnessScratchName(name)) return true;
            if (string.IsNullOrEmpty(name) ||
                name.Length <= MaximumFileNameBytes) return false;
            string baseName = name.Substring(0, MaximumFileNameBytes);
            if (!TryParsePendingName(baseName, out _, out _)) return false;
            string suffix = name.Substring(MaximumFileNameBytes);
            const string temporaryMarker = ".tmp-";
            const string reaffirmMarker = ".reaffirm-";
            int markerLength = suffix.StartsWith(temporaryMarker, StringComparison.Ordinal)
                ? temporaryMarker.Length
                : suffix.StartsWith(reaffirmMarker, StringComparison.Ordinal)
                    ? reaffirmMarker.Length : 0;
            if (markerLength == 0 || suffix.Length != markerLength + 32) return false;
            for (int i = markerLength; i < suffix.Length; i++)
            {
                char c = suffix[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static bool IsDropRetirementWitnessScratchName(string name)
        {
            if (string.Equals(name, DropRetirementWitnessTemporaryName, StringComparison.Ordinal)) return true;
            string reaffirmPrefix = DropRetirementWitnessFileName + ".reaffirm-";
            if (string.IsNullOrEmpty(name) ||
                !name.StartsWith(reaffirmPrefix, StringComparison.Ordinal) ||
                name.Length != reaffirmPrefix.Length + 32) return false;
            for (int i = reaffirmPrefix.Length; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static string PendingDirectoryPath(string rootPath,
            CampaignRevisionReference head)
            => Path.Combine(rootPath, ManagedDirectoryName,
                head.CampaignId.ToString("N"),
                head.Revision.ToString(CultureInfo.InvariantCulture) + "_" +
                head.ManifestHashText);

        private static bool TryResolveStoreRoot(string root,
            ICheckpointPublicationFiles files, out string rootPath)
        {
            rootPath = null;
            if (files == null || string.IsNullOrEmpty(root)) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out rootPath)) return false;
            string grantRoot = Path.Combine(rootPath, ManagedDirectoryName);
            return !Directory.Exists(grantRoot) || IsSafeDirectory(grantRoot);
        }

        private static bool MatchesEvent(GrantEventRecord existing,
            GrantEventRecord candidate)
        {
            return existing != null && candidate != null &&
                existing.OriginCampaignId == candidate.OriginCampaignId &&
                existing.EventId == candidate.EventId &&
                string.Equals(existing.ProducerId, candidate.ProducerId,
                    StringComparison.Ordinal) &&
                string.Equals(existing.ProducerKey, candidate.ProducerKey,
                    StringComparison.Ordinal) &&
                string.Equals(existing.OccurrenceKey, candidate.OccurrenceKey,
                    StringComparison.Ordinal) &&
                string.Equals(existing.RewardAdapterId, candidate.RewardAdapterId,
                    StringComparison.Ordinal) &&
                existing.RewardAdapterVersion == candidate.RewardAdapterVersion &&
                DurableOperationEncoding.BytesEqual(existing.GetRewardDigest(),
                    candidate.GetRewardDigest());
        }

        private static bool MatchesExactEvent(GrantEventRecord existing,
            GrantEventRecord candidate)
        {
            return MatchesEvent(existing, candidate) &&
                DurableOperationEncoding.BytesEqual(existing.GetEventDigest(),
                    candidate.GetEventDigest());
        }

        private static CampaignGrantAppendFailure Map(DurableGrantFailure failure)
        {
            switch (failure)
            {
                case DurableGrantFailure.None:
                    return CampaignGrantAppendFailure.None;
                case DurableGrantFailure.DuplicateEvent:
                    return CampaignGrantAppendFailure.DuplicateEvent;
                case DurableGrantFailure.DuplicateProducerOccurrence:
                    return CampaignGrantAppendFailure.DuplicateProducerOccurrence;
                case DurableGrantFailure.TooManyEvents:
                    return CampaignGrantAppendFailure.TooManyEvents;
                case DurableGrantFailure.TooManyBytes:
                    return CampaignGrantAppendFailure.TooManyBytes;
                case DurableGrantFailure.InvalidReward:
                    return CampaignGrantAppendFailure.InvalidReward;
                case DurableGrantFailure.InvalidIdentity:
                    return CampaignGrantAppendFailure.InvalidIdentity;
                default:
                    return CampaignGrantAppendFailure.StorageFailure;
            }
        }

        private static CampaignGrantAppendFailure MapRootFailure(
            CheckpointPublicationFailure failure)
        {
            switch (failure)
            {
                case CheckpointPublicationFailure.PublicationBusy:
                    return CampaignGrantAppendFailure.PublicationBusy;
                case CheckpointPublicationFailure.PublicationLockUnavailable:
                    return CampaignGrantAppendFailure.PublicationLockUnavailable;
                case CheckpointPublicationFailure.HeadMissing:
                    return CampaignGrantAppendFailure.HeadMissing;
                case CheckpointPublicationFailure.InvalidHead:
                    return CampaignGrantAppendFailure.InvalidHead;
                case CheckpointPublicationFailure.HeadMismatch:
                    return CampaignGrantAppendFailure.HeadChanged;
                case CheckpointPublicationFailure.JournalInFlight:
                    return CampaignGrantAppendFailure.JournalInFlight;
                case CheckpointPublicationFailure.StorageFailure:
                    return CampaignGrantAppendFailure.StorageFailure;
                default:
                    return CampaignGrantAppendFailure.InvalidRoot;
            }
        }

        private static void TryDeleteQuiet(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (files.FileExists(path)) files.Delete(path);
            }
            catch (Exception)
            {
                // A surviving temporary is inert evidence, never a canonical record.
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static byte[] Hash(byte[] bytes, int length)
        {
            using (SHA256 sha = SHA256.Create())
                return sha.ComputeHash(bytes, 0, length);
        }

        private static void WriteUInt32(byte[] bytes, int offset, uint value)
        {
            bytes[offset] = (byte)(value & 0xff);
            bytes[offset + 1] = (byte)((value >> 8) & 0xff);
            bytes[offset + 2] = (byte)((value >> 16) & 0xff);
            bytes[offset + 3] = (byte)((value >> 24) & 0xff);
        }

        private static void WriteInt32(byte[] bytes, int offset, int value)
            => WriteUInt32(bytes, offset, unchecked((uint)value));

        private static uint ReadUInt32(byte[] bytes, int offset)
            => (uint)(bytes[offset] | (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24));

        private static ushort ReadUInt16(byte[] bytes, int offset)
            => (ushort)(bytes[offset] | (bytes[offset + 1] << 8));

        private static int ReadInt32(byte[] bytes, int offset)
            => unchecked((int)ReadUInt32(bytes, offset));
    }
}
