using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointPublicationFailure
    {
        None, InvalidRoot, InvalidCandidate, InvalidStageId, UnsupportedLineage,
        InvalidParent, InvalidJournal, InvalidHead, PathRejected, HeadMissing,
        HeadMismatch, JournalInFlight, SelectionRejected, ContentMismatch, StorageFailure,
        AmbiguousRecovery, OrphanLimitReached, NotQuarantined,
        PublicationBusy, PublicationLockUnavailable, HistoricalAncestryUnproven,
        HistoricalAncestryLimitExceeded, ReservationMissing, ReservationConflict,
        CampaignIdentityConflict, LegacyIdentityImportRequired
    }

    /// <summary>What a recovery pass did, or found already done.</summary>
    public enum CheckpointRecoveryOutcome
    {
        /// <summary>No in-flight publication: the head, if any, is the committed one.</summary>
        None,

        /// <summary>The head already names the candidate; only the journal remained.</summary>
        HeadAlreadyAdvanced,

        /// <summary>The bytes were fully promoted and the head advance is now completed.</summary>
        PromotionCompleted,

        /// <summary>Nothing was committed: a partial promotion was set aside and the head held.</summary>
        RolledBack,

        /// <summary>
        /// The durable state cannot be resolved without erasing evidence. The journal
        /// is preserved and an operator must inspect the files.
        /// </summary>
        Ambiguous
    }

    /// <summary>
    /// The record of every time a store repairs itself after a crash: what was
    /// moved aside, why, and where. Each report is kept in a small bounded ring
    /// (for diagnostics and tests) and handed to <see cref="Sink"/>, which the
    /// host points at its log at startup. The reports carry no campaign data.
    /// </summary>
    internal static class StoreRecoveryNotices
    {
        internal const int MaximumRecent = 128;
        private static readonly object Gate = new object();
        private static readonly List<string> Recent = new List<string>();

        /// <summary>Set once by the host at startup; null in portable tests.</summary>
        internal static Action<string> Sink { get; set; }

        internal static void Report(string store, string action, string reason, string where)
        {
            string message = "[StoreRecovery] " + store + ": " + action + " (" + reason + ") -> " +
                where;
            lock (Gate)
            {
                if (Recent.Count >= MaximumRecent) Recent.RemoveAt(0);
                Recent.Add(message);
            }
            Action<string> sink = Sink;
            if (sink == null) return;
            try { sink(message); }
            catch (Exception) { }
        }

        internal static string[] Snapshot()
        {
            lock (Gate) return Recent.ToArray();
        }

        internal static void ResetForTesting()
        {
            lock (Gate) Recent.Clear();
        }
    }

    // Trusted local I/O seam for fault tests, never a peer-supplied capability.
    internal interface ICheckpointPublicationFiles
    {
        bool FileExists(string path);
        bool DirectoryExists(string path);
        Stream CreateNew(string path);
        Stream OpenRead(string path);
        void FlushToDisk(Stream stream);
        void Replace(string source, string destination);
        void Move(string source, string destination);
        void Delete(string path);
        void CreateDirectory(string path);
        string[] ListFiles(string directory);
    }

    // Optional content check for a specialized publisher. It runs under the
    // publication lease immediately before the journal is created, without
    // coupling this shared store to any particular content schema.
    internal delegate bool CheckpointPreJournalValidation(string rootPath,
        ICheckpointPublicationFiles files, out CheckpointPublicationFailure failure);

    /// <summary>
    /// The durable intent of one publication attempt. It is written before any
    /// byte is promoted and cleared only after the head names the candidate, so a
    /// crash leaves exactly one of three resolvable states: not promoted, promoted
    /// and not yet advanced, or advanced. It is never evidence that a commit
    /// happened: only the head is.
    /// </summary>
    public sealed class CheckpointPublicationJournal
    {
        private static readonly byte[] Magic = { 0x47, 0x4B, 0x4A, 0x50 }; // GKJP
        private const byte Version = 1;
        private const byte ForkVersion = 2;
        private const byte HistoricalForkVersion = 3;

        /// <summary>Magic, version, parent-present byte, two references, two GUIDs.</summary>
        public const int EncodedSize =
            4 + 1 + 1 + CampaignLineageCodec.ReferenceSize * 2 + 16 + 16;
        public const int HistoricalEncodedSize = EncodedSize + CampaignLineageCodec.ReferenceSize;
        public const int MaxEncodedSize = HistoricalEncodedSize;

        private CheckpointPublicationJournal(Guid operationId,
            CampaignRevisionReference expectedParent, CampaignRevisionReference candidate,
            Guid stageId, bool isFork, CampaignRevisionReference observedSourceHead = null)
        {
            OperationId = operationId;
            ExpectedParent = expectedParent;
            Candidate = candidate;
            StageId = stageId;
            IsFork = isFork;
            ObservedSourceHead = observedSourceHead;
        }

        public Guid OperationId { get; }

        /// <summary>Null for a genesis publication, which has no committed parent.</summary>
        public CampaignRevisionReference ExpectedParent { get; }

        public CampaignRevisionReference Candidate { get; }
        public Guid StageId { get; }
        public bool IsFork { get; }
        public CampaignRevisionReference ObservedSourceHead { get; }
        public bool IsHistoricalFork => ObservedSourceHead != null;

        /// <summary>
        /// Creates a v1 genesis/continuation intent or a distinct v2 fork intent.
        /// This records a proposed transition only; publication and recovery still
        /// verify the source head, candidate manifest and durable bytes.
        /// </summary>
        public static bool TryCreate(Guid operationId,
            CampaignRevisionReference expectedParent, CampaignRevisionReference candidate,
            Guid stageId, out CheckpointPublicationJournal journal,
            out CheckpointPublicationFailure failure)
        {
            journal = null;
            failure = CheckpointPublicationFailure.InvalidJournal;
            if (operationId == Guid.Empty || stageId == Guid.Empty) return false;
            if (candidate == null) return false;
            bool isFork = false;
            if (expectedParent == null)
            {
                if (candidate.Revision != 1) return false;
            }
            else if (candidate.CampaignId != expectedParent.CampaignId)
            {
                if (candidate.Revision != 1)
                {
                    failure = CheckpointPublicationFailure.InvalidParent;
                    return false;
                }
                isFork = true;
            }
            else
            {
                if (expectedParent.Revision == ulong.MaxValue ||
                    candidate.Revision != expectedParent.Revision + 1)
                {
                    failure = CheckpointPublicationFailure.InvalidParent;
                    return false;
                }
            }
            journal = new CheckpointPublicationJournal(operationId, expectedParent, candidate,
                stageId, isFork);
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        /// <summary>
        /// Creates a v3 historical-fork intent. The expected parent is the selected
        /// source revision; the separate observed head is the exact source revision
        /// that admission proved current. Ancestry and stored bytes are checked by
        /// the publication boundary, not by this frame factory.
        /// </summary>
        public static bool TryCreateHistoricalFork(Guid operationId,
            CampaignRevisionReference expectedParent,
            CampaignRevisionReference observedSourceHead,
            CampaignRevisionReference candidate, Guid stageId,
            out CheckpointPublicationJournal journal,
            out CheckpointPublicationFailure failure)
        {
            journal = null;
            failure = CheckpointPublicationFailure.InvalidJournal;
            if (operationId == Guid.Empty || stageId == Guid.Empty ||
                expectedParent == null || observedSourceHead == null || candidate == null)
                return false;
            if (expectedParent.CampaignId != observedSourceHead.CampaignId ||
                expectedParent.Revision >= observedSourceHead.Revision ||
                candidate.CampaignId == expectedParent.CampaignId || candidate.Revision != 1)
            {
                failure = CheckpointPublicationFailure.InvalidParent;
                return false;
            }
            journal = new CheckpointPublicationJournal(operationId, expectedParent, candidate,
                stageId, true, observedSourceHead);
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        public static bool TryEncode(CheckpointPublicationJournal journal, out byte[] payload,
            out CheckpointPublicationFailure failure)
        {
            payload = null;
            if (journal == null)
            {
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }
            if (!CampaignLineageCodec.TryEncodeReference(journal.Candidate, out byte[] candidate,
                    out _))
            {
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }
            byte[] parent = null;
            if (journal.ExpectedParent != null &&
                !CampaignLineageCodec.TryEncodeReference(journal.ExpectedParent, out parent,
                    out _))
            {
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }

            byte[] observedSourceHead = null;
            if (journal.IsHistoricalFork &&
                !CampaignLineageCodec.TryEncodeReference(journal.ObservedSourceHead,
                    out observedSourceHead, out _))
            {
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }

            var encoded = new byte[journal.IsHistoricalFork
                ? HistoricalEncodedSize
                : EncodedSize];
            Buffer.BlockCopy(Magic, 0, encoded, 0, Magic.Length);
            encoded[4] = journal.IsHistoricalFork
                ? HistoricalForkVersion
                : journal.IsFork ? ForkVersion : Version;
            encoded[5] = journal.ExpectedParent == null ? (byte)0 : (byte)1;
            int offset = 6;
            if (parent != null) Buffer.BlockCopy(parent, 0, encoded, offset, parent.Length);
            offset += CampaignLineageCodec.ReferenceSize;
            Buffer.BlockCopy(candidate, 0, encoded, offset, candidate.Length);
            offset += CampaignLineageCodec.ReferenceSize;
            WriteGuid(encoded, ref offset, journal.OperationId);
            WriteGuid(encoded, ref offset, journal.StageId);
            if (observedSourceHead != null)
            {
                Buffer.BlockCopy(observedSourceHead, 0, encoded, offset,
                    observedSourceHead.Length);
                offset += observedSourceHead.Length;
            }
            if (offset != encoded.Length)
            {
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }
            payload = encoded;
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        public static bool TryDecode(byte[] payload, out CheckpointPublicationJournal journal,
            out CheckpointPublicationFailure failure)
        {
            journal = null;
            failure = CheckpointPublicationFailure.InvalidJournal;
            if (payload == null || payload.Length < 5 || payload.Length > MaxEncodedSize)
                return false;
            try
            {
                // Size is bounded before this copy; every later read uses the copy,
                // so a caller cannot swap the frame mid-parse.
                byte[] frozen = (byte[])payload.Clone();
                for (int i = 0; i < Magic.Length; i++)
                    if (frozen[i] != Magic[i]) return false;
                int expectedSize = frozen[4] == HistoricalForkVersion
                    ? HistoricalEncodedSize
                    : frozen[4] == Version || frozen[4] == ForkVersion
                        ? EncodedSize
                        : -1;
                if (expectedSize < 0 || frozen.Length != expectedSize) return false;
                if (frozen[5] != 0 && frozen[5] != 1) return false;

                int offset = 6;
                CampaignRevisionReference parent = null;
                if (frozen[5] == 1)
                {
                    var parentBytes = new byte[CampaignLineageCodec.ReferenceSize];
                    Buffer.BlockCopy(frozen, offset, parentBytes, 0, parentBytes.Length);
                    if (!CampaignLineageCodec.TryDecodeReference(parentBytes, out parent, out _))
                        return false;
                }
                else
                {
                    for (int i = 0; i < CampaignLineageCodec.ReferenceSize; i++)
                        if (frozen[offset + i] != 0) return false;
                }
                offset += CampaignLineageCodec.ReferenceSize;

                var candidateBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, candidateBytes, 0, candidateBytes.Length);
                if (!CampaignLineageCodec.TryDecodeReference(candidateBytes,
                        out CampaignRevisionReference candidate, out _))
                {
                    return false;
                }
                offset += CampaignLineageCodec.ReferenceSize;

                Guid operationId = ReadGuid(frozen, ref offset);
                Guid stageId = ReadGuid(frozen, ref offset);
                CampaignRevisionReference observedSourceHead = null;
                bool encodedHistorical = frozen[4] == HistoricalForkVersion;
                if (encodedHistorical)
                {
                    var observedBytes = new byte[CampaignLineageCodec.ReferenceSize];
                    Buffer.BlockCopy(frozen, offset, observedBytes, 0, observedBytes.Length);
                    if (!CampaignLineageCodec.TryDecodeReference(observedBytes,
                            out observedSourceHead, out _)) return false;
                    offset += observedBytes.Length;
                }
                if (offset != frozen.Length) return false;
                bool encodedFork = frozen[4] == ForkVersion || encodedHistorical;
                bool forkShape = parent != null &&
                    parent.CampaignId != candidate.CampaignId && candidate.Revision == 1;
                if (encodedFork != forkShape) return false;
                bool created = encodedHistorical
                    ? TryCreateHistoricalFork(operationId, parent, observedSourceHead,
                        candidate, stageId, out journal, out failure)
                    : TryCreate(operationId, parent, candidate, stageId, out journal,
                        out failure);
                if (!created || journal.IsFork != encodedFork ||
                    journal.IsHistoricalFork != encodedHistorical)
                {
                    journal = null;
                    failure = CheckpointPublicationFailure.InvalidJournal;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                journal = null;
                failure = CheckpointPublicationFailure.InvalidJournal;
                return false;
            }
        }

        private static void WriteGuid(byte[] buffer, ref int offset, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
            offset += bytes.Length;
        }

        private static Guid ReadGuid(byte[] buffer, ref int offset)
        {
            var bytes = new byte[16];
            Buffer.BlockCopy(buffer, offset, bytes, 0, bytes.Length);
            offset += bytes.Length;
            return new Guid(bytes);
        }
    }

    /// <summary>
    /// Durable promotion and exact compare-head publication for one campaign.
    ///
    /// All mutating operations acquire one cooperative root-wide lease before
    /// reading or changing managed store state; a contending operation fails busy.
    /// The stable lock sentinel is never removed. The journal is the in-flight
    /// marker and a crashed attempt is resolved by
    /// <see cref="CheckpointPublicationStore.TryRecover"/> rather than by a new
    /// attempt guessing. The head is the only statement that a revision committed;
    /// a staged or promoted artifact that the head does not name proves nothing,
    /// advances no character revision and delivers no grant.
    ///
    /// Publication is bound to the reviewed selection contract: the exact parent
    /// manifest, the current head, the frozen active roster and the prepared active
    /// records must all validate before any byte is written. Selection validation is
    /// a structural and roster check, not typed payload semantics, preparation
    /// authority or a peer-sourced grant.
    ///
    /// Flushing is the file primitive, not a directory-entry guarantee. Exact
    /// compare-head here is cooperative single-writer custody (the journal plus a
    /// re-read immediately before the atomic replace), not a filesystem CAS against
    /// a hostile same-user process.
    /// </summary>
    public static class CheckpointPublicationStore
    {
        public const int MaxOrphanEntries = 64;
        public const int MaxHistoricalAncestryManifests = 4096;
        // Container copies read and write through fenced streams; see
        // CheckpointComponentCopy.BufferBytes. Each copy owns one buffer.
        private const int BufferBytes = 1024 * 1024;

        private const string HeadsDirectory = "heads";
        private const string CommittedDirectory = "committed";
        private const string OrphansDirectory = "orphans";

        private static readonly ICheckpointPublicationFiles Files = new LocalFiles();

        private static long durableWriteGeneration;

        /// <summary>
        /// Counts store writes made by this process: head and selection
        /// replacements (it moves before and after each one, always), and, as
        /// reported by PersistenceHotPathCache, other store writes and native
        /// save writes, except the maintenance writes (same-bytes reaffirms,
        /// index installs) a currentness check makes while it runs. A reader
        /// may reuse a positive currentness answer only while this count is
        /// unchanged.
        /// </summary>
        internal static long DurableWriteGeneration =>
            System.Threading.Interlocked.Read(ref durableWriteGeneration);

        /// <summary>
        /// Called with each path the production file adapter creates, replaces,
        /// moves or deletes. The mod uses it to forget cached file checks; it is
        /// unset in the harnesses.
        /// </summary>
        internal static Action<string> LocalWriteObserver { get; set; }

        internal static void NoteDurableWrite() =>
            System.Threading.Interlocked.Increment(ref durableWriteGeneration);

        private static void NoteLocalWrite(string path)
        {
            Action<string> observer = LocalWriteObserver;
            if (observer == null || string.IsNullOrEmpty(path)) return;
            try { observer(path); }
            catch (Exception) { }
        }

        internal static ICheckpointPublicationFiles DefaultFilesForAuxiliaryStores => Files;

        internal static bool TryResolveManagedRootForAuxiliary(string root,
            out string rootPath)
        {
            rootPath = null;
            if (!TryResolveRoot(root, out string resolved, out _) ||
                !TryValidateManagedDirectories(resolved)) return false;
            rootPath = resolved;
            return true;
        }

        /// <summary>
        /// The committed head of one campaign. A head that exists but cannot be read
        /// names no committed revision and is reported as invalid rather than missing.
        /// </summary>
        public static bool TryReadHead(string root, Guid campaignId,
            out CampaignRevisionReference head, out CheckpointPublicationFailure failure)
        {
            head = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (!TryValidateManagedDirectories(rootPath))
            {
                failure = CheckpointPublicationFailure.InvalidRoot;
                return false;
            }
            if (campaignId == Guid.Empty)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            try
            {
                bool present;
                head = ReadHead(HeadPath(rootPath, campaignId), Files, out present);
                if (!present)
                {
                    failure = CheckpointPublicationFailure.HeadMissing;
                    return false;
                }
                if (head == null || head.CampaignId != campaignId)
                {
                    head = null;
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                head = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Durably reserves a campaign, operation and stage identity before capture.
        /// The reservation binds the selected lineage and exact source head, but it
        /// does not replace the publication-time freshness check.
        /// </summary>
        public static bool TryReserveBeforeCapture(string root, Guid campaignId,
            Guid operationId, Guid stageId, CampaignLineageKind lineageKind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead,
            out CheckpointPublicationReservation reservation,
            out CheckpointPublicationFailure failure)
            => TryReserveBeforeCapture(root, campaignId, operationId, stageId,
                lineageKind, selectedParent, observedSourceHead, Files,
                out reservation, out failure);

        internal static bool TryReserveBeforeCapture(string root, Guid campaignId,
            Guid operationId, Guid stageId, CampaignLineageKind lineageKind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead,
            ICheckpointPublicationFiles files,
            out CheckpointPublicationReservation reservation,
            out CheckpointPublicationFailure failure)
        {
            reservation = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (files == null)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            if (!TryValidateManagedDirectories(rootPath))
            {
                failure = CheckpointPublicationFailure.InvalidRoot;
                return false;
            }

            if (CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out string catalogRoot, out Guid storeId))
            {
                // Managed replica identity state is part of the store's durable
                // admission boundary. Keep the global order catalog -> store so a
                // reservation cannot mutate campaign/protected IDs while a replica
                // install or selection transaction is unresolved.
                if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out CheckpointPublicationLease catalogLease, out failure)) return false;
                using (catalogLease)
                {
                    if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                            catalogRoot, campaignId, files))
                    {
                        failure = CheckpointPublicationFailure.JournalInFlight;
                        return false;
                    }
                    if (!CheckpointPublicationLease.TryAcquire(rootPath,
                            out CheckpointPublicationLease storeLease, out failure)) return false;
                    using (storeLease)
                    {
                        if (!TryValidateManagedDirectories(rootPath))
                        {
                            failure = CheckpointPublicationFailure.InvalidRoot;
                            return false;
                        }
                        string publicationJournal = JournalPath(rootPath, campaignId);
                        if (files.FileExists(publicationJournal) ||
                            files.DirectoryExists(publicationJournal) ||
                            CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                            !CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                                storeId, rootPath, files) ||
                            ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                                rootPath, campaignId, files))
                        {
                            failure = CheckpointPublicationFailure.JournalInFlight;
                            return false;
                        }
                        return CheckpointPublicationReservationStore.TryReserveBeforeCaptureUnderLease(
                            rootPath, campaignId, operationId, stageId, lineageKind,
                            selectedParent, observedSourceHead, files, out reservation, out failure);
                    }
                }
            }

            // Do not interpret a malformed path beneath the managed stores
            // directory as a standalone publication root and thereby bypass its
            // catalog/store admission order.
            if (IsUnderManagedStoreDirectory(rootPath))
            {
                failure = CheckpointPublicationFailure.InvalidRoot;
                return false;
            }

            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out failure)) return false;
            using (lease)
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                return CheckpointPublicationReservationStore.TryReserveBeforeCaptureUnderLease(
                    rootPath, campaignId, operationId, stageId, lineageKind,
                    selectedParent, observedSourceHead, files, out reservation, out failure);
            }
        }

        private static bool IsUnderManagedStoreDirectory(string rootPath)
        {
            try
            {
                var directory = new DirectoryInfo(Path.GetFullPath(rootPath));
                return directory.Parent != null && string.Equals(directory.Parent.Name,
                    CheckpointReplicaInstallStore.ManagedDirectoryName,
                    StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        /// <summary>Binds a verified completed stage to its exact immutable candidate reference.</summary>
        public static bool TryBindCandidate(string root,
            CheckpointPublicationReservation reservation,
            CheckpointStagedCandidate candidate,
            out CheckpointPublicationFailure failure)
            => TryBindCandidate(root, reservation, candidate, Files, out failure);

        internal static bool TryBindCandidate(string root,
            CheckpointPublicationReservation reservation,
            CheckpointStagedCandidate candidate, ICheckpointPublicationFiles files,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (files == null)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out failure)) return false;
            using (lease)
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                return CheckpointPublicationReservationStore.TryBindCandidateUnderLease(
                    rootPath, reservation, candidate, files, out failure);
            }
        }

        internal static bool TryValidateHeadForReservationUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.InvalidHead;
            if (string.IsNullOrEmpty(rootPath) || expectedHead == null || files == null) return false;
            string headPath = HeadPath(rootPath, expectedHead.CampaignId);
            string journalPath = JournalPath(rootPath, expectedHead.CampaignId);
            try
            {
                if (files.FileExists(journalPath) || files.DirectoryExists(journalPath))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                if (CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                    ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                        rootPath, expectedHead.CampaignId, files))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                if (files.DirectoryExists(headPath))
                {
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
                bool present;
                CampaignRevisionReference current = ReadHead(headPath, files, out present);
                if (!present)
                {
                    failure = CheckpointPublicationFailure.HeadMissing;
                    return false;
                }
                if (current == null || current.CampaignId != expectedHead.CampaignId)
                {
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
                bool journalStillAbsent = !files.FileExists(journalPath) &&
                    !files.DirectoryExists(journalPath);
                if (!journalStillAbsent)
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                if (!current.Equals(expectedHead))
                {
                    failure = CheckpointPublicationFailure.HeadMismatch;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Opens point-in-time custody of the exact committed checkpoint named by
        /// <paramref name="expectedHead"/>. The root lease binds the checked head,
        /// journal and fully reverified container during this call; the returned
        /// snapshot remains a read-only view of those bytes even if the campaign
        /// advances later. It does not authorize a session or prove freshness after
        /// return.
        /// </summary>
        public static bool TryOpenCommitted(string root,
            CampaignRevisionReference expectedHead,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
            => TryOpenCommitted(root, expectedHead, Files, out snapshot, out failure);

        internal static bool TryOpenCommitted(string root,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure) ||
                expectedHead == null || files == null) return false;
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out string catalogRoot))
                return TryOpenCommittedCore(rootPath, expectedHead, files, false,
                    out snapshot, out failure);
            if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                    out CheckpointPublicationLease catalogLease, out failure)) return false;
            using (catalogLease)
            {
                if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                        catalogRoot, expectedHead.CampaignId, files))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                return TryOpenCommittedCore(rootPath, expectedHead, files, false,
                    out snapshot, out failure);
            }
        }

        internal static bool TryOpenCommittedUnderLease(string rootPath,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
            => TryOpenCommittedCore(rootPath, expectedHead, files, true, out snapshot,
                out failure);

        /// <summary>
        /// Opens an exact current committed snapshot for an already durably
        /// admitted initialized-interval selection lease. This read-only path
        /// requires that concrete lease and existing canonical index/witness
        /// files; it never repairs or reaffirms checkpoint evidence.
        /// </summary>
        internal static bool TryOpenCommittedForInitializedInterval(
            ActiveCampaignSelectionMutationLease selectionLease,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (selectionLease == null || selectionLease.CurrentHead == null ||
                selectionLease.Files == null || !selectionLease.IsLeaseCustodyCurrent() ||
                !TryResolveRoot(selectionLease.StoreRoot, out string rootPath, out failure) ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out string catalogRoot, out Guid storeId) ||
                storeId != selectionLease.StoreId ||
                !string.Equals(catalogRoot, Path.GetFullPath(selectionLease.CatalogRoot),
                    StringComparison.Ordinal) ||
                !string.Equals(rootPath, Path.GetFullPath(selectionLease.StoreRoot),
                    StringComparison.Ordinal)) return false;

            return TryOpenCommittedCoreForInitializedInterval(selectionLease,
                out snapshot, out failure);
        }

        private static bool TryOpenCommittedCoreForInitializedInterval(
            ActiveCampaignSelectionMutationLease selectionLease,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            string rootPath = selectionLease.StoreRoot;
            CampaignRevisionReference expectedHead = selectionLease.CurrentHead;
            ICheckpointPublicationFiles files = selectionLease.Files;
            CheckpointStagedCandidate verified = null;
            try
            {
                if (!TryValidateManagedDirectoriesReadOnlyForInitializedInterval(rootPath,
                        selectionLease) ||
                    !TryReadCommittedHeadForInitializedInterval(selectionLease, out failure))
                    return false;

                string committedPath = CommittedPath(rootPath, expectedHead);
                if (files.DirectoryExists(committedPath))
                {
                    failure = CheckpointPublicationFailure.PathRejected;
                    return false;
                }
                if (!files.FileExists(committedPath))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(committedPath,
                        Guid.Empty, new PublicationStagingFiles(files), expectedHead,
                        out verified, out CheckpointStagingFailure stagingFailure) ||
                    verified == null)
                {
                    failure = stagingFailure == CheckpointStagingFailure.PathRejected
                        ? CheckpointPublicationFailure.PathRejected
                        : stagingFailure == CheckpointStagingFailure.StorageFailure
                            ? CheckpointPublicationFailure.StorageFailure
                            : CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }

                if (!CheckpointRevisionIndexStore.TryOpenExactVerifiedUnderLease(rootPath,
                        verified, files, out CheckpointRevisionIndex revisionIndex) ||
                    !RetainedCharacterRecords.TryFromManifest(verified.Manifest,
                        out RetainedCharacterRecords retained, out _) ||
                    !CheckpointTransitionWitnessStore.TryOpenExactUnderLease(rootPath,
                        verified.Manifest, expectedHead, files,
                        out CheckpointTransitionWitness transitionWitness))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }

                if (!TryReadCommittedHeadForInitializedInterval(selectionLease,
                        out failure) || !selectionLease.IsLeaseCustodyCurrent()) return false;

                snapshot = new CheckpointCommittedSnapshot(verified, retained,
                    revisionIndex, transitionWitness, rootPath, files);
                verified = null;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                snapshot = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            finally
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception)
                    {
                        snapshot = null;
                        failure = CheckpointPublicationFailure.StorageFailure;
                    }
                }
            }
        }

        private static bool TryReadCommittedHeadForInitializedInterval(
            ActiveCampaignSelectionMutationLease selectionLease,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.JournalInFlight;
            if (selectionLease == null || selectionLease.CurrentHead == null ||
                selectionLease.Files == null) return false;
            string rootPath = selectionLease.StoreRoot;
            Guid campaignId = selectionLease.CampaignId;
            ICheckpointPublicationFiles files = selectionLease.Files;
            string headPath = HeadPath(rootPath, campaignId);
            string journalPath = JournalPath(rootPath, campaignId);

            bool HasConflictingState()
                => files.FileExists(journalPath) || files.DirectoryExists(journalPath) ||
                    CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                    !CheckpointReplicaInstallStore.TryVerifyAnyRetiredDispositionReadOnlyUnderLease(
                        selectionLease.StoreId, rootPath, files) ||
                    HasUnallowedSelectionJournal(rootPath, campaignId, files, null);

            if (HasConflictingState()) return false;
            if (files.DirectoryExists(headPath))
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            CampaignRevisionReference head = ReadHead(headPath, files, out bool present);
            if (!present)
            {
                failure = CheckpointPublicationFailure.HeadMissing;
                return false;
            }
            if (head == null || head.CampaignId != campaignId)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (!head.Equals(selectionLease.CurrentHead))
            {
                failure = CheckpointPublicationFailure.HeadMismatch;
                return false;
            }
            if (HasConflictingState()) return false;
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        /// <summary>Opens the destination while recovery owns its exact catalog intent.</summary>
        internal static bool TryOpenCommittedForSelectionRecoveryUnderLease(
            string rootPath, CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files, byte[] exactSelectionJournal,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            failure = CheckpointPublicationFailure.JournalInFlight;
            if (exactSelectionJournal == null || expectedHead == null || files == null ||
                !ActiveCampaignSelectionStore.IsExactActiveSelectionJournalForStoreRoot(
                    rootPath, expectedHead.CampaignId, files, exactSelectionJournal))
                return false;
            return TryOpenCommittedCore(rootPath, expectedHead, files, true,
                exactSelectionJournal, out snapshot, out failure);
        }

        /// <summary>
        /// Rechecks that an exact snapshot reference is still the campaign head.
        /// The bound file adapter and root come from the snapshot that originally
        /// opened the committed bytes; callers cannot substitute a path after
        /// content admission.
        /// </summary>
        internal static bool IsCurrentCommittedHead(string root,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files)
        {
            if (expectedHead == null || files == null ||
                !TryResolveRoot(root, out string rootPath, out _)) return false;
            CheckpointPublicationLease catalogLease = null;
            bool managedStore = CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                rootPath, out string catalogRoot);
            if (managedStore && !CheckpointPublicationLease.TryAcquire(catalogRoot,
                    out catalogLease, out _)) return false;
            using (catalogLease)
            {
                try
                {
                    if (managedStore &&
                        !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                            catalogRoot, expectedHead.CampaignId, files)) return false;
                    if (!CheckpointPublicationLease.TryAcquire(rootPath,
                            out CheckpointPublicationLease lease, out _)) return false;
                    using (lease)
                    {
                    return TryValidateManagedDirectories(rootPath) &&
                        TryReadCommittedHead(files,
                            rootPath,
                            HeadPath(rootPath, expectedHead.CampaignId),
                            JournalPath(rootPath, expectedHead.CampaignId),
                            expectedHead, null, out _);
                    }
                }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// Reads one exact retained ancestor container without requiring it to
        /// remain the current head. Its entire container is reverified against
        /// the supplied immutable reference while the root lease is held.
        /// </summary>
        internal static bool TryReadHistoricalManifest(string root,
            CampaignRevisionReference expectedReference,
            ICheckpointPublicationFiles files, out CheckpointManifest manifest)
        {
            manifest = null;
            if (expectedReference == null || files == null ||
                !TryResolveRoot(root, out string rootPath, out _)) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                CheckpointStagedCandidate verified = null;
                CheckpointManifest candidateManifest = null;
                bool valid = false;
                try
                {
                    if (TryValidateManagedDirectories(rootPath))
                    {
                        string committedPath = CommittedPath(rootPath, expectedReference);
                        if (!files.DirectoryExists(committedPath) &&
                            files.FileExists(committedPath) &&
                            CheckpointStagingStore.TryOpenVerifiedContainer(
                                committedPath, Guid.Empty,
                                new PublicationStagingFiles(files), expectedReference,
                                out verified, out _) && verified != null &&
                            verified.Reference.Equals(expectedReference))
                        {
                            candidateManifest = verified.Manifest;
                            valid = candidateManifest != null;
                        }
                    }
                }
                catch (Exception)
                {
                    valid = false;
                }
                finally
                {
                    try { verified?.Dispose(); }
                    catch (Exception) { valid = false; }
                }
                if (!valid) return false;
                manifest = candidateManifest;
                return true;
            }
        }

        private static bool TryOpenCommittedCore(string root,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            bool alreadyUnderLease, out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
            => TryOpenCommittedCore(root, expectedHead, files, alreadyUnderLease,
                null, out snapshot, out failure);

        private static bool TryOpenCommittedCore(string root,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            bool alreadyUnderLease, byte[] allowedSelectionJournal,
            out CheckpointCommittedSnapshot snapshot,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (expectedHead == null)
            {
                failure = CheckpointPublicationFailure.InvalidCandidate;
                return false;
            }
            if (files == null)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            CheckpointPublicationLease lease = null;
            if (!alreadyUnderLease && !CheckpointPublicationLease.TryAcquire(rootPath,
                    out lease, out failure)) return false;

            CheckpointStagedCandidate verified = null;
            try
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }

                string headPath = HeadPath(rootPath, expectedHead.CampaignId);
                string journalPath = JournalPath(rootPath, expectedHead.CampaignId);
                if (!TryReadCommittedHead(files, rootPath, headPath, journalPath, expectedHead,
                        allowedSelectionJournal,
                        out failure)) return false;

                string committedPath = CommittedPath(rootPath, expectedHead);
                if (files.DirectoryExists(committedPath))
                {
                    failure = CheckpointPublicationFailure.PathRejected;
                    return false;
                }
                if (!files.FileExists(committedPath))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(committedPath,
                        Guid.Empty, new PublicationStagingFiles(files), expectedHead,
                        out verified, out CheckpointStagingFailure stagingFailure) ||
                    verified == null)
                {
                    failure = stagingFailure == CheckpointStagingFailure.PathRejected
                        ? CheckpointPublicationFailure.PathRejected
                        : stagingFailure == CheckpointStagingFailure.StorageFailure
                            ? CheckpointPublicationFailure.StorageFailure
                            : CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }

                if (!CheckpointRevisionIndexStore.TryPersistVerifiedUnderLease(rootPath,
                        verified, files, out CheckpointRevisionIndex revisionIndex, out _))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }

                if (!RetainedCharacterRecords.TryFromManifest(verified.Manifest,
                        out RetainedCharacterRecords retained, out _))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }

                if (!CheckpointTransitionWitnessStore.TryOpenOrMigrateUnderLease(
                        rootPath, verified.Manifest, expectedHead, files,
                        out CheckpointTransitionWitness transitionWitness, out _))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }

                // Verification reads can invoke trusted storage callbacks. Recheck
                // both commit markers while custody is still held, then transfer the
                // already-open verified handle without reopening or guessing.
                if (!TryReadCommittedHead(files, rootPath, headPath, journalPath, expectedHead,
                        allowedSelectionJournal,
                        out failure)) return false;

                snapshot = new CheckpointCommittedSnapshot(verified, retained,
                    revisionIndex, transitionWitness, rootPath, files);
                verified = null;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                snapshot = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            finally
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception)
                    {
                        snapshot = null;
                        failure = CheckpointPublicationFailure.StorageFailure;
                    }
                }
                if (lease != null) lease.Dispose();
            }
        }

        /// <summary>
        /// Recovers the selected campaign and opens its exact resulting head while
        /// holding one root lease across both operations. It never discovers a
        /// campaign by scanning filenames; a missing or invalid head stays absent.
        /// </summary>
        public static bool TryRecoverAndOpenIndexedCurrent(string root, Guid campaignId,
            out CheckpointCommittedSnapshot snapshot, out CheckpointRecoveryOutcome outcome,
            out CheckpointPublicationFailure failure)
            => TryRecoverAndOpenIndexedCurrent(root, campaignId, Files, out snapshot,
                out outcome, out failure);

        internal static bool TryRecoverAndOpenIndexedCurrent(string root, Guid campaignId,
            ICheckpointPublicationFiles files, out CheckpointCommittedSnapshot snapshot,
            out CheckpointRecoveryOutcome outcome, out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            outcome = CheckpointRecoveryOutcome.None;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (campaignId == Guid.Empty)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (files == null)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            CheckpointPublicationLease catalogLease = null;
            bool managedStore = CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                rootPath, out string catalogRoot);
            if (managedStore)
            {
                if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out catalogLease, out failure)) return false;
            }
            using (catalogLease)
            {
                if (managedStore &&
                    !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                        catalogRoot, campaignId, files))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquire(rootPath,
                        out CheckpointPublicationLease lease, out failure)) return false;
                using (lease)
                    return TryRecoverAndOpenIndexedCurrentUnderLease(rootPath, campaignId,
                        files, out snapshot, out outcome, out failure);
            }
        }

        private static bool TryRecoverAndOpenIndexedCurrentUnderLease(string rootPath,
            Guid campaignId, ICheckpointPublicationFiles files,
            out CheckpointCommittedSnapshot snapshot, out CheckpointRecoveryOutcome outcome,
            out CheckpointPublicationFailure failure)
        {
            snapshot = null;
            outcome = CheckpointRecoveryOutcome.None;
            if (!TryRecoverUnderLease(rootPath, campaignId, files, out outcome,
                    out CampaignRevisionReference head, out failure)) return false;
            if (head == null)
            {
                failure = CheckpointPublicationFailure.HeadMissing;
                return false;
            }
            return TryOpenCommittedUnderLease(rootPath, head, files, out snapshot,
                out failure);
        }

        /// <summary>
        /// Decides whether one returning character may install its own record at
        /// the exact recovered current head. A v2 history membership proof is read
        /// from the persisted node store; legacy or pre-segment references use a
        /// complete bounded walk of at most 4096 verified containers.
        /// </summary>
        public static CharacterRecordDecision DecideReturnAtCurrent(string root,
            Guid campaignId, ulong steamId, CharacterRecordLineage recordedRecord,
            out CampaignHeadFailure ancestryFailure,
            out CheckpointPublicationFailure publicationFailure)
            => DecideReturnAtCurrent(root, campaignId, steamId, recordedRecord, Files,
                out ancestryFailure, out publicationFailure);

        internal static CharacterRecordDecision DecideReturnAtCurrent(string root,
            Guid campaignId, ulong steamId, CharacterRecordLineage recordedRecord,
            ICheckpointPublicationFiles files, out CampaignHeadFailure ancestryFailure,
            out CheckpointPublicationFailure publicationFailure)
        {
            ancestryFailure = CampaignHeadFailure.None;
            publicationFailure = CheckpointPublicationFailure.InvalidRoot;
            if (recordedRecord == null)
            {
                ancestryFailure = CampaignHeadFailure.MissingReference;
                publicationFailure = CheckpointPublicationFailure.None;
                return CharacterRecordDecision.ProfileNotLineageAware;
            }
            if (steamId == 0UL || steamId != recordedRecord.SteamId)
            {
                ancestryFailure = CampaignHeadFailure.InvalidSteamId;
                publicationFailure = CheckpointPublicationFailure.InvalidCandidate;
                return CharacterRecordDecision.UnknownCharacter;
            }
            if (!TryResolveRoot(root, out string rootPath, out publicationFailure))
                return CharacterRecordDecision.UnprovenAncestry;
            if (campaignId == Guid.Empty)
            {
                publicationFailure = CheckpointPublicationFailure.InvalidHead;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            if (files == null)
            {
                publicationFailure = CheckpointPublicationFailure.StorageFailure;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            CheckpointPublicationLease catalogLease = null;
            bool managedStore = CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                rootPath, out string catalogRoot);
            if (managedStore && !CheckpointPublicationLease.TryAcquire(catalogRoot,
                    out catalogLease, out publicationFailure))
                return CharacterRecordDecision.UnprovenAncestry;

            using (catalogLease)
            {
                if (managedStore &&
                    !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                        catalogRoot, campaignId, files))
                {
                    publicationFailure = CheckpointPublicationFailure.JournalInFlight;
                    return CharacterRecordDecision.UnprovenAncestry;
                }
                if (!CheckpointPublicationLease.TryAcquire(rootPath,
                        out CheckpointPublicationLease lease, out publicationFailure))
                    return CharacterRecordDecision.UnprovenAncestry;
                using (lease)
                {
                if (!TryRecoverAndOpenIndexedCurrentUnderLease(rootPath, campaignId, files,
                        out CheckpointCommittedSnapshot snapshot, out _, out publicationFailure) ||
                    snapshot == null)
                    return CharacterRecordDecision.UnprovenAncestry;
                using (snapshot)
                {
                    if (!TryMakeHeadReference(snapshot.Reference, out CampaignHeadReference currentHead))
                    {
                        publicationFailure = CheckpointPublicationFailure.InvalidHead;
                        ancestryFailure = CampaignHeadFailure.UnprovenAncestry;
                        return CharacterRecordDecision.UnprovenAncestry;
                    }

                    // Unknown actors, divergent campaigns, rewinds and direct
                    // current-head equality need no historical store lookup.
                    if (!snapshot.RevisionIndex.TryGetCharacter(steamId,
                            out CheckpointCharacterReference hostRecord))
                    {
                        publicationFailure = CheckpointPublicationFailure.None;
                        return snapshot.RetainedCharacters.DecideReturn(steamId,
                            recordedRecord, currentHead, (CampaignHeadChain)null,
                            out ancestryFailure);
                    }
                    if (recordedRecord.Head.CampaignId != currentHead.CampaignId ||
                        recordedRecord.Head.Revision >= currentHead.Revision)
                    {
                        publicationFailure = CheckpointPublicationFailure.None;
                        return snapshot.RetainedCharacters.DecideReturn(steamId,
                            recordedRecord, currentHead, (CampaignHeadChain)null,
                            out ancestryFailure);
                    }

                    if (!TryMakeRevisionReference(recordedRecord.Head,
                            out CampaignRevisionReference selectedReference))
                    {
                        publicationFailure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                        ancestryFailure = CampaignHeadFailure.UnprovenAncestry;
                        return CharacterRecordDecision.UnprovenAncestry;
                    }

                    if (snapshot.Manifest.HasHistory &&
                        recordedRecord.Head.CampaignId == snapshot.Reference.CampaignId &&
                        recordedRecord.Head.Revision >= snapshot.Manifest.HistoryStartRevision)
                    {
                        if (!CheckpointHistoryStore.TryOpen(rootPath,
                                out CheckpointHistoryStore historyStore, out _) ||
                            !CheckpointHistory.TryCreateMembershipProof(snapshot.Manifest,
                                selectedReference, historyStore,
                                out CheckpointHistoryMembershipProof proof, out _) ||
                            !CheckpointHistory.TryVerifyMembership(snapshot.Manifest, proof,
                                out VerifiedCheckpointAncestry ancestry, out _))
                        {
                            publicationFailure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                            ancestryFailure = CampaignHeadFailure.UnprovenAncestry;
                            return CharacterRecordDecision.UnprovenAncestry;
                        }
                        publicationFailure = CheckpointPublicationFailure.None;
                        return snapshot.RetainedCharacters.DecideReturn(steamId,
                            recordedRecord, currentHead, ancestry, out ancestryFailure);
                    }

                    ulong currentToRecordedDistance =
                        currentHead.Revision - recordedRecord.Head.Revision;
                    if (snapshot.Manifest.HasHistory &&
                        recordedRecord.Head.Revision < snapshot.Manifest.HistoryStartRevision &&
                        currentToRecordedDistance >= (ulong)CampaignHeadChain.MaximumLinks)
                    {
                        if (!TryBuildLegacyBridgeAncestryUnderLease(rootPath, files,
                                snapshot.Manifest, snapshot.Reference, selectedReference,
                                verifyEveryPrefixContainer: true,
                                out VerifiedCheckpointAncestry bridgeAncestry,
                                out _, out CheckpointPublicationFailure bridgeFailure))
                        {
                            publicationFailure = bridgeFailure;
                            ancestryFailure = bridgeFailure == CheckpointPublicationFailure.HistoricalAncestryLimitExceeded
                                ? CampaignHeadFailure.ChainTooLong
                                : CampaignHeadFailure.UnprovenAncestry;
                            return CharacterRecordDecision.UnprovenAncestry;
                        }
                        publicationFailure = CheckpointPublicationFailure.None;
                        return snapshot.RetainedCharacters.DecideReturn(steamId,
                            recordedRecord, currentHead, bridgeAncestry,
                            out ancestryFailure);
                    }

                    if (!TryBuildLegacyReturnChainUnderLease(rootPath, files,
                            snapshot.Manifest, snapshot.Reference, selectedReference,
                            out CampaignHeadChain chain,
                            out CheckpointPublicationFailure chainFailure))
                    {
                        publicationFailure = chainFailure;
                        ancestryFailure = chainFailure == CheckpointPublicationFailure.HistoricalAncestryLimitExceeded
                            ? CampaignHeadFailure.ChainTooLong
                            : CampaignHeadFailure.UnprovenAncestry;
                        return CharacterRecordDecision.UnprovenAncestry;
                    }
                    publicationFailure = CheckpointPublicationFailure.None;
                    return snapshot.RetainedCharacters.DecideReturn(steamId,
                        recordedRecord, currentHead, chain, out ancestryFailure);
                }
                }
            }
        }

        private static bool TryReadCommittedHead(ICheckpointPublicationFiles files,
            string rootPath, string headPath, string journalPath,
            CampaignRevisionReference expectedHead,
            byte[] allowedSelectionJournal,
            out CheckpointPublicationFailure failure)
        {
            if (files.FileExists(journalPath) || files.DirectoryExists(journalPath) ||
                CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                !CheckpointReplicaInstallStore.TryReestablishRetiredDispositionForManagedStoreUnderLease(
                    rootPath, expectedHead.CampaignId, files) ||
                HasUnallowedSelectionJournal(rootPath, expectedHead.CampaignId,
                    files, allowedSelectionJournal))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                return false;
            }
            if (files.DirectoryExists(headPath))
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }

            bool present;
            CampaignRevisionReference stored = ReadHead(headPath, files, out present);
            if (!present)
            {
                failure = CheckpointPublicationFailure.HeadMissing;
                return false;
            }
            if (stored == null || stored.CampaignId != expectedHead.CampaignId)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (!stored.Equals(expectedHead))
            {
                failure = CheckpointPublicationFailure.HeadMismatch;
                return false;
            }
            // ReadHead invokes storage callbacks while opening and reading the
            // marker. Check once more afterward so a journal that appears during
            // that final head read cannot be returned as committed custody.
            if (files.FileExists(journalPath) || files.DirectoryExists(journalPath) ||
                CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                !CheckpointReplicaInstallStore.TryReestablishRetiredDispositionForManagedStoreUnderLease(
                    rootPath, expectedHead.CampaignId, files) ||
                HasUnallowedSelectionJournal(rootPath, expectedHead.CampaignId,
                    files, allowedSelectionJournal))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool HasUnallowedSelectionJournal(string rootPath,
            Guid campaignId, ICheckpointPublicationFiles files,
            byte[] allowedSelectionJournal)
        {
            if (!ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                    rootPath, campaignId, files)) return false;
            return allowedSelectionJournal == null ||
                !ActiveCampaignSelectionStore.IsExactActiveSelectionJournalForStoreRoot(
                    rootPath, campaignId, files, allowedSelectionJournal);
        }

        /// <summary>
        /// The exact committed-container path a revision reference maps to under a
        /// trusted root. Naming is not custody: callers must still reverify the bytes
        /// before materializing anything from them.
        /// </summary>
        public static bool TryGetCommittedPath(string root, CampaignRevisionReference reference,
            out string path, out CheckpointPublicationFailure failure)
        {
            path = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (!TryValidateManagedDirectories(rootPath))
            {
                failure = CheckpointPublicationFailure.InvalidRoot;
                return false;
            }
            if (reference == null)
            {
                failure = CheckpointPublicationFailure.InvalidCandidate;
                return false;
            }
            path = CommittedPath(rootPath, reference);
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        /// <summary>
        /// Promotes a reverified candidate and advances the head, in that order, with
        /// the journal recording the intent between them. The candidate manifest, the
        /// exact parent manifest, the current head, the frozen roster and the prepared
        /// active records must validate as the reviewed selection contract before the
        /// first byte is written. This boundary proves the exact bytes, the exact
        /// parent and the reviewed selection, not typed payload meaning, grant
        /// delivery or a committed peer receipt.
        /// </summary>
        public static bool TryPublish(string root, CheckpointStagedCandidate candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, out CampaignRevisionReference committedHead,
            out CheckpointPublicationFailure failure)
            => TryPublish(root, candidate, parent, expectedParent, frozenActiveRoster,
                preparedActiveRecords, operationId, Files, out committedHead, out failure);

        /// <summary>
        /// Publishes a revision-one fork from an explicitly selected historical
        /// source revision. The independently observed source head must still be
        /// current, and the selected revision must be proven in its bounded Continue
        /// ancestry before any journal or target artifact is written.
        /// </summary>
        public static bool TryPublish(string root, CheckpointStagedCandidate candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            CampaignRevisionReference observedSourceHead,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, out CampaignRevisionReference committedHead,
            out CheckpointPublicationFailure failure)
            => TryPublishCore(root, candidate, parent, expectedParent, observedSourceHead,
                frozenActiveRoster, preparedActiveRecords, operationId, true, Files, null,
                out committedHead, out failure);

        internal static bool TryPublish(string root, CheckpointStagedCandidate candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, ICheckpointPublicationFiles files,
            out CampaignRevisionReference committedHead, out CheckpointPublicationFailure failure)
            => TryPublishCore(root, candidate, parent, expectedParent, null,
                frozenActiveRoster, preparedActiveRecords, operationId, false, files, null,
                out committedHead, out failure);

        internal static bool TryPublish(string root, CheckpointStagedCandidate candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            CampaignRevisionReference observedSourceHead,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, ICheckpointPublicationFiles files,
            out CampaignRevisionReference committedHead, out CheckpointPublicationFailure failure)
            => TryPublishCore(root, candidate, parent, expectedParent, observedSourceHead,
                frozenActiveRoster, preparedActiveRecords, operationId, true, files, null,
                out committedHead, out failure);

        internal static bool TryPublishWithPreJournalValidation(string root,
            CheckpointStagedCandidate candidate, CheckpointManifest parent,
            CampaignRevisionReference expectedParent,
            IList<ulong> frozenActiveRoster,
            IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, CheckpointPreJournalValidation validation,
            out CampaignRevisionReference committedHead,
            out CheckpointPublicationFailure failure)
            => TryPublishCore(root, candidate, parent, expectedParent, null,
                frozenActiveRoster, preparedActiveRecords, operationId, false, Files,
                validation, out committedHead, out failure);

        /// <summary>
        /// The same guarded publication for a caller that supplies its own storage
        /// files (for example a fenced native-bootstrap view). The validation runs
        /// under the publication lease immediately before the durable intent; a
        /// false result leaves no journal and no head change.
        /// </summary>
        internal static bool TryPublishWithPreJournalValidation(string root,
            CheckpointStagedCandidate candidate, CheckpointManifest parent,
            CampaignRevisionReference expectedParent,
            IList<ulong> frozenActiveRoster,
            IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, ICheckpointPublicationFiles files,
            CheckpointPreJournalValidation validation,
            out CampaignRevisionReference committedHead,
            out CheckpointPublicationFailure failure)
            => TryPublishCore(root, candidate, parent, expectedParent, null,
                frozenActiveRoster, preparedActiveRecords, operationId, false, files,
                validation, out committedHead, out failure);

        private static bool TryPublishCore(string root, CheckpointStagedCandidate candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            CampaignRevisionReference observedSourceHead,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            Guid operationId, bool historicalFork, ICheckpointPublicationFiles files,
            CheckpointPreJournalValidation preJournalValidation,
            out CampaignRevisionReference committedHead, out CheckpointPublicationFailure failure)
        {
            committedHead = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (candidate == null || candidate.Manifest == null ||
                candidate.Manifest.Lineage == null || candidate.Reference == null)
            {
                failure = CheckpointPublicationFailure.InvalidCandidate;
                return false;
            }
            if (candidate.StageId == Guid.Empty || operationId == Guid.Empty)
            {
                failure = CheckpointPublicationFailure.InvalidStageId;
                return false;
            }
            if (!CheckpointManifestCodec.TryGetReference(candidate.Manifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !candidate.Reference.Equals(manifestReference))
            {
                failure = CheckpointPublicationFailure.InvalidCandidate;
                return false;
            }
            bool isFork = candidate.Manifest.Lineage.Kind == CampaignLineageKind.Fork;
            if (historicalFork && (observedSourceHead == null || !isFork ||
                expectedParent == null ||
                expectedParent.CampaignId != observedSourceHead.CampaignId ||
                expectedParent.Revision >= observedSourceHead.Revision))
            {
                failure = CheckpointPublicationFailure.InvalidParent;
                return false;
            }

            CampaignRevisionReference target = candidate.Reference;
            string headPath = HeadPath(rootPath, target.CampaignId);
            string journalPath = JournalPath(rootPath, target.CampaignId);
            CheckpointPublicationLease catalogLease = null;
            string catalogRoot = null;
            if (CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out catalogRoot))
            {
                if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out catalogLease, out failure)) return false;
            }
            using (catalogLease)
            {
            if (catalogRoot != null &&
                !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                    catalogRoot, target.CampaignId, files))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out failure)) return false;
            using (lease)
            try
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                if (CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                    !CheckpointReplicaInstallStore.TryReestablishRetiredDispositionForManagedStoreUnderLease(
                        rootPath, target.CampaignId, files) ||
                    ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                        rootPath, target.CampaignId, files))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                if (files.FileExists(journalPath))
                {
                    // An unresolved attempt must be recovered before another starts.
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                if (files.DirectoryExists(journalPath))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }

                bool present;
                CampaignRevisionReference current = ReadHead(headPath, files, out present);
                if (present && current == null)
                {
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
                if (isFork && files.DirectoryExists(headPath))
                {
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
                CampaignRevisionReference selectionParent = current;
                bool atTargetParent = isFork
                    ? !present
                    : expectedParent == null ? !present : present && current.Equals(expectedParent);
                if (!atTargetParent)
                {
                    failure = CheckpointPublicationFailure.HeadMismatch;
                    return false;
                }

                if (isFork)
                {
                    if (historicalFork)
                    {
                        if (!TryValidateHistoricalForkSource(rootPath, expectedParent,
                                observedSourceHead, files, out selectionParent, out failure))
                            return false;
                        if (!CheckpointManifestCodec.TryGetReference(parent,
                                out CampaignRevisionReference suppliedParent, out _) ||
                            !selectionParent.Equals(suppliedParent))
                        {
                            failure = CheckpointPublicationFailure.SelectionRejected;
                            return false;
                        }
                    }
                    else if (!TryValidateForkSource(rootPath, expectedParent, files,
                            out selectionParent, out failure)) return false;
                }

                if (!CheckpointManifestSelection.TryValidate(candidate.Manifest, parent,
                        expectedParent, selectionParent, frozenActiveRoster,
                        preparedActiveRecords, out _))
                {
                    failure = CheckpointPublicationFailure.SelectionRejected;
                    return false;
                }

                if (!CheckpointPublicationReservationStore.TryValidateForPublicationUnderLease(
                        rootPath, candidate, expectedParent, observedSourceHead,
                        operationId, historicalFork, files, out failure)) return false;

                // Specialized content evidence is checked while the same lease
                // excludes cooperating writers. Any failure or exception stops
                // before the durable intent exists; ordinary publication callers
                // leave this optional guard unset.
                if (preJournalValidation != null)
                {
                    if (!preJournalValidation(rootPath, files, out failure))
                    {
                        if (failure == CheckpointPublicationFailure.None)
                            failure = CheckpointPublicationFailure.ContentMismatch;
                        return false;
                    }
                }

                // Reservation and source verification may invoke trusted storage
                // callbacks. Recheck both the selected source and target head after
                // those reads, immediately before writing the durable journal.
                if (isFork)
                {
                    bool sourceRechecked = historicalFork
                        ? TryValidateHistoricalForkSource(rootPath, expectedParent,
                            observedSourceHead, files, out _, out failure)
                        : TryValidateForkSource(rootPath, expectedParent, files,
                            out _, out failure);
                    if (!sourceRechecked) return false;
                }
                bool targetPresent;
                CampaignRevisionReference targetHead = ReadHead(headPath, files,
                    out targetPresent);
                bool targetStillAtParent = isFork || expectedParent == null
                    ? !targetPresent
                    : targetPresent && targetHead != null && targetHead.Equals(expectedParent);
                if (!targetStillAtParent || files.DirectoryExists(headPath) ||
                    files.FileExists(journalPath) || files.DirectoryExists(journalPath))
                {
                    failure = files.FileExists(journalPath) || files.DirectoryExists(journalPath)
                        ? CheckpointPublicationFailure.JournalInFlight
                        : CheckpointPublicationFailure.HeadMismatch;
                    return false;
                }

                CheckpointPublicationJournal journal;
                bool journalCreated = historicalFork
                    ? CheckpointPublicationJournal.TryCreateHistoricalFork(operationId,
                        expectedParent, observedSourceHead, target, candidate.StageId,
                        out journal, out failure)
                    : CheckpointPublicationJournal.TryCreate(operationId, expectedParent,
                        target, candidate.StageId, out journal, out failure);
                if (!journalCreated)
                {
                    return false;
                }
                if (!CheckpointPublicationJournal.TryEncode(journal, out byte[] payload,
                        out failure))
                {
                    return false;
                }
                CreateDirectory(files, Path.GetDirectoryName(journalPath));
                if (!WriteDurableNew(files, journalPath, payload))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }

                string committedPath = CommittedPath(rootPath, target);
                if (!TryPromote(files, candidate, rootPath, committedPath, out failure))
                {
                    // The journal stays for recovery: nothing is committed yet.
                    return false;
                }
                bool sourceStillValid = !isFork || (historicalFork
                    ? TryValidateHistoricalForkSource(rootPath, expectedParent,
                        observedSourceHead, files, out _, out failure)
                    : TryValidateForkSource(rootPath, expectedParent, files,
                        out _, out failure));
                if (!sourceStillValid)
                {
                    // Keep both the journal and promoted container. Recovery will
                    // complete only if the exact source is still current.
                    return false;
                }
                if (!TryPersistHistoryTransitionUnderLease(rootPath, files, candidate.Manifest,
                        parent, expectedParent, out failure))
                    return false;
                if (!CheckpointTransitionWitnessStore.TryPersistVerifiedUnderLease(
                        rootPath, candidate.Manifest, parent, files, out _, out _))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }
                if (!TryPersistRevisionIndexUnderLease(rootPath, files, target, out _, out _))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }
                sourceStillValid = !isFork || (historicalFork
                    ? TryValidateHistoricalForkSource(rootPath, expectedParent,
                        observedSourceHead, files, out _, out failure)
                    : TryValidateForkSource(rootPath, expectedParent, files,
                        out _, out failure));
                if (!sourceStillValid)
                {
                    // Index persistence opens and closes callback-capable storage
                    // handles. Revalidate the source after those callbacks and keep
                    // the target journal if its authority changed.
                    return false;
                }
                if (!TryAdvanceHead(files, headPath, isFork ? null : expectedParent, target))
                {
                    // The bytes are promoted; recovery completes or rolls back.
                    failure = CheckpointPublicationFailure.HeadMismatch;
                    return false;
                }
                committedHead = target;
                if (!TryPersistLocalCommitAnchorForManagedCommit(rootPath,
                        candidate.Manifest, target, files))
                {
                    // The head has committed. Keep its publication intent so
                    // recovery can finish the anchor without rolling the head back.
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }
                TryDeleteQuiet(files, journalPath);
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                committedHead = null;
                return false;
            }
            }
        }

        /// <summary>
        /// Resolves an interrupted publication deterministically. It never deletes the
        /// journal when the durable state disagrees with it: an unresolvable combination
        /// is reported and preserved rather than repaired by guessing. A resolved
        /// outcome clears the journal (best effort); if clearing fails, the same outcome
        /// is reported again on the next pass, so an uncleared journal never changes a
        /// decision.
        /// </summary>
        public static bool TryRecover(string root, Guid campaignId,
            out CheckpointRecoveryOutcome outcome, out CampaignRevisionReference head,
            out CheckpointPublicationFailure failure)
            => TryRecover(root, campaignId, Files, out outcome, out head, out failure);

        internal static bool TryRecover(string root, Guid campaignId,
            ICheckpointPublicationFiles files, out CheckpointRecoveryOutcome outcome,
            out CampaignRevisionReference head, out CheckpointPublicationFailure failure)
            => TryRecoverCore(root, campaignId, files, false, null, out outcome,
                out head, out failure);

        internal static bool TryRecoverUnderLease(string rootPath, Guid campaignId,
            ICheckpointPublicationFiles files, out CheckpointRecoveryOutcome outcome,
            out CampaignRevisionReference head, out CheckpointPublicationFailure failure)
            => TryRecoverCore(rootPath, campaignId, files, true, null, out outcome,
                out head, out failure);

        internal static bool TryRecoverSelectedUnderLease(string rootPath, Guid campaignId,
            ICheckpointPublicationFiles files,
            Func<byte[], bool, CampaignRevisionReference, bool> continuationGuard,
            out CheckpointRecoveryOutcome outcome, out CampaignRevisionReference head,
            out CheckpointPublicationFailure failure)
            => TryRecoverCore(rootPath, campaignId, files, true,
                continuationGuard ?? throw new ArgumentNullException(nameof(continuationGuard)),
                out outcome, out head, out failure);

        private static bool TryRecoverCore(string root, Guid campaignId,
            ICheckpointPublicationFiles files, bool alreadyUnderLease,
            Func<byte[], bool, CampaignRevisionReference, bool> continuationGuard,
            out CheckpointRecoveryOutcome outcome, out CampaignRevisionReference head,
            out CheckpointPublicationFailure failure)
        {
            outcome = CheckpointRecoveryOutcome.None;
            head = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (campaignId == Guid.Empty)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }

            CheckpointPublicationLease catalogLease = null;
            string catalogRoot = null;
            bool managedStore = CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                rootPath, out catalogRoot);
            if (managedStore && alreadyUnderLease)
            {
                // Under-lease callers must already hold catalog before store.
                // The only production callers are the combined current-reader
                // paths, which acquire that pair in order before entering here.
                if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                        catalogRoot, campaignId, files))
                {
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    return false;
                }
            }
            else if (managedStore &&
                !CheckpointPublicationLease.TryAcquire(catalogRoot,
                    out catalogLease, out failure)) return false;
            using (catalogLease)
            {
            if (managedStore && !alreadyUnderLease &&
                !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                    catalogRoot, campaignId, files))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                outcome = CheckpointRecoveryOutcome.Ambiguous;
                return false;
            }
            CheckpointPublicationLease lease = null;
            if (!alreadyUnderLease && !CheckpointPublicationLease.TryAcquire(rootPath,
                    out lease, out failure)) return false;
            try
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                if (CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                    !CheckpointReplicaInstallStore.TryReestablishRetiredDispositionForManagedStoreUnderLease(
                        rootPath, campaignId, files) ||
                    ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                        rootPath, campaignId, files))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.JournalInFlight;
                    return false;
                }
                // A crash can strand writer temporaries and torn pending claims. They
                // block retention and reservations while they stay, so recovery moves
                // them aside (with a reason, never deleting them) before it reads state.
                QuarantineStrandedTemporariesUnderLease(rootPath, files);
                string headPath = HeadPath(rootPath, campaignId);
                string journalPath = JournalPath(rootPath, campaignId);
                bool present;
                head = ReadHead(headPath, files, out present);
                CampaignRevisionReference expectedHeadDuringRecovery = head;
                if (files.DirectoryExists(headPath))
                {
                    head = null;
                    if (files.FileExists(journalPath) || files.DirectoryExists(journalPath))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    }
                    else
                    {
                        failure = CheckpointPublicationFailure.InvalidHead;
                    }
                    return false;
                }
                if (!files.FileExists(journalPath) && !files.DirectoryExists(journalPath))
                {
                    if ((present && (head == null || head.CampaignId != campaignId)) ||
                        files.DirectoryExists(headPath))
                    {
                        // A head that exists but cannot be read names no committed
                        // revision; reporting "nothing in flight" would hide that.
                        head = null;
                        failure = CheckpointPublicationFailure.InvalidHead;
                        return false;
                    }
                    bool continuationRefused = false;
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery, null,
                            expectedJournalPresent: false, continuationGuard,
                            ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }
                if (present && (head == null || head.CampaignId != campaignId))
                {
                    head = null;
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }

                if (!TryReadJournal(files, journalPath, out var journal,
                        out byte[] expectedJournalBytes))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }
                if (journal.Candidate.CampaignId != campaignId)
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }

                string committedPath = CommittedPath(rootPath, journal.Candidate);
                if (files.DirectoryExists(committedPath))
                {
                    // A directory at the candidate name is contradictory evidence,
                    // not an absent/partial container that recovery may roll back.
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }
                CheckpointManifest promotedManifest = null;
                bool promoted = files.FileExists(committedPath) &&
                    TryVerifyCommitted(files, committedPath, journal.StageId, journal.Candidate,
                        out promotedManifest);
                if (promoted && !MatchesJournalTransition(journal, promotedManifest))
                {
                    // A valid container does not prove this journal's transition.
                    // Preserve contradictory evidence instead of authorizing a
                    // different parent or mistaking a fork for genesis/continuation.
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }
                CheckpointManifest journalParentManifest = null;
                if (promoted && (!TryReadVerifiedJournalParent(rootPath, files,
                            journal.ExpectedParent, out journalParentManifest) ||
                        !CheckpointManifestSelection.TryValidateHistoryTransition(
                            promotedManifest, journalParentManifest, journal.ExpectedParent,
                            out _)))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }

                if (head != null && head.Equals(journal.Candidate))
                {
                    if (!promoted)
                    {
                        // The head names bytes that are not stored. Rolling the head
                        // back would erase a commit peers may already have seen.
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    bool continuationRefused = false;
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryReaffirmVerifiedCommittedUnderLease(files, committedPath, journal.StageId,
                            journal.Candidate))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    bool headReaffirmed = continuationGuard == null
                        ? TryReaffirmHead(files, headPath, journal.Candidate)
                        : TryReaffirmHead(files, headPath, journal.Candidate,
                            () => TryContinueSelectedRecovery(files,
                                expectedHeadDuringRecovery, expectedJournalBytes,
                                expectedJournalPresent: true, continuationGuard,
                                ref continuationRefused));
                    if (!headReaffirmed)
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = continuationRefused
                            ? CheckpointPublicationFailure.SelectionRejected
                            : CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistHistoryTransitionUnderLease(rootPath, files, promotedManifest,
                            journalParentManifest, journal.ExpectedParent, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!CheckpointTransitionWitnessStore.TryPersistVerifiedUnderLease(
                            rootPath, promotedManifest, journalParentManifest, files, out _, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistRevisionIndexUnderLease(rootPath, files, journal.Candidate,
                            out _, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistLocalCommitAnchorForManagedCommit(rootPath,
                            promotedManifest, journal.Candidate, files))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryDeleteRecoveryJournal(files, journalPath,
                            expectedHeadDuringRecovery, expectedJournalBytes,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = continuationRefused
                            ? CheckpointPublicationFailure.SelectionRejected
                            : CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery, null,
                            expectedJournalPresent: false, continuationGuard,
                            ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    outcome = CheckpointRecoveryOutcome.HeadAlreadyAdvanced;
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }

                CampaignRevisionReference targetParent = journal.IsFork
                    ? null
                    : journal.ExpectedParent;
                bool atParent = targetParent == null
                    ? head == null
                    : head != null && head.Equals(targetParent);
                if (!atParent)
                {
                    // Another revision committed while this attempt was in flight.
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }

                if (promoted)
                {
                    bool continuationRefused = false;
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryReaffirmVerifiedCommittedUnderLease(files, committedPath, journal.StageId,
                            journal.Candidate))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    bool sourceStillValid = !journal.IsFork || (journal.IsHistoricalFork
                        ? TryValidateHistoricalForkSource(rootPath, journal.ExpectedParent,
                            journal.ObservedSourceHead, files, out _, out _)
                        : TryValidateForkSource(rootPath, journal.ExpectedParent, files,
                            out _, out _));
                    if (!sourceStillValid)
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistHistoryTransitionUnderLease(rootPath, files, promotedManifest,
                            journalParentManifest, journal.ExpectedParent, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!CheckpointTransitionWitnessStore.TryPersistVerifiedUnderLease(
                            rootPath, promotedManifest, journalParentManifest, files, out _, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistRevisionIndexUnderLease(rootPath, files, journal.Candidate,
                            out _, out _))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    sourceStillValid = !journal.IsFork || (journal.IsHistoricalFork
                        ? TryValidateHistoricalForkSource(rootPath, journal.ExpectedParent,
                            journal.ObservedSourceHead, files, out _, out _)
                        : TryValidateForkSource(rootPath, journal.ExpectedParent, files,
                            out _, out _));
                    if (!sourceStillValid)
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    bool headAdvanced = continuationGuard == null
                        ? TryAdvanceHead(files, headPath, targetParent, journal.Candidate)
                        : TryAdvanceHead(files, headPath, targetParent, journal.Candidate,
                            () => TryContinueSelectedRecovery(files,
                                expectedHeadDuringRecovery, expectedJournalBytes,
                                expectedJournalPresent: true, continuationGuard,
                                ref continuationRefused));
                    if (!headAdvanced)
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = continuationRefused
                            ? CheckpointPublicationFailure.SelectionRejected
                            : CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    expectedHeadDuringRecovery = journal.Candidate;
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryPersistLocalCommitAnchorForManagedCommit(rootPath,
                            promotedManifest, journal.Candidate, files))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                            expectedJournalBytes, expectedJournalPresent: true,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    if (!TryDeleteRecoveryJournal(files, journalPath,
                            expectedHeadDuringRecovery, expectedJournalBytes,
                            continuationGuard, ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = continuationRefused
                            ? CheckpointPublicationFailure.SelectionRejected
                            : CheckpointPublicationFailure.AmbiguousRecovery;
                        return false;
                    }
                    if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery, null,
                            expectedJournalPresent: false, continuationGuard,
                            ref continuationRefused))
                    {
                        outcome = CheckpointRecoveryOutcome.Ambiguous;
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }
                    head = journal.Candidate;
                    outcome = CheckpointRecoveryOutcome.PromotionCompleted;
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }

                // The promotion never completed. Whatever sits in the candidate's slot
                // is not the candidate's verified bytes, so it is set aside rather than
                // published. If it cannot be set aside the journal is preserved.
                bool rollbackContinuationRefused = false;
                if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                        expectedJournalBytes, expectedJournalPresent: true,
                        continuationGuard, ref rollbackContinuationRefused))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.SelectionRejected;
                    return false;
                }
                if (files.FileExists(committedPath) &&
                    !TrySetAside(files, rootPath, committedPath, ".partial"))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }
                if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery,
                        expectedJournalBytes, expectedJournalPresent: true,
                        continuationGuard, ref rollbackContinuationRefused))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.SelectionRejected;
                    return false;
                }
                if (!TryDeleteRecoveryJournal(files, journalPath,
                        expectedHeadDuringRecovery, expectedJournalBytes,
                        continuationGuard, ref rollbackContinuationRefused))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = rollbackContinuationRefused
                        ? CheckpointPublicationFailure.SelectionRejected
                        : CheckpointPublicationFailure.AmbiguousRecovery;
                    return false;
                }
                if (!TryContinueSelectedRecovery(files, expectedHeadDuringRecovery, null,
                        expectedJournalPresent: false, continuationGuard,
                        ref rollbackContinuationRefused))
                {
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.SelectionRejected;
                    return false;
                }
                outcome = CheckpointRecoveryOutcome.RolledBack;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                outcome = CheckpointRecoveryOutcome.Ambiguous;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            finally
            {
                if (lease != null) lease.Dispose();
            }
            }
        }

        /// <summary>
        /// Moves one unreferenced root-level file into the bounded quarantine directory.
        /// A file the head or an in-flight journal references (including the stage an
        /// in-flight attempt still needs) is refused: quarantine is for abandoned
        /// attempts only. Only a plain file name is accepted, never a path.
        /// </summary>
        public static bool TryQuarantine(string root, Guid campaignId, string fileName,
            out string quarantinedName, out CheckpointPublicationFailure failure)
            => TryQuarantine(root, campaignId, fileName, Files, out quarantinedName, out failure);

        internal static bool TryQuarantine(string root, Guid campaignId, string fileName,
            ICheckpointPublicationFiles files, out string quarantinedName,
            out CheckpointPublicationFailure failure)
        {
            quarantinedName = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (CheckpointPublicationDurability.IsReservedDirectoryMarkerFileName(fileName) ||
                CheckpointPublicationReservationStore.IsReservedQuarantineFileName(fileName))
            {
                failure = CheckpointPublicationFailure.PathRejected;
                return false;
            }
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (campaignId == Guid.Empty)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (string.IsNullOrEmpty(fileName) ||
                fileName.IndexOf('/') >= 0 || fileName.IndexOf('\\') >= 0 ||
                !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
                fileName == "." || fileName == ".." ||
                string.Equals(fileName, CheckpointPublicationLease.LockFileName,
                    StringComparison.OrdinalIgnoreCase))
            {
                failure = CheckpointPublicationFailure.PathRejected;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out failure)) return false;
            using (lease)
            try
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                string source = Path.Combine(rootPath, fileName);
                if (!files.FileExists(source))
                {
                    failure = CheckpointPublicationFailure.NotQuarantined;
                    return false;
                }
                if (IsReferenced(rootPath, campaignId, source, files))
                {
                    failure = CheckpointPublicationFailure.PathRejected;
                    return false;
                }

                string directory = OrphansDirectoryPath(rootPath);
                CreateDirectory(files, directory);
                if (files.ListFiles(directory).Length >= MaxOrphanEntries)
                {
                    failure = CheckpointPublicationFailure.OrphanLimitReached;
                    return false;
                }
                string destination = Path.Combine(directory, fileName);
                if (files.FileExists(destination))
                {
                    // Never overwrite quarantined evidence with newer evidence.
                    failure = CheckpointPublicationFailure.NotQuarantined;
                    return false;
                }
                files.Move(source, destination);
                quarantinedName = fileName;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Removes the lowest-ordering quarantined names beyond <paramref name="maxEntries"/>.
        /// Ordering is by name, never by enumeration order, so the same set always yields
        /// the same survivors. Only the quarantine directory is listed or deleted.
        /// </summary>
        public static bool TryCleanupOrphans(string root, int maxEntries, out int removed,
            out CheckpointPublicationFailure failure)
            => TryCleanupOrphans(root, maxEntries, Files, out removed, out failure);

        internal static bool TryCleanupOrphans(string root, int maxEntries,
            ICheckpointPublicationFiles files, out int removed,
            out CheckpointPublicationFailure failure)
        {
            removed = 0;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (!TryResolveRoot(root, out string rootPath, out failure)) return false;
            if (maxEntries < 0 || maxEntries > MaxOrphanEntries)
            {
                failure = CheckpointPublicationFailure.OrphanLimitReached;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out failure)) return false;
            using (lease)
            try
            {
                if (!TryValidateManagedDirectories(rootPath))
                {
                    failure = CheckpointPublicationFailure.InvalidRoot;
                    return false;
                }
                string directory = OrphansDirectoryPath(rootPath);
                if (!files.DirectoryExists(directory))
                {
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }
                string[] names = files.ListFiles(directory);
                Array.Sort(names, StringComparer.Ordinal);
                int excess = names.Length - maxEntries;
                for (int i = 0; i < excess; i++)
                {
                    files.Delete(Path.Combine(directory, names[i]));
                    removed++;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        internal static string HeadPath(string rootPath, Guid campaignId)
            => Path.Combine(rootPath, HeadsDirectory, campaignId.ToString("N") + ".head");

        internal static string HeadsPath(string rootPath)
            => Path.Combine(rootPath, HeadsDirectory);

        internal static string JournalPath(string rootPath, Guid campaignId)
            => Path.Combine(rootPath, HeadsDirectory, campaignId.ToString("N") + ".journal");

        internal static string CommittedPath(string rootPath, CampaignRevisionReference reference)
            => Path.Combine(rootPath, CommittedDirectory,
                reference.CampaignId.ToString("N") + "_" +
                reference.Revision.ToString() + "_" +
                reference.ManifestHashText + ".gkcp");

        internal static string CommittedDirectoryPath(string rootPath)
            => Path.Combine(rootPath, CommittedDirectory);

        private static string OrphansDirectoryPath(string rootPath)
            => Path.Combine(rootPath, OrphansDirectory);

        /// <summary>
        /// Copies the staged container into its committed slot and reverifies the stored
        /// bytes. An identical container already in that slot is reused; anything else
        /// under the same name is unreferenced evidence and is set aside, never
        /// overwritten. If promotion may have changed the canonical name before an
        /// operation reports failure, its bytes remain as uncertain evidence and the
        /// journal stays in place for recovery; they are never accepted without a full
        /// re-verification and durability reaffirmation.
        /// </summary>
        private static bool TryPromote(ICheckpointPublicationFiles files,
            CheckpointStagedCandidate candidate, string rootPath, string committedPath,
            out CheckpointPublicationFailure failure)
        {
            if (files.FileExists(committedPath))
            {
                if (TryVerifyCommitted(files, committedPath, candidate.StageId, candidate.Reference))
                {
                    if (!TryReaffirmVerifiedCommittedUnderLease(files, committedPath, candidate.StageId,
                            candidate.Reference))
                    {
                        failure = CheckpointPublicationFailure.StorageFailure;
                        return false;
                    }
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }
                if (!TrySetAside(files, rootPath, committedPath, ".rejected"))
                {
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
            }

            CreateDirectory(files, Path.GetDirectoryName(committedPath));
            string temporary = UniqueSiblingPath(committedPath, ".tmp-");
            bool created = false;
            try
            {
                using (Stream destination = files.CreateNew(temporary))
                {
                    created = true;
                    using (Stream source = candidate.OpenContainerRead())
                    {
                        var buffer = new byte[BufferBytes];
                        int read;
                        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (read > buffer.Length) throw new IOException("Invalid container read.");
                            destination.Write(buffer, 0, read);
                        }
                        if (read < 0) throw new IOException("Invalid container read.");
                        files.FlushToDisk(destination);
                    }
                }
            }
            catch (Exception)
            {
                if (created) TryDeleteQuiet(files, temporary);
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }

            if (!TryVerifyCommitted(files, temporary, candidate.StageId, candidate.Reference))
            {
                TryDeleteQuiet(files, temporary);
                failure = CheckpointPublicationFailure.ContentMismatch;
                return false;
            }
            try
            {
                // No-replace is atomic. If the rename or its directory sync reports
                // an error after the name changed, preserve the canonical bytes and
                // journal; recovery determines the exact outcome.
                files.Move(temporary, committedPath);
            }
            catch (Exception)
            {
                TryDeleteQuiet(files, temporary);
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            if (!TryVerifyCommitted(files, committedPath, candidate.StageId, candidate.Reference))
            {
                failure = CheckpointPublicationFailure.ContentMismatch;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        internal static bool TryReaffirmVerifiedCommittedUnderLease(ICheckpointPublicationFiles files,
            string committedPath, Guid containerId, CampaignRevisionReference reference)
        {
            if (!TryVerifyCommitted(files, committedPath, containerId, reference)) return false;
            string temporary = UniqueSiblingPath(committedPath, ".reaffirm-");
            bool created = false;
            try
            {
                long maximumLength = CheckpointStagingStore.HeaderBytes +
                    CheckpointManifestCodec.MaxPayloadBytes +
                    (long)CheckpointManifest.MaxTotalContentBytes;
                using (Stream source = files.OpenRead(committedPath))
                using (Stream destination = files.CreateNew(temporary))
                {
                    created = true;
                    var buffer = new byte[BufferBytes];
                    long copied = 0;
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (read > buffer.Length || copied > maximumLength - read) return false;
                        destination.Write(buffer, 0, read);
                        copied += read;
                    }
                    if (read < 0 || copied < CheckpointStagingStore.HeaderBytes)
                        return false;
                    files.FlushToDisk(destination);
                }
                if (!TryVerifyCommitted(files, temporary, containerId, reference)) return false;
                // Replace keeps the canonical name continuously available. Windows
                // may refuse while a read-only snapshot holds the old file open; in
                // that case callers preserve the journal and fail closed.
                files.Replace(temporary, committedPath);
                return TryVerifyCommitted(files, committedPath, containerId, reference);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (created) TryDeleteQuiet(files, temporary);
            }
        }

        /// <summary>
        /// Reverifies a stored container by parsing it as a complete checkpoint: exact
        /// framing, manifest decode, exact expected reference, exact total length and
        /// every component hash. A partial or tampered artifact never passes.
        /// </summary>
        private static bool TryVerifyCommitted(ICheckpointPublicationFiles files,
            string committedPath, Guid containerId, CampaignRevisionReference reference)
            => TryVerifyCommitted(files, committedPath, containerId, reference, out _);

        /// <summary>
        /// Opens exact, verified read-only custody of one stored committed container
        /// under an already-held root lease. The caller owns the returned candidate
        /// and must dispose it. A wrong name, missing file, tampered byte, link or
        /// directory never yields custody.
        /// </summary>
        internal static bool TryOpenVerifiedCommittedContainer(string rootPath,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            out CheckpointStagedCandidate verified)
        {
            verified = null;
            if (files == null || reference == null || string.IsNullOrEmpty(rootPath)) return false;
            try
            {
                if (!TryValidateManagedDirectories(rootPath)) return false;
                string path = CommittedPath(rootPath, reference);
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                return CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                    new PublicationStagingFiles(files), reference, out verified, out _) &&
                    verified != null;
            }
            catch (Exception)
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception) { }
                }
                verified = null;
                return false;
            }
        }

        private static bool TryVerifyCommitted(ICheckpointPublicationFiles files,
            string committedPath, Guid containerId, CampaignRevisionReference reference,
            out CheckpointManifest manifest)
        {
            manifest = null;
            CheckpointStagedCandidate verified = null;
            try
            {
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(committedPath,
                    containerId, new PublicationStagingFiles(files), reference, out verified,
                    out _) || verified == null) return false;
                manifest = verified.Manifest;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception)
                    {
                        // A failed close does not make unverified bytes committed.
                    }
                }
            }
        }

        /// <summary>
        /// A fork's source must still be the exact committed object selected by the
        /// caller. The root lease excludes other store mutations while both its head
        /// and complete committed container are checked.
        /// </summary>
        private static bool TryValidateForkSource(string rootPath,
            CampaignRevisionReference expectedSource, ICheckpointPublicationFiles files,
            out CampaignRevisionReference sourceHead,
            out CheckpointPublicationFailure failure)
        {
            sourceHead = null;
            failure = CheckpointPublicationFailure.InvalidParent;
            if (expectedSource == null) return false;

            string sourceHeadPath = HeadPath(rootPath, expectedSource.CampaignId);
            string sourceJournalPath = JournalPath(rootPath, expectedSource.CampaignId);
            if (files.FileExists(sourceJournalPath) || files.DirectoryExists(sourceJournalPath))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                return false;
            }
            if (files.DirectoryExists(sourceHeadPath))
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }

            bool present;
            sourceHead = ReadHead(sourceHeadPath, files, out present);
            if (!present)
            {
                failure = CheckpointPublicationFailure.HeadMissing;
                return false;
            }
            if (sourceHead == null || sourceHead.CampaignId != expectedSource.CampaignId)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (!sourceHead.Equals(expectedSource))
            {
                failure = CheckpointPublicationFailure.HeadMismatch;
                return false;
            }

            string sourceCommittedPath = CommittedPath(rootPath, expectedSource);
            if (!files.FileExists(sourceCommittedPath) ||
                !TryVerifyCommittedReference(files, sourceCommittedPath, expectedSource, out _))
            {
                failure = CheckpointPublicationFailure.ContentMismatch;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool TryReadVerifiedJournalParent(string rootPath,
            ICheckpointPublicationFiles files, CampaignRevisionReference expectedParent,
            out CheckpointManifest parentManifest)
        {
            parentManifest = null;
            if (expectedParent == null) return true;
            string parentPath = CommittedPath(rootPath, expectedParent);
            if (files.DirectoryExists(parentPath) || !files.FileExists(parentPath)) return false;
            return TryVerifyCommitted(files, parentPath, Guid.Empty, expectedParent,
                out parentManifest) && parentManifest != null;
        }

        /// <summary>
        /// Makes the manifest's exact history transition durable before its head
        /// advances. The caller already holds the root publication lease. Existing
        /// parent peaks seed the local proof store; newly formed append nodes and
        /// candidate peaks are then durably installed idempotently.
        /// </summary>
        private static bool TryPersistHistoryTransitionUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CheckpointManifest candidate, CheckpointManifest parent,
            CampaignRevisionReference expectedParent,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.StorageFailure;
            try
            {
                if (!CheckpointManifestSelection.TryValidateHistoryTransition(candidate,
                        parent, expectedParent, out _)) return false;
                if (!candidate.HasHistory)
                {
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }
                if (!TryOpenHistoryStoreUnderLease(rootPath, files,
                        out CheckpointHistoryStore historyStore)) return false;

                if (!CheckpointManifestCodec.TryGetReference(candidate,
                        out CampaignRevisionReference candidateReference, out _)) return false;
                CampaignRevisionReference exactSegmentStart = null;
                CheckpointManifest startManifest = null;
                if (candidate.IsPlainHistory &&
                    candidate.HistoryStartRevision == candidate.Lineage.Revision)
                {
                    exactSegmentStart = candidateReference;
                    startManifest = candidate;
                }
                else if (parent != null &&
                    parent.IsPlainHistory && parent.Lineage != null &&
                    parent.HistoryStartRevision == parent.Lineage.Revision &&
                    parent.HistoryStartRevision == candidate.HistoryStartRevision &&
                    candidate.Lineage.Kind == CampaignLineageKind.Continue &&
                    expectedParent != null &&
                    CheckpointManifestCodec.TryGetReference(parent,
                        out CampaignRevisionReference parentReference, out _) &&
                    parentReference.Equals(expectedParent))
                {
                    exactSegmentStart = parentReference;
                    startManifest = parent;
                }

                if (exactSegmentStart != null)
                {
                    string startPath = CommittedPath(rootPath, exactSegmentStart);
                    if (files == null || files.DirectoryExists(startPath) ||
                        !files.FileExists(startPath) ||
                        !TryVerifyCommitted(files, startPath, Guid.Empty, exactSegmentStart,
                            out CheckpointManifest verifiedStart) ||
                        verifiedStart == null ||
                        !verifiedStart.IsPlainHistory ||
                        verifiedStart.HistoryStartRevision != exactSegmentStart.Revision ||
                        !CheckpointManifestCodec.TryGetReference(startManifest,
                            out CampaignRevisionReference suppliedStart, out _) ||
                        !suppliedStart.Equals(exactSegmentStart) ||
                        !CheckpointManifestCodec.TryGetReference(verifiedStart,
                            out CampaignRevisionReference verifiedStartReference, out _) ||
                        !verifiedStartReference.Equals(exactSegmentStart) ||
                        !historyStore.TryPersistSegmentStartReferenceUnderLease(
                            exactSegmentStart.CampaignId, exactSegmentStart.Revision,
                            exactSegmentStart, out _)) return false;
                }

                if (parent != null && parent.HasHistory &&
                    candidate.Lineage != null &&
                    candidate.Lineage.Kind == CampaignLineageKind.Continue)
                {
                    if (expectedParent == null ||
                        !historyStore.TryPersistFrontierPeaksUnderLease(parent, out _) ||
                        !CheckpointManifestCodec.TryGetReference(parent,
                            out CampaignRevisionReference actualParent, out _) ||
                        !actualParent.Equals(expectedParent) || parent.HistoryFrontier == null ||
                        !parent.HistoryFrontier.TryAppend(actualParent,
                            out CheckpointHistoryFrontier appended,
                            out CheckpointHistoryNodeRecord[] createdNodes, out _) ||
                        candidate.HistoryFrontier == null ||
                        !candidate.HistoryFrontier.Equals(appended) ||
                        !historyStore.TryPersistAppendedNodesUnderLease(
                            parent.Lineage.CampaignId, parent.HistoryStartRevision,
                            createdNodes, out _))
                        return false;
                }

                if (!historyStore.TryPersistFrontierPeaksUnderLease(candidate, out _))
                    return false;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryOpenHistoryStoreUnderLease(string rootPath,
            ICheckpointPublicationFiles files, out CheckpointHistoryStore historyStore)
        {
            historyStore = null;
            if (files is ICheckpointHistoryStoreFileOperationsProvider provider &&
                provider.HistoryStoreFileOperations != null)
                return CheckpointHistoryStore.TryOpenForTesting(rootPath,
                    provider.HistoryStoreFileOperations, out historyStore, out _);
            return CheckpointHistoryStore.TryOpen(rootPath, out historyStore, out _);
        }

        /// <summary>
        /// Reopens the exact canonical container, verifies every component, and
        /// persists/reopens its immutable revision index while the caller still
        /// holds the root lease. Index bytes are never derived from a prospective
        /// manifest or from a filename.
        /// </summary>
        private static bool TryPersistRevisionIndexUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CampaignRevisionReference reference,
            out CheckpointRevisionIndex index, out CheckpointPublicationFailure failure)
        {
            index = null;
            failure = CheckpointPublicationFailure.ContentMismatch;
            if (reference == null) return false;
            string path = CommittedPath(rootPath, reference);
            if (files.DirectoryExists(path) || !files.FileExists(path)) return false;

            CheckpointStagedCandidate verified = null;
            bool success = false;
            try
            {
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                        new PublicationStagingFiles(files), reference, out verified, out _) ||
                    verified == null)
                    return false;
                if (!CheckpointRevisionIndexStore.TryPersistVerifiedUnderLease(rootPath,
                        verified, files, out index, out CheckpointRevisionIndexFailure indexFailure))
                {
                    index = null;
                    failure = indexFailure == CheckpointRevisionIndexFailure.PathRejected
                        ? CheckpointPublicationFailure.PathRejected
                        : indexFailure == CheckpointRevisionIndexFailure.ConflictingIndex
                            ? CheckpointPublicationFailure.ContentMismatch
                            : CheckpointPublicationFailure.StorageFailure;
                    return false;
                }
                success = true;
                failure = CheckpointPublicationFailure.None;
            }
            catch (Exception)
            {
                index = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                success = false;
            }
            finally
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception)
                    {
                        index = null;
                        failure = CheckpointPublicationFailure.StorageFailure;
                        success = false;
                    }
                }
                if (!success) index = null;
            }
            return success;
        }

        private static bool TryBuildLegacyReturnChainUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CheckpointManifest currentManifest,
            CampaignRevisionReference currentReference,
            CampaignRevisionReference selectedReference, out CampaignHeadChain chain,
            out CheckpointPublicationFailure failure)
        {
            chain = null;
            failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
            if (currentManifest == null || currentReference == null || selectedReference == null ||
                selectedReference.CampaignId != currentReference.CampaignId ||
                selectedReference.Revision > currentReference.Revision) return false;
            ulong distance = currentReference.Revision - selectedReference.Revision;
            if (distance >= (ulong)CampaignHeadChain.MaximumLinks)
            {
                failure = CheckpointPublicationFailure.HistoricalAncestryLimitExceeded;
                return false;
            }

            var reverse = new List<CampaignHeadLink>((int)distance + 1);
            CampaignRevisionReference cursor = currentReference;
            CheckpointManifest manifest = currentManifest;
            for (int index = 0; index <= (int)distance; index++)
            {
                if (manifest == null || manifest.Lineage == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference actual, out _) ||
                    !cursor.Equals(actual) || manifest.Lineage.CampaignId != cursor.CampaignId ||
                    manifest.Lineage.Revision != cursor.Revision ||
                    !TryMakeHeadReference(cursor, out CampaignHeadReference headReference))
                    return false;

                CampaignHeadReference parentReference = null;
                if (manifest.Lineage.Parent != null &&
                    !TryMakeHeadReference(manifest.Lineage.Parent, out parentReference))
                    return false;
                if (!CampaignHeadLink.TryCreate(headReference, manifest.Lineage.Kind,
                        parentReference, out CampaignHeadLink link, out _)) return false;
                reverse.Add(link);
                if (cursor.Revision == selectedReference.Revision) break;

                CampaignRevisionReference previous = manifest.Lineage.Parent;
                if (manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                    previous == null || previous.CampaignId != cursor.CampaignId ||
                    cursor.Revision == 0 || previous.Revision != cursor.Revision - 1)
                    return false;
                string path = CommittedPath(rootPath, previous);
                if (files.DirectoryExists(path) || !files.FileExists(path) ||
                    !TryVerifyCommitted(files, path, Guid.Empty, previous,
                        out CheckpointManifest previousManifest)) return false;
                cursor = previous;
                manifest = previousManifest;
            }

            reverse.Reverse();
            if (!CampaignHeadChain.TryCreate(reverse, out chain, out _))
            {
                chain = null;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool TryBuildLegacyBridgeAncestryUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CheckpointManifest currentManifest,
            CampaignRevisionReference currentReference,
            CampaignRevisionReference selectedReference, bool verifyEveryPrefixContainer,
            out VerifiedCheckpointAncestry ancestry,
            out CheckpointManifest selectedManifest,
            out CheckpointPublicationFailure failure)
        {
            ancestry = null;
            selectedManifest = null;
            failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
            if (files == null || currentManifest == null ||
                !currentManifest.IsPlainHistory ||
                currentManifest.Lineage == null || currentReference == null ||
                selectedReference == null ||
                selectedReference.CampaignId != currentReference.CampaignId ||
                selectedReference.Revision >= currentManifest.HistoryStartRevision ||
                !CheckpointManifestCodec.TryGetReference(currentManifest,
                    out CampaignRevisionReference actualCurrentReference, out _) ||
                !actualCurrentReference.Equals(currentReference)) return false;

            ulong startRevision = currentManifest.HistoryStartRevision;
            ulong prefixRecordCount = startRevision - selectedReference.Revision + 1;
            if (prefixRecordCount > (ulong)CampaignHeadChain.MaximumLinks)
            {
                failure = CheckpointPublicationFailure.HistoricalAncestryLimitExceeded;
                return false;
            }
            if (!CheckpointHistoryStore.TryOpen(rootPath,
                    out CheckpointHistoryStore historyStore, out _) ||
                !historyStore.TryReadSegmentStartReference(currentReference.CampaignId,
                    startRevision, out CampaignRevisionReference segmentStartReference) ||
                segmentStartReference == null ||
                segmentStartReference.CampaignId != currentReference.CampaignId ||
                segmentStartReference.Revision != startRevision)
                return false;

            string startPath = CommittedPath(rootPath, segmentStartReference);
            if (files.DirectoryExists(startPath) || !files.FileExists(startPath)) return false;
            if (!TryVerifyCommitted(files, startPath, Guid.Empty, segmentStartReference,
                    out CheckpointManifest manifest) || manifest == null ||
                !manifest.IsPlainHistory || manifest.Lineage == null ||
                manifest.HistoryStartRevision != startRevision ||
                manifest.Lineage.Revision != startRevision ||
                manifest.Lineage.CampaignId != currentReference.CampaignId ||
                !CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference verifiedStartReference, out _) ||
                !verifiedStartReference.Equals(segmentStartReference))
            {
                failure = CheckpointPublicationFailure.ContentMismatch;
                return false;
            }

            var reverse = new List<CheckpointManifest>((int)prefixRecordCount);
            CampaignRevisionReference cursor = segmentStartReference;
            var stagingFiles = new PublicationStagingFiles(files);
            for (int index = 0; index < (int)prefixRecordCount; index++)
            {
                if (manifest == null || manifest.Lineage == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference actual, out _) ||
                    !cursor.Equals(actual) || manifest.Lineage.CampaignId != cursor.CampaignId ||
                    manifest.Lineage.Revision != cursor.Revision)
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }

                if (cursor.Equals(selectedReference))
                {
                    if (!verifyEveryPrefixContainer &&
                        !TryVerifyHistoricalSelectedSource(files,
                            CommittedPath(rootPath, selectedReference), selectedReference,
                            out manifest))
                    {
                        failure = CheckpointPublicationFailure.ContentMismatch;
                        return false;
                    }
                    if (!CheckpointManifestCodec.TryGetReference(manifest,
                            out CampaignRevisionReference selectedManifestReference, out _) ||
                        !selectedManifestReference.Equals(selectedReference))
                    {
                        failure = CheckpointPublicationFailure.ContentMismatch;
                        return false;
                    }
                    selectedManifest = manifest;
                    reverse.Add(manifest);
                    break;
                }

                CampaignRevisionReference previous = manifest.Lineage.Parent;
                if (manifest.Lineage.Kind != CampaignLineageKind.Continue || previous == null ||
                    previous.CampaignId != cursor.CampaignId || cursor.Revision == 0 ||
                    previous.Revision != cursor.Revision - 1)
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }
                reverse.Add(manifest);
                string previousPath = CommittedPath(rootPath, previous);
                if (files.DirectoryExists(previousPath) || !files.FileExists(previousPath))
                    return false;
                bool previousOpened = verifyEveryPrefixContainer
                    ? TryVerifyCommitted(files, previousPath, Guid.Empty, previous,
                        out CheckpointManifest previousManifest)
                    : CheckpointStagingStore.TryReadVerifiedManifest(previousPath,
                        stagingFiles, previous, out previousManifest, out _);
                if (!previousOpened || previousManifest == null ||
                    !CheckpointManifestCodec.TryGetReference(previousManifest,
                        out CampaignRevisionReference previousManifestReference, out _) ||
                    !previousManifestReference.Equals(previous))
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }
                cursor = previous;
                manifest = previousManifest;
            }

            if (reverse.Count != (int)prefixRecordCount || selectedManifest == null)
                return false;
            reverse.Reverse();
            if (!CheckpointHistory.TryCreateLegacyBridgeAncestry(currentManifest,
                    reverse, historyStore, out ancestry, out _))
            {
                ancestry = null;
                selectedManifest = null;
                failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                return false;
            }
            if (ancestry == null ||
                !ancestry.SelectedReference.Equals(selectedReference) ||
                !ancestry.CurrentReference.Equals(currentReference) ||
                !ancestry.IncludesLegacyPrefix)
            {
                ancestry = null;
                selectedManifest = null;
                failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool TryMakeRevisionReference(CampaignHeadReference head,
            out CampaignRevisionReference reference)
        {
            reference = null;
            return head != null && CampaignRevisionReference.TryCreate(head.CampaignId,
                head.Revision, head.GetDigest(), out reference, out _);
        }

        private static bool TryMakeHeadReference(CampaignRevisionReference reference,
            out CampaignHeadReference head)
        {
            head = null;
            return reference != null && CampaignHeadReference.TryCreate(reference.CampaignId,
                reference.Revision, reference.GetManifestHash(), out head, out _);
        }

        private static bool TryValidateHistoricalForkSource(string rootPath,
            CampaignRevisionReference selectedSource,
            CampaignRevisionReference observedSourceHead,
            ICheckpointPublicationFiles files,
            out CampaignRevisionReference verifiedSelectedSource,
            out CheckpointPublicationFailure failure)
        {
            verifiedSelectedSource = null;
            failure = CheckpointPublicationFailure.InvalidParent;
            if (selectedSource == null || observedSourceHead == null ||
                selectedSource.CampaignId != observedSourceHead.CampaignId ||
                selectedSource.Revision >= observedSourceHead.Revision) return false;

            string sourceHeadPath = HeadPath(rootPath, observedSourceHead.CampaignId);
            string sourceJournalPath = JournalPath(rootPath, observedSourceHead.CampaignId);
            if (files.FileExists(sourceJournalPath) || files.DirectoryExists(sourceJournalPath))
            {
                failure = CheckpointPublicationFailure.JournalInFlight;
                return false;
            }
            if (files.DirectoryExists(sourceHeadPath))
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }

            CampaignRevisionReference sourceHead = ReadHead(sourceHeadPath, files,
                out bool present);
            if (!present)
            {
                failure = CheckpointPublicationFailure.HeadMissing;
                return false;
            }
            if (sourceHead == null || sourceHead.CampaignId != observedSourceHead.CampaignId)
            {
                failure = CheckpointPublicationFailure.InvalidHead;
                return false;
            }
            if (!sourceHead.Equals(observedSourceHead))
            {
                failure = CheckpointPublicationFailure.HeadMismatch;
                return false;
            }

            // A synthetic or damaged head with no committed bytes cannot provide a
            // v2 segment declaration. Preserve the legacy ordinal bound without
            // opening an absent container, while allowing an authentic far-ahead
            // v2 head to select its bounded Merkle witness below.
            ulong distance = observedSourceHead.Revision - selectedSource.Revision;
            string observedCommittedPath = CommittedPath(rootPath, observedSourceHead);
            if (distance >= (ulong)MaxHistoricalAncestryManifests &&
                !files.FileExists(observedCommittedPath) &&
                !files.DirectoryExists(observedCommittedPath))
            {
                failure = CheckpointPublicationFailure.HistoricalAncestryLimitExceeded;
                return false;
            }
            if (files.DirectoryExists(observedCommittedPath) ||
                !files.FileExists(observedCommittedPath) ||
                !CheckpointStagingStore.TryReadVerifiedManifest(observedCommittedPath,
                    new PublicationStagingFiles(files), observedSourceHead,
                    out CheckpointManifest observedManifest, out _) ||
                !CheckpointManifestCodec.TryGetReference(observedManifest,
                    out CampaignRevisionReference observedManifestReference, out _) ||
                !observedSourceHead.Equals(observedManifestReference))
            {
                failure = CheckpointPublicationFailure.ContentMismatch;
                return false;
            }

            if (observedManifest.HasHistory &&
                selectedSource.Revision >= observedManifest.HistoryStartRevision)
            {
                if (!CheckpointHistoryStore.TryOpen(rootPath,
                        out CheckpointHistoryStore historyStore, out _) ||
                    !CheckpointHistory.TryCreateMembershipProof(observedManifest,
                        selectedSource, historyStore, out CheckpointHistoryMembershipProof proof,
                        out _) ||
                    !CheckpointHistory.TryVerifyMembership(observedManifest, proof,
                        out VerifiedCheckpointAncestry ancestry, out _) ||
                    ancestry == null ||
                    !ancestry.SelectedReference.Equals(selectedSource) ||
                    !ancestry.CurrentReference.Equals(observedSourceHead))
                {
                    // A v2 manifest promises bounded membership evidence. Missing or
                    // corrupt proof custody inside its segment is a hard refusal; do
                    // not conceal it by falling back to the legacy manifest walk.
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }

                string selectedCommittedPath = CommittedPath(rootPath, selectedSource);
                if (files.DirectoryExists(selectedCommittedPath) ||
                    !files.FileExists(selectedCommittedPath) ||
                    !TryVerifyHistoricalSelectedSource(files, selectedCommittedPath,
                        selectedSource, out CheckpointManifest selectedManifest) ||
                    !CheckpointManifestCodec.TryGetReference(selectedManifest,
                        out verifiedSelectedSource, out _) ||
                    !selectedSource.Equals(verifiedSelectedSource))
                {
                    verifiedSelectedSource = null;
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }

            if (observedManifest.HasHistory &&
                selectedSource.Revision < observedManifest.HistoryStartRevision &&
                distance >= (ulong)MaxHistoricalAncestryManifests)
            {
                if (!TryBuildLegacyBridgeAncestryUnderLease(rootPath, files,
                        observedManifest, observedSourceHead, selectedSource,
                        verifyEveryPrefixContainer: false,
                        out _, out CheckpointManifest bridgeSelectedManifest,
                        out failure)) return false;
                if (bridgeSelectedManifest == null ||
                    !CheckpointManifestCodec.TryGetReference(bridgeSelectedManifest,
                        out verifiedSelectedSource, out _) ||
                    !selectedSource.Equals(verifiedSelectedSource))
                {
                    verifiedSelectedSource = null;
                    failure = CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }

            // The ordinary legacy walk remains available for short histories. A
            // longer pre-segment selection is handled only when the exact
            // segment-start locator and its current-frontier membership both prove
            // the composed path.
            if (distance >= (ulong)MaxHistoricalAncestryManifests)
            {
                failure = CheckpointPublicationFailure.HistoricalAncestryLimitExceeded;
                return false;
            }
            int manifestCount = checked((int)distance + 1);

            var stagingFiles = new PublicationStagingFiles(files);
            CampaignRevisionReference current = observedSourceHead;
            for (int index = 0; index < manifestCount; index++)
            {
                string committedPath = CommittedPath(rootPath, current);
                if (files.DirectoryExists(committedPath) || !files.FileExists(committedPath))
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }

                if (current.Equals(selectedSource))
                {
                    if (!TryVerifyHistoricalSelectedSource(files, committedPath,
                            selectedSource, out CheckpointManifest selectedManifest))
                    {
                        failure = CheckpointPublicationFailure.ContentMismatch;
                        return false;
                    }
                    if (!CheckpointManifestCodec.TryGetReference(selectedManifest,
                            out verifiedSelectedSource, out _) ||
                        !selectedSource.Equals(verifiedSelectedSource))
                    {
                        verifiedSelectedSource = null;
                        failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                        return false;
                    }
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }

                if (!CheckpointStagingStore.TryReadVerifiedManifest(committedPath,
                        stagingFiles, current, out CheckpointManifest manifest, out _) ||
                    manifest == null || manifest.Lineage == null)
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }
                CampaignLineage lineage = manifest.Lineage;
                CampaignRevisionReference previous = lineage.Parent;
                if (lineage.Kind != CampaignLineageKind.Continue || previous == null ||
                    lineage.CampaignId != current.CampaignId ||
                    lineage.Revision != current.Revision ||
                    current.Revision == 0 ||
                    previous.CampaignId != current.CampaignId ||
                    previous.Revision != current.Revision - 1)
                {
                    failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
                    return false;
                }
                current = previous;
            }

            failure = CheckpointPublicationFailure.HistoricalAncestryUnproven;
            return false;
        }

        /// <summary>
        /// Verifies that a fork's recorded source reference was an exact committed
        /// source head. If that campaign has since advanced, its current committed
        /// head must prove the older reference through the bounded history witness
        /// or the legacy parent chain, and the exact parent container must remain.
        /// </summary>
        internal static bool TryVerifyHistoricalForkParent(string root,
            CampaignRevisionReference expectedParent, ICheckpointPublicationFiles files)
        {
            if (files == null || expectedParent == null ||
                !TryResolveRoot(root, out string rootPath, out _ ) ||
                !CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
                return TryVerifyHistoricalForkParentUnderLease(rootPath,
                    expectedParent, files);
        }

        /// <summary>The same committed-parent proof for a caller already holding the root lease.</summary>
        internal static bool TryVerifyHistoricalForkParentUnderLease(string rootPath,
            CampaignRevisionReference expectedParent, ICheckpointPublicationFiles files)
        {
            if (files == null || expectedParent == null ||
                !TryValidateManagedDirectories(rootPath)) return false;
            string headPath = HeadPath(rootPath, expectedParent.CampaignId);
            string journalPath = JournalPath(rootPath, expectedParent.CampaignId);
            if (files.FileExists(journalPath) || files.DirectoryExists(journalPath) ||
                files.DirectoryExists(headPath)) return false;

            CampaignRevisionReference sourceHead = ReadHead(headPath, files,
                out bool present);
            if (!present || sourceHead == null ||
                sourceHead.CampaignId != expectedParent.CampaignId) return false;
            if (sourceHead.Equals(expectedParent))
            {
                return TryValidateForkSource(rootPath, expectedParent, files,
                        out CampaignRevisionReference verifiedHead, out _) &&
                    verifiedHead != null && verifiedHead.Equals(expectedParent);
            }
            if (sourceHead.Revision <= expectedParent.Revision) return false;
            return TryValidateHistoricalForkSource(rootPath, expectedParent,
                    sourceHead, files,
                    out CampaignRevisionReference verifiedParent, out _) &&
                verifiedParent != null && verifiedParent.Equals(expectedParent);
        }

        private static bool TryVerifyHistoricalSelectedSource(
            ICheckpointPublicationFiles files, string committedPath,
            CampaignRevisionReference expected, out CheckpointManifest manifest)
        {
            manifest = null;
            CheckpointStagedCandidate verified = null;
            bool success = false;
            try
            {
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(committedPath,
                        Guid.Empty, new PublicationStagingFiles(files), expected,
                        out verified, out _) || verified == null) return false;
                manifest = verified.Manifest;
                success = manifest != null;
            }
            catch (Exception)
            {
                success = false;
            }
            finally
            {
                if (verified != null)
                {
                    try { verified.Dispose(); }
                    catch (Exception)
                    {
                        manifest = null;
                        success = false;
                    }
                }
            }
            return success;
        }

        private static bool MatchesJournalTransition(CheckpointPublicationJournal journal,
            CheckpointManifest manifest)
        {
            if (journal == null || manifest == null || manifest.Lineage == null) return false;
            CampaignLineage lineage = manifest.Lineage;
            CampaignRevisionReference parent = journal.ExpectedParent;
            if (journal.IsFork)
                return parent != null &&
                    journal.Candidate.CampaignId != parent.CampaignId &&
                    journal.Candidate.Revision == 1 &&
                    lineage.Kind == CampaignLineageKind.Fork &&
                    parent.Equals(lineage.Parent);
            if (parent == null)
                return journal.Candidate.Revision == 1 &&
                    lineage.Kind == CampaignLineageKind.NewCampaign && lineage.Parent == null;
            return journal.Candidate.CampaignId == parent.CampaignId &&
                parent.Revision != ulong.MaxValue &&
                journal.Candidate.Revision == parent.Revision + 1 &&
                lineage.Kind == CampaignLineageKind.Continue && parent.Equals(lineage.Parent);
        }

        /// <summary>
        /// The container does not persist the stage identity. For a source-reference
        /// check, an empty in-memory custody id is sufficient; only the exact manifest
        /// reference and every stored component byte establish verification.
        /// </summary>
        private static bool TryVerifyCommittedReference(ICheckpointPublicationFiles files,
            string committedPath, CampaignRevisionReference reference,
            out CheckpointManifest manifest)
            => TryVerifyCommitted(files, committedPath, Guid.Empty, reference, out manifest);

        /// <summary>
        /// Advances the head only while it still names the exact expected parent. The
        /// temporary is written exclusively, flushed, then moved into place; a stale
        /// temporary from an earlier crash is never a commitment and is replaced.
        /// </summary>
        internal static bool TryAdvanceHead(ICheckpointPublicationFiles files, string headPath,
            CampaignRevisionReference expectedParent, CampaignRevisionReference target)
            => TryAdvanceHead(files, headPath, expectedParent, target, null);

        private static bool TryAdvanceHead(ICheckpointPublicationFiles files, string headPath,
            CampaignRevisionReference expectedParent, CampaignRevisionReference target,
            Func<bool> beforeSelectedReplace)
        {
            if (!CampaignLineageCodec.TryEncodeReference(target, out byte[] payload, out _))
                return false;
            bool present;
            CampaignRevisionReference current = ReadHead(headPath, files, out present);
            if (present && current == null) return false;
            bool atParent = expectedParent == null
                ? !present
                : present && current.Equals(expectedParent);
            if (!atParent) return false;

            string temporary = UniqueSiblingPath(headPath, ".tmp-");
            if (!WriteExclusive(files, temporary, payload)) return false;
            // Selected recovery closes the callback-capable temporary stream before
            // this fence. The guard then rechecks selection, head, journal, anchor,
            // and held leases using callback-free physical evidence. Read the closed
            // temporary directly so no storage callback can run between that fence
            // and the atomic head replacement.
            if (beforeSelectedReplace != null &&
                (!beforeSelectedReplace() ||
                 !TryVerifyPhysicalExactBytes(temporary, payload))) return false;
            NoteDurableWrite();
            try
            {
                if (expectedParent == null)
                    files.Move(temporary, headPath);
                else
                    files.Replace(temporary, headPath);
            }
            catch (Exception)
            {
                TryDeleteQuiet(files, temporary);
                return false;
            }
            finally
            {
                NoteDurableWrite();
            }
            CampaignRevisionReference advanced = ReadHead(headPath, files, out bool nowPresent);
            return nowPresent && advanced != null && advanced.Equals(target);
        }

        internal static bool TryReaffirmHead(ICheckpointPublicationFiles files,
            string headPath, CampaignRevisionReference target)
            => TryReaffirmHead(files, headPath, target, null);

        private static bool TryReaffirmHead(ICheckpointPublicationFiles files,
            string headPath, CampaignRevisionReference target,
            Func<bool> beforeSelectedReplace)
        {
            if (!CampaignLineageCodec.TryEncodeReference(target, out byte[] payload, out _))
                return false;
            CampaignRevisionReference current = ReadHead(headPath, files, out bool present);
            if (!present || current == null || !current.Equals(target)) return false;
            string temporary = UniqueSiblingPath(headPath, ".reaffirm-");
            if (!WriteExclusive(files, temporary, payload)) return false;
            // As in TryAdvanceHead, selected recovery must close its physical
            // ownership fence after the callback-capable temporary stream closes.
            if (beforeSelectedReplace != null &&
                (!beforeSelectedReplace() ||
                 !TryVerifyPhysicalExactBytes(temporary, payload))) return false;
            try
            {
                files.Replace(temporary, headPath);
                CampaignRevisionReference verified = ReadHead(headPath, files, out bool stillPresent);
                return stillPresent && verified != null && verified.Equals(target);
            }
            catch (Exception)
            {
                return false;
            }
            finally { TryDeleteQuiet(files, temporary); }
        }

        /// <summary>
        /// Reaffirms an immutable canonical file after an earlier name operation
        /// reported an uncertain result. Matching readable bytes alone are not a
        /// durability result; this replaces the exact name through the platform
        /// durability primitive and only accepts a non-throwing operation.
        /// </summary>
        internal static bool TryReaffirmExactFileUnderLease(
            ICheckpointPublicationFiles files, string path, byte[] expected,
            int maximumBytes)
        {
            if (files == null || string.IsNullOrEmpty(path) || expected == null ||
                expected.Length == 0 || expected.Length > maximumBytes ||
                files.DirectoryExists(path) ||
                !TryReadExact(files, path, expected.Length, out byte[] current) ||
                !ActiveCampaignSelectionCodec.BytesEqual(expected, current)) return false;

            // Read paths reaffirm their markers on every call (twice per host
            // head read), and each reaffirm costs two disk syncs. A file this
            // process already reaffirmed with these exact bytes, unchanged
            // since (same length and write time, no rename, replace or delete
            // of that name through this process), is not rewritten again. The
            // bytes were read and compared above on this call.
            Func<string, string, bool, Func<bool>, bool> gate = VerifiedFileGate;
            if (gate == null)
                return ReaffirmExactFileCore(files, path, expected);
            string identity = "reaffirm|" + expected.Length.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) + "|" +
                BitConverter.ToString(ActiveCampaignSelectionCodec.Digest(expected));
            try
            {
                return gate(path, identity, true,
                    () => ReaffirmExactFileCore(files, path, expected));
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Set by the mod at startup (PersistenceHotPathCache.VerifiedFileGate);
        /// unset in the harnesses, where every reaffirm rewrites the file.
        /// </summary>
        internal static Func<string, string, bool, Func<bool>, bool> VerifiedFileGate { get; set; }

        private static bool ReaffirmExactFileCore(ICheckpointPublicationFiles files,
            string path, byte[] expected)
        {
            string temporary = UniqueSiblingPath(path, ".reaffirm-");
            bool created = false;
            try
            {
                if (!WriteExclusive(files, temporary, expected)) return false;
                created = true;
                if (!TryReadExact(files, temporary, expected.Length, out byte[] staged) ||
                    !ActiveCampaignSelectionCodec.BytesEqual(expected, staged) ||
                    !TryReadExact(files, path, expected.Length, out byte[] current) ||
                    !ActiveCampaignSelectionCodec.BytesEqual(expected, current)) return false;
                try { files.Replace(temporary, path); }
                catch (Exception) { return false; }
                return !files.DirectoryExists(path) &&
                    TryReadExact(files, path, expected.Length, out byte[] installed) &&
                    ActiveCampaignSelectionCodec.BytesEqual(expected, installed);
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        /// <summary>
        /// Durably retires one exact journal by atomically moving its canonical
        /// name to a fixed terminal-marker name. The marker retains the exact
        /// journal bytes and is reaffirmed before success. A reported rename or
        /// reaffirmation error remains ambiguous even when readback matches.
        /// </summary>
        internal static bool TryRetireExactJournalUnderLease(
            ICheckpointPublicationFiles files, string journalPath,
            string retiredPath, byte[] expected, int maximumBytes)
        {
            if (files == null || string.IsNullOrEmpty(journalPath) ||
                string.IsNullOrEmpty(retiredPath) || expected == null ||
                expected.Length == 0 || expected.Length > maximumBytes ||
                files.DirectoryExists(journalPath) || files.DirectoryExists(retiredPath))
                return false;

            if (files.FileExists(journalPath))
            {
                if (!TryReadExact(files, journalPath, expected.Length,
                        out byte[] active) ||
                    !ActiveCampaignSelectionCodec.BytesEqual(expected, active)) return false;
                try
                {
                    // Move creates the first terminal marker; Replace is used only
                    // when superseding a previously completed operation's marker.
                    // Either operation includes the platform directory barrier.
                    if (files.FileExists(retiredPath)) files.Replace(journalPath, retiredPath);
                    else files.Move(journalPath, retiredPath);
                }
                catch (Exception) { return false; }
            }

            return !files.FileExists(journalPath) &&
                !files.DirectoryExists(journalPath) &&
                TryReaffirmExactFileUnderLease(files, retiredPath, expected,
                    maximumBytes);
        }

        internal static CampaignRevisionReference ReadHead(string headPath,
            ICheckpointPublicationFiles files, out bool present)
        {
            present = files.FileExists(headPath);
            if (!present) return null;
            return TryReadExact(files, headPath, CampaignLineageCodec.ReferenceSize,
                    out byte[] payload) &&
                CampaignLineageCodec.TryDecodeReference(payload,
                    out CampaignRevisionReference head, out _) &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(headPath), "N", out Guid owner) &&
                head.CampaignId == owner
                ? head
                : null;
        }

        private static bool TryReadExact(ICheckpointPublicationFiles files, string path,
            int expected, out byte[] payload)
        {
            payload = null;
            try
            {
                if (!files.FileExists(path)) return false;
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0 || new FileInfo(path).Length != expected)
                    return false;
                using (Stream stream = files.OpenRead(path))
                {
                    var bytes = new byte[expected];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0 || read > bytes.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    payload = bytes;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryVerifyPhysicalExactBytes(string path, byte[] expected)
        {
            if (string.IsNullOrEmpty(path) || expected == null || expected.Length == 0)
                return false;
            try
            {
                if (!File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    if (stream.Length != expected.Length) return false;
                    var actual = new byte[expected.Length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int count = stream.Read(actual, offset, actual.Length - offset);
                        if (count <= 0 || count > actual.Length - offset) return false;
                        offset += count;
                    }
                    return stream.ReadByte() == -1 && BytesEqual(actual, expected);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static bool TryReadJournal(ICheckpointPublicationFiles files, string path,
            out CheckpointPublicationJournal journal)
            => TryReadJournal(files, path, out journal, out _);

        private static bool TryReadJournal(ICheckpointPublicationFiles files, string path,
            out CheckpointPublicationJournal journal, out byte[] encodedBytes)
        {
            journal = null;
            encodedBytes = null;
            try
            {
                if (!files.FileExists(path)) return false;
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long fileLength = new FileInfo(path).Length;
                if (fileLength < 5 || fileLength > CheckpointPublicationJournal.MaxEncodedSize)
                    return false;
                using (Stream stream = files.OpenRead(path))
                {
                    var prefix = new byte[5];
                    if (!ReadExactly(stream, prefix)) return false;
                    int expectedLength = prefix[4] == 1 || prefix[4] == 2
                        ? CheckpointPublicationJournal.EncodedSize
                        : prefix[4] == 3
                            ? CheckpointPublicationJournal.HistoricalEncodedSize
                            : -1;
                    if (expectedLength < 0 || fileLength != expectedLength) return false;
                    var payload = new byte[expectedLength];
                    Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
                    int offset = prefix.Length;
                    while (offset < payload.Length)
                    {
                        int requested = payload.Length - offset;
                        int read = stream.Read(payload, offset, requested);
                        if (read <= 0 || read > requested) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1 ||
                        !CheckpointPublicationJournal.TryDecode(payload, out journal, out _))
                    {
                        journal = null;
                        return false;
                    }
                    encodedBytes = payload;
                    return true;
                }
            }
            catch (Exception)
            {
                journal = null;
                encodedBytes = null;
                return false;
            }
        }

        private static bool TryContinueSelectedRecovery(
            ICheckpointPublicationFiles files, CampaignRevisionReference expectedHead,
            byte[] expectedJournalBytes, bool expectedJournalPresent,
            Func<byte[], bool, CampaignRevisionReference, bool> continuationGuard,
            ref bool refusalObserved)
        {
            if (continuationGuard == null) return true;
            if (refusalObserved)
            {
                refusalObserved = true;
                return false;
            }
            bool mayContinue;
            try
            {
                mayContinue = continuationGuard(expectedJournalBytes == null ? null :
                    (byte[])expectedJournalBytes.Clone(), expectedJournalPresent, expectedHead);
            }
            catch (Exception) { mayContinue = false; }
            if (!mayContinue)
            {
                refusalObserved = true;
                return false;
            }
            return true;
        }

        private static bool TryDeleteRecoveryJournal(ICheckpointPublicationFiles files,
            string journalPath, CampaignRevisionReference expectedHead,
            byte[] expectedJournalBytes,
            Func<byte[], bool, CampaignRevisionReference, bool> continuationGuard,
            ref bool refusalObserved)
        {
            if (continuationGuard == null)
            {
                TryDeleteQuiet(files, journalPath);
                return true;
            }
            if (files == null || string.IsNullOrEmpty(journalPath) ||
                expectedJournalBytes == null || expectedJournalBytes.Length == 0)
                return false;

            bool journalPresent;
            bool journalIsDirectory;
            try
            {
                // Both existence calls can invoke storage callbacks. Keep them
                // before the selected continuation guard so its callback-free
                // physical fence closes the exact journal and ownership evidence
                // immediately before the final delete primitive.
                journalIsDirectory = files.DirectoryExists(journalPath);
                journalPresent = files.FileExists(journalPath);
            }
            catch (Exception) { return false; }
            if (!journalPresent || journalIsDirectory)
            {
                TryContinueSelectedRecovery(files, expectedHead, expectedJournalBytes,
                    expectedJournalPresent: true, continuationGuard,
                    ref refusalObserved);
                return false;
            }
            if (!TryContinueSelectedRecovery(files, expectedHead, expectedJournalBytes,
                    expectedJournalPresent: true, continuationGuard,
                    ref refusalObserved)) return false;

            try { files.Delete(journalPath); }
            catch (Exception) { }
            return true;
        }

        private static bool ReadExactly(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int requested = buffer.Length - offset;
                int read = stream.Read(buffer, offset, requested);
                if (read <= 0 || read > requested) return false;
                offset += read;
            }
            return true;
        }

        private static bool WriteExclusive(ICheckpointPublicationFiles files, string path,
            byte[] payload)
        {
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(path))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    created = true;
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();
                    files.FlushToDisk(stream);
                }
                return true;
            }
            catch (Exception)
            {
                // This path is a fresh sibling reserved by this invocation. A
                // partial write can be removed, but no canonical destination is
                // ever cleaned up here.
                if (created) TryDeleteQuiet(files, path);
                return false;
            }
        }

        private static bool WriteDurableNew(ICheckpointPublicationFiles files, string path,
            byte[] payload)
        {
            string temporary = UniqueSiblingPath(path, ".tmp-");
            if (!WriteExclusive(files, temporary, payload))
                return false;
            try
            {
                files.Move(temporary, path);
                return true;
            }
            catch (Exception)
            {
                // The rename may have completed before a parent sync failed. Never
                // clean up the canonical journal on an uncertain outcome.
                TryDeleteQuiet(files, temporary);
                return false;
            }
        }

        private static string UniqueSiblingPath(string path, string suffix)
            => path + suffix + Guid.NewGuid().ToString("N");

        private static bool IsReferenced(string rootPath, Guid campaignId, string path,
            ICheckpointPublicationFiles files)
        {
            try
            {
                var campaigns = new HashSet<Guid> { campaignId };
                string heads = Path.Combine(rootPath, HeadsDirectory);
                if (files.DirectoryExists(heads))
                {
                    foreach (string name in files.ListFiles(heads))
                    {
                        if (!name.EndsWith(".head", StringComparison.Ordinal) &&
                            !name.EndsWith(".journal", StringComparison.Ordinal)) continue;
                        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out Guid id))
                            return true;
                        campaigns.Add(id);
                    }
                }
                // Stages are root-wide, not campaign-prefixed. Another campaign's
                // in-flight journal can own the exact file the caller wants moved.
                foreach (Guid id in campaigns)
                {
                    CampaignRevisionReference head = ReadHead(HeadPath(rootPath, id), files,
                        out bool present);
                    if (present && head == null) return true;
                    if (head != null && string.Equals(CommittedPath(rootPath, head), path,
                            StringComparison.Ordinal)) return true;
                    string journalPath = JournalPath(rootPath, id);
                    if (!files.FileExists(journalPath) && !files.DirectoryExists(journalPath))
                        continue;
                    if (!TryReadJournal(files, journalPath, out var journal) ||
                        journal.Candidate.CampaignId != id)
                        return true;
                    if (string.Equals(CommittedPath(rootPath, journal.Candidate), path,
                            StringComparison.Ordinal)) return true;
                    if (string.Equals(CheckpointStagingStore.StagePath(rootPath, journal.StageId),
                            path, StringComparison.Ordinal)) return true;
                }
                return false;
            }
            catch (Exception)
            {
                // An unreadable reference is treated as a reference.
                return true;
            }
        }

        private static void CreateDirectory(ICheckpointPublicationFiles files, string path)
        {
            if (!string.IsNullOrEmpty(path)) files.CreateDirectory(path);
        }

        private static bool TryPersistLocalCommitAnchorForManagedCommit(string rootPath,
            CheckpointManifest manifest, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files)
        {
            try
            {
                if (manifest == null || manifest.Lineage == null || reference == null || files == null)
                    return false;
                if (reference.Revision != 1 ||
                    manifest.Lineage.Kind != CampaignLineageKind.NewCampaign &&
                        manifest.Lineage.Kind != CampaignLineageKind.Fork) return true;
                if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        rootPath, out _, out Guid storeId))
                    return !IsUnderManagedStoreDirectory(rootPath);
                return CheckpointLocalCommitAnchorStore.TryPersistCommittedGenesisOrForkUnderLease(
                    storeId, rootPath, reference, files, out _);
            }
            catch (Exception)
            {
                // A failure after head advancement must preserve the committed
                // reference and leave the transaction journal for recovery.
                return false;
            }
        }

        internal const string StrandedPrefix = "stranded-";

        /// <summary>
        /// Moves one stranded or torn crash artifact aside into the root's orphans
        /// directory under a name that states when and why, durably and without
        /// overwriting anything. The caller holds the root lease, so no writer is
        /// mid-operation. The artifact is never deleted. A full orphans directory
        /// must have room under the orphan bound. A full directory is preserved and
        /// causes recovery to refuse rather than guessing which evidence is safe to
        /// remove; cleanup remains an explicit operation.
        /// </summary>
        internal static bool TryQuarantineStrandedUnderLease(ICheckpointPublicationFiles files,
            string rootPath, string sourcePath, string reason, string store)
        {
            try
            {
                if (files == null || string.IsNullOrEmpty(rootPath) ||
                    string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(reason)) return false;
                if (!files.FileExists(sourcePath) || files.DirectoryExists(sourcePath)) return false;
                string directory = OrphansDirectoryPath(rootPath);
                CreateDirectory(files, directory);
                string[] existing = files.ListFiles(directory);
                if (existing == null || existing.Length >= MaxOrphanEntries) return false;
                string name = StrandedPrefix + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff",
                    System.Globalization.CultureInfo.InvariantCulture) + "-" + reason + "-" +
                    Path.GetFileName(sourcePath);
                string destination = Path.Combine(directory, name);
                for (int attempt = 1; files.FileExists(destination); attempt++)
                {
                    if (attempt > 99) return false;
                    destination = Path.Combine(directory, name + "-" + attempt);
                }
                files.Move(sourcePath, destination);
                StoreRecoveryNotices.Report(store, "moved aside " + Path.GetFileName(sourcePath),
                    reason, OrphansDirectory + "/" + Path.GetFileName(destination));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Moves aside every writer temporary a crash stranded in the head directory
        /// and in the reservation store, and every unreadable pending reservation
        /// claim. None of them is a commit, a journal or a claim: a head, journal or
        /// claim name exists only after a rename of a flushed, verified temporary.
        /// The caller holds the root lease. Returns how many files were moved.
        /// </summary>
        internal static int QuarantineStrandedTemporariesUnderLease(string rootPath,
            ICheckpointPublicationFiles files)
        {
            int moved = 0;
            try
            {
                string heads = HeadsPath(rootPath);
                if (files.DirectoryExists(heads))
                    foreach (string name in files.ListFiles(heads))
                    {
                        if (!IsStrandedHeadsTemporaryName(name)) continue;
                        if (TryQuarantineStrandedUnderLease(files, rootPath, Path.Combine(heads, name),
                                "stranded-head-temp", "publication")) moved++;
                    }
            }
            catch (Exception)
            {
            }
            moved += CheckpointPublicationReservationStore.QuarantineStrandedUnderLease(rootPath, files);
            return moved;
        }

        // "<campaign N>.head|journal.tmp-|reaffirm-<guid N>"
        private static bool IsStrandedHeadsTemporaryName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string kind in new[] { ".head", ".journal" })
                foreach (string marker in new[] { ".tmp-", ".reaffirm-" })
                {
                    int length = 32 + kind.Length + marker.Length + 32;
                    if (name.Length == length && IsLowerHexRun(name, 0) &&
                        string.CompareOrdinal(name, 32, kind, 0, kind.Length) == 0 &&
                        string.CompareOrdinal(name, 32 + kind.Length, marker, 0, marker.Length) == 0 &&
                        IsLowerHexRun(name, length - 32)) return true;
                }
            return false;
        }

        internal static bool IsLowerHexRun(string text, int offset)
        {
            if (text == null || offset < 0 || offset + 32 > text.Length) return false;
            for (int i = offset; i < offset + 32; i++)
            {
                char c = text[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        /// <summary>
        /// Moves one unreferenced artifact into quarantine under a distinguishing
        /// suffix. Refuses rather than overwriting an existing quarantined name.
        /// </summary>
        private static bool TrySetAside(ICheckpointPublicationFiles files, string rootPath,
            string sourcePath, string suffix)
        {
            try
            {
                string directory = OrphansDirectoryPath(rootPath);
                CreateDirectory(files, directory);
                if (files.ListFiles(directory).Length >= MaxOrphanEntries) return false;
                string destination = Path.Combine(directory, Path.GetFileName(sourcePath) + suffix);
                if (files.FileExists(destination)) return false;
                files.Move(sourcePath, destination);
                return true;
            }
            catch (Exception)
            {
                return false;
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
                // Cleanup is best effort; a leftover temporary or journal is never a
                // commit and never changes a recovery decision.
            }
        }

        internal static bool TryResolveRoot(string root, out string rootPath,
            out CheckpointPublicationFailure failure)
        {
            rootPath = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            try
            {
                if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) return false;
                var directory = new DirectoryInfo(Path.GetFullPath(root));
                if (directory.Parent == null || !directory.Exists) return false;
                // Reject known symlink/reparse roots and ancestors. This is a defensive
                // check, not a race-proof sandbox against local writers.
                for (var ancestor = directory; ancestor != null; ancestor = ancestor.Parent)
                {
                    var attributes = File.GetAttributes(ancestor.FullName);
                    if ((attributes & FileAttributes.Directory) == 0 ||
                        (attributes & FileAttributes.ReparsePoint) != 0) return false;
                }
                rootPath = directory.FullName;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryValidateManagedDirectories(string rootPath)
        {
            try
            {
                // Reject links at the state directories before any store operation
                // reads, enumerates, creates or deletes beneath them.
                foreach (string child in new[] { HeadsDirectory, CommittedDirectory, OrphansDirectory,
                    CheckpointTransitionWitnessStore.ManagedDirectoryName,
                    CheckpointRevisionIndexStore.ManagedDirectoryName,
                    CheckpointReplicaAckStore.ManagedDirectoryName,
                    CheckpointHistoryStore.ManagedDirectoryName,
                    CheckpointPublicationReservationStore.ManagedDirectoryName,
                    CheckpointReplicaInstallStore.ManagedDirectoryName,
                    ActiveCampaignSelectionStore.ManagedDirectoryName })
                {
                    string childPath = Path.Combine(rootPath, child);
                    try
                    {
                        var attributes = File.GetAttributes(childPath);
                        if ((attributes & FileAttributes.Directory) == 0 ||
                            (attributes & FileAttributes.ReparsePoint) != 0 ||
                            !CheckpointPublicationDurability.ValidateExistingDirectory(childPath))
                            return false;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Read-only variant of <see cref="TryValidateManagedDirectories"/>.
        /// It keeps every path, type and marker check but does not re-flush each
        /// parent directory. A caller may use it only while it holds the
        /// root's publication lease and is only proving that an already
        /// admitted layout has not been replaced; writers keep the durable
        /// variant.
        /// </summary>
        internal static bool TryValidateManagedDirectoriesReadOnly(string rootPath)
        {
            try
            {
                foreach (string child in new[] { HeadsDirectory, CommittedDirectory, OrphansDirectory,
                    CheckpointTransitionWitnessStore.ManagedDirectoryName,
                    CheckpointRevisionIndexStore.ManagedDirectoryName,
                    CheckpointReplicaAckStore.ManagedDirectoryName,
                    CheckpointHistoryStore.ManagedDirectoryName,
                    CheckpointPublicationReservationStore.ManagedDirectoryName,
                    CheckpointReplicaInstallStore.ManagedDirectoryName,
                    ActiveCampaignSelectionStore.ManagedDirectoryName })
                {
                    string childPath = Path.Combine(rootPath, child);
                    try
                    {
                        var attributes = File.GetAttributes(childPath);
                        if ((attributes & FileAttributes.Directory) == 0 ||
                            (attributes & FileAttributes.ReparsePoint) != 0 ||
                            !CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                                childPath))
                            return false;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryValidateManagedDirectoriesReadOnlyForInitializedInterval(
            string rootPath, ActiveCampaignSelectionMutationLease selectionLease)
        {
            try
            {
                // The concrete selection lease has already passed durable
                // admission. Recheck directory identity markers, type and
                // reparse status without re-fsyncing every parent directory on
                // each initialized interval read.
                if (selectionLease == null ||
                    !string.Equals(Path.GetFullPath(rootPath),
                        Path.GetFullPath(selectionLease.StoreRoot), StringComparison.Ordinal) ||
                    !ValidateInitializedIntervalDirectory(rootPath, selectionLease))
                    return false;
                foreach (string child in new[] { HeadsDirectory, CommittedDirectory,
                    OrphansDirectory, CheckpointTransitionWitnessStore.ManagedDirectoryName,
                    CheckpointRevisionIndexStore.ManagedDirectoryName,
                    CheckpointReplicaAckStore.ManagedDirectoryName,
                    CheckpointHistoryStore.ManagedDirectoryName,
                    CheckpointPublicationReservationStore.ManagedDirectoryName,
                    CheckpointReplicaInstallStore.ManagedDirectoryName,
                    ActiveCampaignSelectionStore.ManagedDirectoryName })
                {
                    string childPath = Path.Combine(rootPath, child);
                    if (!ValidateOptionalInitializedIntervalDirectory(childPath,
                            selectionLease)) return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ValidateInitializedIntervalDirectory(string path,
            ActiveCampaignSelectionMutationLease selectionLease)
            => selectionLease != null && selectionLease.IsLeaseCustodyCurrent() &&
                CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path) &&
                selectionLease.IsLeaseCustodyCurrent();

        private static bool ValidateOptionalInitializedIntervalDirectory(string path,
            ActiveCampaignSelectionMutationLease selectionLease)
        {
            if (string.IsNullOrEmpty(path) || selectionLease == null ||
                !selectionLease.IsLeaseCustodyCurrent()) return false;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException)
            {
                return selectionLease.IsLeaseCustodyCurrent();
            }
            catch (DirectoryNotFoundException)
            {
                return selectionLease.IsLeaseCustodyCurrent();
            }
            catch (Exception) { return false; }
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return false;
            return selectionLease.IsLeaseCustodyCurrent() &&
                CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path) &&
                selectionLease.IsLeaseCustodyCurrent();
        }

        private sealed class PublicationStagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal PublicationStagingFiles(ICheckpointPublicationFiles files)
                => this.files = files;
            public Stream CreateNew(string path) => files.CreateNew(path);
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream) => files.FlushToDisk(stream);
            public void MoveNoReplace(string source, string destination)
                => files.Move(source, destination);
        }

        private sealed class LocalFiles : ICheckpointPublicationFiles
        {
            public bool FileExists(string path) => File.Exists(path);
            public bool DirectoryExists(string path) => Directory.Exists(path);
            // Every change is noted before it starts and again after it ends, so
            // a cached check made before or during the change is not reused.
            // Renames and replacements are noted by CheckpointPublicationDurability.
            public Stream CreateNew(string path)
            {
                NoteLocalWrite(path);
                try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
                finally { NoteLocalWrite(path); }
            }
            public Stream OpenRead(string path)
                => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            public void FlushToDisk(Stream stream) => CheckpointPublicationDurability.FlushFile(stream);
            public void MoveNoReplace(string source, string destination)
                => CheckpointPublicationDurability.MoveNoReplace(source, destination);
            public void Replace(string source, string destination)
                => CheckpointPublicationDurability.Replace(source, destination);
            public void Move(string source, string destination)
                => CheckpointPublicationDurability.MoveNoReplace(source, destination);
            public void Delete(string path)
            {
                NoteLocalWrite(path);
                try { File.Delete(path); }
                finally { NoteLocalWrite(path); }
            }
            public void CreateDirectory(string path)
            {
                NoteLocalWrite(path);
                try { CheckpointPublicationDurability.CreateDirectory(path); }
                finally { NoteLocalWrite(path); }
            }
            public string[] ListFiles(string directory)
            {
                string[] files = Directory.GetFiles(directory);
                var names = new string[files.Length];
                for (int i = 0; i < files.Length; i++)
                    names[i] = Path.GetFileName(files[i]);
                return names;
            }
        }
    }
}
