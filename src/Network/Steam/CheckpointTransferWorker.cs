using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    internal enum CheckpointTransferWorkKind
    {
        PrepareHostSource,
        OpenHostCursor,
        ReadHostChunk,
        DisposeHostSource,
        ReserveReceiver,
        AppendReceiverChunk,
        InstallReceiverReplica,
        CleanupReceiverReservation,
        OpenReceivedEntrySnapshot,
        ReadReceivedEntryComponent,
        DisposeReceivedEntrySnapshot,
        CaptureReceivedSelectionBaseline,
        MaterializeReceivedEntry,
        BuildReceiverAckEvidence,
        PersistHostReplicaAck
    }

    /// <summary>What a host replica-ACK persist item does on the worker.</summary>
    internal enum HostReplicaAckAction : byte
    {
        None = 0,
        Accept = 1,
        MarkFailed = 2
    }

    internal enum CheckpointTransferWorkFailure
    {
        None,
        Busy,
        InvalidSource,
        SelectionChanged,
        Storage,
        Cancelled,
        InvalidOffset,
        Content,
        Install
    }

    /// <summary>
    /// Bounded single-thread owner for all opcode-124 filesystem work. Work items
    /// contain immutable values and persistence handles only; Steam, Unity,
    /// accepted-attempt callbacks and gameplay objects stay on the main thread.
    /// </summary>
    internal static class CheckpointTransferWorker
    {
        internal const int MaximumOutstandingOperations = 12;
        internal const int MaximumOutstandingChunkBytes =
            MaximumOutstandingOperations * CheckpointTransferMessageCodec.MaximumChunkBytes;
        internal const int MaximumShutdownCleanupOperations =
            MaximumOutstandingOperations + 2 * 3;
        // During shutdown, up to twelve admitted results may still be queued or
        // running, another twelve may already be held by reentrant main-thread
        // completion callbacks, and eighteen exact owner-retirement cleanups may
        // need disposal. Keep enough worker-owned late slots for that closure.
        private const int MaximumLateCleanupOperations =
            2 * MaximumOutstandingOperations + MaximumShutdownCleanupOperations;
        internal const int MaximumReceivedEntrySnapshotOwners =
            MaximumOutstandingOperations;
        // Every operation-backed completion remains charged to outstanding
        // until it is consumed or worker-cleaned, while each opened snapshot
        // separately reserves one exact disposal slot until that handle closes.
        // The two credits are disjoint: at most 12 result cleanups plus at most
        // 12 explicit owner disposals can be queued/dequeued/active at once. A
        // retained main-thread result uses its operation credit; retiring its
        // adopted snapshot consumes the separate owner credit exactly once.
        internal const int MaximumReceivedEntryCleanupRecords =
            MaximumOutstandingOperations + MaximumReceivedEntrySnapshotOwners;
        internal const int MaximumOutstandingReceivedEntryBytes =
            (int)CheckpointManifest.MaxNativeDataBytes;

        private static readonly object gate = new object();
        private static readonly Queue<WorkItem> work = new Queue<WorkItem>();
        private static readonly Queue<Completion> completed = new Queue<Completion>();
        private static readonly Queue<DeferredCleanup> shutdownCleanup =
            new Queue<DeferredCleanup>();
        private static readonly Queue<DeferredCleanup> receivedEntryCleanup =
            new Queue<DeferredCleanup>();
        // Every snapshot open reserves exact future cleanup capacity before
        // admission. That reservation follows its exact snapshot through owner
        // adoption and remains valid after ordinary worker admission closes.
        private static readonly Queue<DeferredCleanup> lateReceivedEntryCleanup =
            new Queue<DeferredCleanup>();
        private static readonly Queue<DeferredCleanup> lateCleanup =
            new Queue<DeferredCleanup>();
        private static readonly AutoResetEvent signal = new AutoResetEvent(false);
        private static Thread worker;
        private static WorkItem currentWorkItem;
        private static int outstanding;
        private static int outstandingChunkBytes;
        private static int outstandingReceivedEntryBytes;
        private static int outstandingReceivedEntrySnapshotOwners;
        private static bool admissionClosed;
        private static bool deferredCleanupActive;
        private static int activeReceivedEntryCleanupCount;
        private static int maximumObservedReceivedEntryCleanupRecordCount;
        private static int callerThreadId;
        private static int workerThreadId;
        private static int cleanupThreadId;
        private static long ioOperationCount;
        private static long ioBytesRead;
        private static long ioBytesWritten;
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
        // A deterministic scheduling seam for proving main-thread retirement and
        // shutdown against a worker result that has finished but is not yet
        // visible to the main-thread completion pump. It carries no authority and
        // is absent from production builds.
        internal static Action<Completion> BeforeCompletionPublishForTest;
        // Runs only after the completion is present in the main-thread queue.
        // Tests can wait on this seam without pumping, then install a reentrant
        // invalidator and exercise the real queued-completion path deterministically.
        internal static Action<Completion> AfterCompletionEnqueueForTest;
        // Schedules an ordinary managed publication after the received worker's
        // unlocked selection/head precheck and before the exact-head CAS. It is a
        // deterministic race seam only; production has no delegate authority.
        internal static Action<ActiveCampaignSelectionRecord,
            CampaignRevisionReference> BeforeReceivedSelectionCompareExchangeForTest;
        internal static Action<Guid, CheckpointStagedCandidate>
            BeforeCandidateDisposeForTest;
#endif

        private sealed class DeferredCleanup
        {
            internal readonly Completion Completion;
            internal readonly bool Accounted;

            internal DeferredCleanup(Completion completion, bool accounted)
            {
                Completion = completion;
                Accounted = accounted;
            }
        }

        internal sealed class ReceivedEntryCleanupSlot
        {
            private int released;

            internal void Release()
            {
                if (Interlocked.Exchange(ref released, 1) != 0) return;
                lock (gate)
                {
                    outstandingReceivedEntrySnapshotOwners--;
                    if (outstandingReceivedEntrySnapshotOwners < 0)
                        throw new InvalidOperationException(
                            "Checkpoint entry snapshot cleanup accounting underflow.");
                }
            }
        }

        internal sealed class Completion
        {
            internal CheckpointTransferWorkKind Kind;
            internal Guid TransferId;
            internal object OwnerTicket;
            internal CheckpointTransferWorkTicket HostTicket;
            internal LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget Target;
            internal CheckpointTransferWorkFailure Failure;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source;
            internal HostSourceCursor Cursor;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                .PinnedCheckpointTransferSourceRetention SourceRetention;
            internal CampaignRevisionReference SourceReference;
            internal long SourceLength;
            internal CampaignRevisionReference Reference;
            internal long ContainerLength;
            internal byte[] ContainerDigest;
            internal byte[] WitnessBytes;
            internal byte[] IdentitySupportBytes;
            internal byte[] IdentitySupportDigest;
            internal long Offset;
            internal byte[] ChunkBytes;
            internal long PersistedThrough;
            internal CheckpointTransferAttempt Attempt;
            internal ReceivedCheckpointIdentitySupport Support;
            internal CheckpointTransferReservation Reservation;
            internal CheckpointReplicaInstallReceipt InstallReceipt;
            internal CheckpointReplicaInstallFailure InstallFailure;
            internal int ReservedChunkBytes;
            internal CheckpointTransferWorkTicket EntryReadTicket;
            internal ReceivedEntrySnapshotHandle EntrySnapshot;
            internal ReceivedEntryCleanupSlot EntryCleanupSlot;
            internal byte[] EntryComponentBytes;
            internal int EntryComponentIndex;
            internal int ReservedEntryBytes;
            private readonly object entryBufferGate = new object();
            private int entryBufferUsers;
            private bool entryBufferReleaseRequested;
            private bool entryBufferAccountingReleased;
            internal ActiveCampaignSelectionRecord SelectionBaseline;
            internal bool SelectionBaselinePresent;
            internal CampaignRevisionReference SelectionBaselineHead;
            internal CheckpointReplicaInstallReceipt SelectionPassiveReceipt;
            internal ulong ExpectedSelectionGeneration;
            internal Guid ExpectedSelectionStoreId;
            internal CampaignRevisionReference ExpectedSelectionHead;
            internal CheckpointNativeMaterializationReadReceipt MaterializationReceipt;
            internal ActiveCampaignSelectionRecord MaterializedSelection;
            internal ActiveCampaignSelectionStore.ReceivedSelectionTransitionProof
                SelectionTransitionProof;
            internal bool FinalMaterializationFencePassed;
            internal ActiveCampaignSelectionFailure SelectionFailure;
            internal CheckpointNativeMaterializationFailure MaterializationFailure;
            // Replica ACK: the receiver's rebuilt evidence and why it was refused, or
            // the host's persist outcome. Plain values only.
            internal CheckpointReplicaAckEvidence AckEvidence;
            internal CheckpointReplicaAckFailure AckBuildFailure;
            internal CheckpointReplicaAckOwnerFailure AckOwnerFailure;
            internal CheckpointReplicaAckFailure AckStoreFailure;
            internal HostReplicaAckAction AckAction;
            internal bool AckAccepted;
            internal int AckMarked;
            internal void ReleaseEntryBufferReservation()
            {
                if (ReservedEntryBytes <= 0) return;
                int releaseBytes = 0;
                lock (entryBufferGate)
                {
                    entryBufferReleaseRequested = true;
                    if (entryBufferUsers == 0 && !entryBufferAccountingReleased)
                    {
                        EntryComponentBytes = null;
                        entryBufferAccountingReleased = true;
                        releaseBytes = ReservedEntryBytes;
                    }
                }
                if (releaseBytes > 0) ReleaseReceivedEntryBytes(releaseBytes);
            }

            internal bool TryBeginEntryBufferUse(out byte[] exactBytes)
            {
                exactBytes = null;
                lock (entryBufferGate)
                {
                    if (entryBufferReleaseRequested || entryBufferAccountingReleased ||
                        EntryComponentBytes == null) return false;
                    entryBufferUsers++;
                    exactBytes = EntryComponentBytes;
                    return true;
                }
            }

            internal void EndEntryBufferUse()
            {
                int releaseBytes = 0;
                lock (entryBufferGate)
                {
                    if (entryBufferUsers <= 0)
                        throw new InvalidOperationException(
                            "Checkpoint entry buffer use was released more than once.");
                    entryBufferUsers--;
                    if (entryBufferUsers == 0 && entryBufferReleaseRequested &&
                        !entryBufferAccountingReleased)
                    {
                        EntryComponentBytes = null;
                        entryBufferAccountingReleased = true;
                        releaseBytes = ReservedEntryBytes;
                    }
                }
                if (releaseBytes > 0) ReleaseReceivedEntryBytes(releaseBytes);
            }

            internal void ReleaseEntryCleanupSlot()
            {
                EntryCleanupSlot?.Release();
            }
        }

        /// <summary>
        /// Opaque worker-owned snapshot identity for a receiver's exact passive
        /// install. The main thread may retain its immutable manifest/reference,
        /// but only worker operations can read or dispose the snapshot.
        /// </summary>
        internal sealed class ReceivedEntrySnapshotHandle
        {
            private readonly object gate = new object();
            private readonly ReceivedEntryCleanupSlot cleanupSlot;
            private CheckpointCommittedSnapshot snapshot;
            private int disposalState;

            private ReceivedEntrySnapshotHandle(CheckpointCommittedSnapshot ownedSnapshot,
                ReceivedEntryCleanupSlot reservedCleanupSlot,
                CheckpointManifest ownedParentManifest)
            {
                snapshot = ownedSnapshot ?? throw new ArgumentNullException(nameof(ownedSnapshot));
                cleanupSlot = reservedCleanupSlot ??
                    throw new ArgumentNullException(nameof(reservedCleanupSlot));
                Manifest = ownedSnapshot.Manifest;
                Reference = ownedSnapshot.Reference;
                ContainerLength = ownedSnapshot.ContainerLength;
                ParentManifest = ownedParentManifest;
            }

            internal CheckpointManifest Manifest { get; }
            internal CampaignRevisionReference Reference { get; }
            internal long ContainerLength { get; }
            /// <summary>
            /// Exact immediate parent manifest from the opened snapshot's
            /// verified witness. It is immutable content evidence, not a
            /// current-head lookup or source authority.
            /// </summary>
            internal CheckpointManifest ParentManifest { get; }
            internal bool IsOpen { get { lock (gate) return snapshot != null; } }
            internal ReceivedEntryCleanupSlot CleanupSlot => cleanupSlot;

            internal static ReceivedEntrySnapshotHandle TakeWorkerOwnedSnapshot(
                CheckpointCommittedSnapshot ownedSnapshot,
                ReceivedEntryCleanupSlot reservedCleanupSlot,
                CheckpointManifest ownedParentManifest) =>
                new ReceivedEntrySnapshotHandle(ownedSnapshot, reservedCleanupSlot,
                    ownedParentManifest);

            internal bool TryBeginDisposal()
            {
                return Interlocked.CompareExchange(ref disposalState, 1, 0) == 0;
            }

            internal bool TryReadComponent(int componentIndex,
                CheckpointTransferWorkTicket ticket, out byte[] bytes)
            {
                bytes = null;
                if (ticket == null || ticket.IsCancelled || Manifest == null ||
                    componentIndex < 0 || componentIndex >= Manifest.ComponentCount)
                    return false;
                CheckpointComponentReference descriptor;
                int maximumBytes;
                try
                {
                    descriptor = Manifest.GetComponent(componentIndex);
                    maximumBytes = componentIndex == 0
                        ? checked((int)CheckpointManifest.MaxNativeDataBytes)
                        : componentIndex == 1
                            ? checked((int)CheckpointManifest.MaxNativeInfoBytes)
                            : componentIndex == 2
                                ? checked((int)CheckpointManifest.MaxNativePositionsBytes)
                                : componentIndex == 3
                                    ? checked((int)CheckpointManifest.MaxGrantLedgerBytes)
                                    : componentIndex == 4
                                        ? checked((int)CheckpointManifest.MaxMutationReceiptsBytes)
                                        : checked((int)CheckpointManifest.MaxCharacterBytes);
                }
                catch (Exception) { return false; }
                if (descriptor?.Blob == null || descriptor.Blob.ByteLength == 0UL ||
                    descriptor.Blob.ByteLength > (ulong)maximumBytes ||
                    descriptor.Blob.ByteLength > int.MaxValue) return false;

                int length = (int)descriptor.Blob.ByteLength;
                byte[] owned = new byte[length];
                try
                {
                    lock (gate)
                    {
                        if (snapshot == null || ticket.IsCancelled) return false;
                        using (Stream input = snapshot.OpenComponentRead(descriptor))
                        {
                            if (input == null || !input.CanRead) return false;
                            int readTotal = 0;
                    while (readTotal < owned.Length)
                            {
                                if (ticket.IsCancelled) return false;
                                int read = input.Read(owned, readTotal,
                                    Math.Min(CheckpointTransferMessageCodec.MaximumChunkBytes,
                                        owned.Length - readTotal));
                                if (read <= 0) return false;
                            readTotal = checked(readTotal + read);
                        }
                            if (ticket.IsCancelled || input.ReadByte() != -1 ||
                                !TryHash(owned, out byte[] digest) ||
                                !ReceivedCheckpointIdentitySupport.BytesEqual(
                                    digest, descriptor.Blob.GetHash())) return false;
                        }
                    }
                    bytes = owned;
                    return true;
                }
                catch (Exception)
                {
                    bytes = null;
                    return false;
                }
            }

            internal void DisposeOnWorker()
            {
                if (Interlocked.Exchange(ref disposalState, 2) == 2) return;
                CheckpointCommittedSnapshot owned;
                lock (gate)
                {
                    owned = snapshot;
                    snapshot = null;
                }
                try { owned?.Dispose(); }
                finally { cleanupSlot.Release(); }
            }
        }

        /// <summary>
        /// Worker-owned sequential reader over one immutable snapshot. Snapshot
        /// component readers are deliberately non-seekable, so the worker hashes
        /// one view and retains a second view at byte zero for credited reads.
        /// </summary>
        internal sealed class HostSourceCursor : IDisposable
        {
            private CheckpointTransferSequentialReader reader;
            private LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source;
            private LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                .PinnedCheckpointTransferSourceRetention retention;

            internal HostSourceCursor(
                LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource borrowedSource,
                LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                    .PinnedCheckpointTransferSourceRetention ownedRetention,
                Stream ownedStream, long length)
            {
                if (ownedStream == null) throw new ArgumentNullException(nameof(ownedStream));
                if (borrowedSource == null) throw new ArgumentNullException(nameof(borrowedSource));
                if (ownedRetention == null) throw new ArgumentNullException(nameof(ownedRetention));
                try
                {
                    reader = new CheckpointTransferSequentialReader(ownedStream, length);
                    source = borrowedSource;
                    retention = ownedRetention;
                }
                catch
                {
                    try { ownedStream.Dispose(); }
                    finally { ownedRetention.Dispose(); }
                    throw;
                }
            }

            internal long Length => reader?.Length ?? 0;
            internal long Position => reader?.Position ?? 0;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source => source;

            internal bool ReadChunk(long expectedOffset, CheckpointTransferWorkTicket ticket,
                out byte[] bytes)
            {
                if (reader == null)
                {
                    bytes = null;
                    return false;
                }
                return reader.TryReadChunk(expectedOffset, ticket, out bytes);
            }

            public void Dispose()
            {
                CheckpointTransferSequentialReader ownedReader = reader;
                LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                    .PinnedCheckpointTransferSourceRetention ownedRetention = retention;
                reader = null;
                source = null;
                retention = null;
                try { ownedReader?.Dispose(); }
                finally { ownedRetention?.Dispose(); }
            }
        }

        private sealed class WorkItem
        {
            internal CheckpointTransferWorkKind Kind;
            internal Guid TransferId;
            internal object OwnerTicket;
            internal CheckpointTransferWorkTicket HostTicket;
            internal LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget Target;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source;
            internal HostSourceCursor Cursor;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                .PinnedCheckpointTransferSourceRetention SourceRetention;
            internal CampaignRevisionReference SourceReference;
            internal long SourceLength;
            internal long Offset;
            internal CheckpointTransferAttempt Attempt;
            internal ReceivedCheckpointIdentitySupport Support;
            internal CheckpointTransferReservation Reservation;
            internal byte[] ChunkBytes;
            internal int ReservedChunkBytes;
            internal CheckpointTransferWorkTicket EntryReadTicket;
            internal ReceivedEntrySnapshotHandle EntrySnapshot;
            internal ReceivedEntryCleanupSlot EntryCleanupSlot;
            internal string NativeSaveFolder;
            internal Guid EntryStoreId;
            internal CampaignRevisionReference EntryReference;
            internal CheckpointReplicaInstallReceipt EntryReceipt;
            internal ReceivedCheckpointIdentitySupport EntrySupport;
            internal ICheckpointPublicationFiles EntryFiles;
            internal int EntryComponentIndex;
            internal int ReservedEntryBytes;
            internal Guid EntryCampaignId;
            internal ActiveCampaignSelectionRecord ExpectedSelectionRecord;
            internal ulong ExpectedSelectionGeneration;
            internal Guid ExpectedSelectionStoreId;
            internal CampaignRevisionReference ExpectedSelectionHead;
            internal CheckpointReplicaInstallReceipt EntryPassiveReceipt;
            internal CampaignRevisionReference EntryExpectedReference;
            internal CheckpointNativeMetadataEvidence EntryMetadataEvidence;
            internal CheckpointNativeMaterializationKind EntryMaterializationKind;
            // Replica ACK: immutable values and persistence handles only.
            internal string AckCatalogRoot;
            internal ulong AckLocalSteamId;
            internal ulong AckSubjectSteamId;
            internal CheckpointReplicaAckOfferContext AckOffer;
            internal CheckpointReplicaAckEvidence AckEvidence;
            internal CheckpointReplicaAckOwner.FailureOperation AckFailureOperation;
            internal HostReplicaAckAction AckAction;
        }

        internal static int CallerThreadId => callerThreadId;
        internal static int WorkerThreadId => workerThreadId;
        internal static long IoOperationCount => Interlocked.Read(ref ioOperationCount);
        internal static long IoBytesRead => Interlocked.Read(ref ioBytesRead);
        internal static long IoBytesWritten => Interlocked.Read(ref ioBytesWritten);
        internal static int OutstandingOperationCount
        {
            get { lock (gate) return outstanding; }
        }
        internal static int OutstandingChunkBytes
        {
            get { lock (gate) return outstandingChunkBytes; }
        }
        internal static int OutstandingReceivedEntryBytes
        {
            get { lock (gate) return outstandingReceivedEntryBytes; }
        }
        internal static int OutstandingReceivedEntrySnapshotOwnerCount
        {
            get { lock (gate) return outstandingReceivedEntrySnapshotOwners; }
        }

        internal static int ReceivedEntryCleanupRecordCount
        {
            get { lock (gate) return ReceivedEntryCleanupRecordCountLocked(); }
        }

        internal static int MaximumObservedReceivedEntryCleanupRecordCount
        {
            get { lock (gate) return maximumObservedReceivedEntryCleanupRecordCount; }
        }

        internal static bool IsAdmissionClosed
        {
            get { lock (gate) return admissionClosed; }
        }

        internal static bool TryQueueHostPreparation(Guid transferId, CheckpointTransferWorkTicket ownerTicket,
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget target)
        {
            if (transferId == Guid.Empty || ownerTicket == null || target == null) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.PrepareHostSource,
                TransferId = transferId,
                OwnerTicket = ownerTicket,
                HostTicket = ownerTicket,
                Target = target
            });
        }

        internal static bool TryQueueHostAttemptPreparation(
            CheckpointTransferWorkTicket ownerTicket,
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget target)
        {
            if (ownerTicket == null || target == null) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.PrepareHostSource,
                TransferId = Guid.Empty,
                OwnerTicket = ownerTicket,
                HostTicket = ownerTicket,
                Target = target
            });
        }

        internal static bool TryQueueHostChunk(Guid transferId, CheckpointTransferWorkTicket ownerTicket,
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source,
            HostSourceCursor cursor, long offset)
        {
            if (transferId == Guid.Empty || ownerTicket == null || source == null ||
                cursor == null || !ReferenceEquals(cursor.Source, source) || offset < 0) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.ReadHostChunk,
                TransferId = transferId,
                OwnerTicket = ownerTicket,
                HostTicket = ownerTicket,
                Source = source,
                Cursor = cursor,
                Offset = offset,
                ReservedChunkBytes = CheckpointTransferMessageCodec.MaximumChunkBytes
            });
        }

        internal static bool TryQueueHostCursor(Guid transferId,
            CheckpointTransferWorkTicket ownerTicket,
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source)
        {
            if (transferId == Guid.Empty || ownerTicket == null || source == null ||
                !source.TryRetain(out LocalHostNativeReadCoordinator
                    .PinnedCheckpointTransferSource.PinnedCheckpointTransferSourceRetention
                    retention)) return false;
            CampaignRevisionReference reference = source.Reference;
            long length = source.ContainerLength;
            if (reference == null || length <= 0)
            {
                retention.Dispose();
                return false;
            }
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.OpenHostCursor,
                TransferId = transferId,
                OwnerTicket = ownerTicket,
                HostTicket = ownerTicket,
                Source = source,
                SourceRetention = retention,
                SourceReference = reference,
                SourceLength = length
            };
            if (TryQueue(item)) return true;
            // The attempt owner still holds its source reference here, so this
            // release cannot close its snapshot on the main thread.
            retention.Dispose();
            return false;
        }

        internal static bool TryQueueHostSourceDisposal(Guid transferId,
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source,
            HostSourceCursor cursor = null)
        {
            if (source == null && cursor == null) return true;
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.DisposeHostSource,
                TransferId = transferId,
                Source = source,
                Cursor = cursor
            };
            lock (gate)
            {
                if (admissionClosed)
                {
                    if (!TryQueueLateCleanupLocked(new Completion
                    {
                        Kind = CheckpointTransferWorkKind.DisposeHostSource,
                        TransferId = transferId,
                        Source = source,
                        Cursor = cursor
                    })) return false;
                }
                else
                {
                    if (outstanding >= MaximumOutstandingOperations ||
                        !EnsureWorkerStartedLocked()) return false;
                    if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                    outstanding++;
                    work.Enqueue(item);
                }
            }
            signal.Set();
            return true;
        }

        internal static bool TryQueueReceiverReservation(Guid transferId,
            CheckpointTransferAttempt attempt,
            ReceivedCheckpointIdentitySupport support)
        {
            if (transferId == Guid.Empty || attempt == null || support == null ||
                !ReferenceEquals(attempt.Support, support)) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.ReserveReceiver,
                TransferId = transferId,
                Attempt = attempt,
                Support = support
            });
        }

        internal static bool TryQueueReceiverAppend(Guid transferId,
            CheckpointTransferAttempt attempt,
            CheckpointTransferReservation reservation,
            ReceivedCheckpointIdentitySupport support, long offset, byte[] ownedChunk)
        {
            if (transferId == Guid.Empty || attempt == null || reservation == null ||
                support == null || ownedChunk == null || ownedChunk.Length == 0 ||
                ownedChunk.Length > CheckpointTransferMessageCodec.MaximumChunkBytes ||
                !ReferenceEquals(reservation.Attempt, attempt) ||
                !ReferenceEquals(attempt.Support, support) || offset < 0) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.AppendReceiverChunk,
                TransferId = transferId,
                Attempt = attempt,
                Reservation = reservation,
                Support = support,
                Offset = offset,
                ChunkBytes = ownedChunk,
                ReservedChunkBytes = ownedChunk.Length
            });
        }

        internal static bool TryQueueReceiverInstall(Guid transferId,
            CheckpointTransferAttempt attempt,
            CheckpointTransferReservation reservation,
            ReceivedCheckpointIdentitySupport support)
        {
            if (transferId == Guid.Empty || attempt == null || reservation == null ||
                support == null || !ReferenceEquals(reservation.Attempt, attempt) ||
                !ReferenceEquals(attempt.Support, support)) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.InstallReceiverReplica,
                TransferId = transferId,
                Attempt = attempt,
                Reservation = reservation,
                Support = support
            });
        }

        internal static bool TryQueueReceiverCleanup(Guid transferId,
            CheckpointTransferAttempt attempt,
            CheckpointTransferReservation reservation)
        {
            if (attempt == null) return true;
            if (transferId == Guid.Empty) return false;
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.CleanupReceiverReservation,
                TransferId = transferId,
                Attempt = attempt,
                Support = attempt.Support,
                Reservation = reservation
            };
            lock (gate)
            {
                if (admissionClosed)
                {
                    if (!TryQueueLateCleanupLocked(new Completion
                    {
                        Kind = CheckpointTransferWorkKind.CleanupReceiverReservation,
                        TransferId = transferId,
                        Attempt = attempt,
                        Support = attempt.Support,
                        Reservation = reservation
                    })) return false;
                }
                else
                {
                    if (outstanding >= MaximumOutstandingOperations ||
                        !EnsureWorkerStartedLocked()) return false;
                    if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                    outstanding++;
                    work.Enqueue(item);
                }
            }
            signal.Set();
            return true;
        }

        /// <summary>
        /// Opens the exact already-installed passive head for one real received
        /// entry owner. All root resolution, receipt reopening and snapshot IO
        /// occur on the worker; this request grants no gameplay authority.
        /// </summary>
        internal static bool TryQueueReceivedEntrySnapshotOpen(object exactOwnerTicket,
            string capturedNativeSaveFolder, Guid storeId,
            CampaignRevisionReference reference,
            CheckpointReplicaInstallReceipt exactPassiveReceipt,
            ReceivedCheckpointIdentitySupport exactSupport,
            ICheckpointPublicationFiles files,
            CheckpointTransferWorkTicket ticket)
        {
            if (exactOwnerTicket == null || string.IsNullOrWhiteSpace(capturedNativeSaveFolder) ||
                storeId == Guid.Empty || reference == null || exactPassiveReceipt == null ||
                exactSupport == null || files == null || ticket == null ||
                exactPassiveReceipt.StoreId != storeId ||
                !exactPassiveReceipt.Reference.Equals(reference) ||
                !exactSupport.Reference.Equals(reference)) return false;
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.OpenReceivedEntrySnapshot,
                OwnerTicket = exactOwnerTicket,
                EntryReadTicket = ticket,
                NativeSaveFolder = capturedNativeSaveFolder,
                EntryStoreId = storeId,
                EntryReference = reference,
                EntryReceipt = exactPassiveReceipt,
                EntrySupport = exactSupport,
                EntryFiles = files
            };
            lock (gate)
            {
                if (admissionClosed || outstanding >= MaximumOutstandingOperations ||
                    outstandingReceivedEntrySnapshotOwners >=
                        MaximumReceivedEntrySnapshotOwners || !EnsureWorkerStartedLocked())
                    return false;
                if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                item.EntryCleanupSlot = new ReceivedEntryCleanupSlot();
                outstandingReceivedEntrySnapshotOwners++;
                outstanding++;
                work.Enqueue(item);
            }
            signal.Set();
            return true;
        }

        /// <summary>
        /// Rebuilds the receiver's replica-ACK evidence from its own installed
        /// replica: the catalog and store leases, the read-only receipt reopen and the
        /// re-hash of the container and the durable revision index all happen on the
        /// worker. The request grants no gameplay authority and moves no head.
        /// </summary>
        internal static bool TryQueueReceiverAckEvidence(object exactRowTicket,
            string catalogRoot, Guid replicaStoreId, ulong localSteamId,
            CheckpointReplicaAckOfferContext offer, ICheckpointPublicationFiles files,
            CheckpointTransferWorkTicket ticket)
        {
            if (exactRowTicket == null || string.IsNullOrWhiteSpace(catalogRoot) ||
                catalogRoot.Length > 4096 || replicaStoreId == Guid.Empty ||
                localSteamId == 0UL || offer == null || files == null || ticket == null)
                return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.BuildReceiverAckEvidence,
                OwnerTicket = exactRowTicket,
                EntryReadTicket = ticket,
                AckCatalogRoot = catalogRoot,
                EntryStoreId = replicaStoreId,
                AckLocalSteamId = localSteamId,
                AckOffer = offer,
                EntryFiles = files
            });
        }

        /// <summary>
        /// Persists one authenticated replica report on the worker. The caller has
        /// already bound the sender to the report; the owner checks it again.
        /// </summary>
        internal static bool TryQueueHostReplicaAckAccept(ulong authenticatedSteamId,
            CheckpointReplicaAckEvidence evidence, ICheckpointPublicationFiles files,
            CheckpointTransferWorkTicket ticket)
        {
            if (authenticatedSteamId == 0UL || evidence == null || files == null ||
                ticket == null) return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.PersistHostReplicaAck,
                EntryReadTicket = ticket,
                AckAction = HostReplicaAckAction.Accept,
                AckSubjectSteamId = authenticatedSteamId,
                AckEvidence = evidence,
                EntryFiles = files
            });
        }

        /// <summary>
        /// Applies the owner-minted failure operation on the worker. The operation
        /// retains only the exact pending entry incarnations captured at enqueue.
        /// </summary>
        internal static bool TryQueueHostReplicaAckFailure(
            CheckpointReplicaAckOwner.FailureOperation operation,
            ICheckpointPublicationFiles files, CheckpointTransferWorkTicket ticket)
        {
            if (operation == null || files == null || ticket == null)
                return false;
            return TryQueue(new WorkItem
            {
                Kind = CheckpointTransferWorkKind.PersistHostReplicaAck,
                EntryReadTicket = ticket,
                AckAction = HostReplicaAckAction.MarkFailed,
                AckFailureOperation = operation,
                EntryFiles = files
            });
        }

        /// <summary>
        /// Captures the receiver's pre-transfer selection generation before the
        /// request can install or publish the remote head. It is a storage read
        /// and therefore always executes on the checkpoint worker.
        /// </summary>
        internal static bool TryQueueReceivedSelectionBaseline(object exactRowTicket,
            string capturedNativeSaveFolder, Guid campaignId,
            ICheckpointPublicationFiles files, CheckpointTransferWorkTicket ticket)
        {
            if (exactRowTicket == null || string.IsNullOrWhiteSpace(capturedNativeSaveFolder) ||
                capturedNativeSaveFolder.Length > 4096 || campaignId == Guid.Empty ||
                files == null || ticket == null) return false;
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.CaptureReceivedSelectionBaseline,
                OwnerTicket = exactRowTicket,
                EntryReadTicket = ticket,
                NativeSaveFolder = capturedNativeSaveFolder,
                EntryCampaignId = campaignId,
                EntryFiles = files
            };
            return TryQueue(item);
        }

        /// <summary>
        /// Commits the exact typed and agreed received head to the captured
        /// active-selection generation, then materializes its native sibling
        /// files. This method only enqueues; all path resolution and storage
        /// mutation happen on the owned worker.
        /// </summary>
        internal static bool TryQueueReceivedEntryMaterialization(object exactPreparationTicket,
            string capturedNativeSaveFolder, Guid campaignId,
            ActiveCampaignSelectionRecord expectedSelectionRecord,
            CampaignRevisionReference expectedSelectionHead,
            ulong expectedSelectionGeneration, Guid expectedSelectionStoreId,
            CheckpointReplicaInstallReceipt exactPassiveReceipt,
            CampaignRevisionReference exactExpectedReference,
            CheckpointNativeMetadataEvidence exactMetadataEvidence,
            CheckpointNativeMaterializationKind kind,
            ICheckpointPublicationFiles files, CheckpointTransferWorkTicket ticket)
        {
            if (exactPreparationTicket == null ||
                string.IsNullOrWhiteSpace(capturedNativeSaveFolder) ||
                capturedNativeSaveFolder.Length > 4096 || campaignId == Guid.Empty ||
                (expectedSelectionGeneration == 0 && expectedSelectionStoreId != Guid.Empty) ||
                (expectedSelectionGeneration != 0 && expectedSelectionStoreId == Guid.Empty) ||
                (expectedSelectionGeneration == 0 &&
                    (expectedSelectionRecord != null || expectedSelectionHead != null)) ||
                (expectedSelectionGeneration != 0 &&
                    (expectedSelectionRecord == null || expectedSelectionHead == null ||
                     expectedSelectionRecord.Generation != expectedSelectionGeneration ||
                     expectedSelectionRecord.StoreId != expectedSelectionStoreId ||
                     expectedSelectionRecord.CampaignId != campaignId)) ||
                exactPassiveReceipt == null || exactExpectedReference == null ||
                exactExpectedReference.CampaignId != campaignId || exactMetadataEvidence == null ||
                !exactMetadataEvidence.SourceReference.Equals(exactExpectedReference) ||
                exactPassiveReceipt.StoreId == Guid.Empty ||
                !exactPassiveReceipt.Reference.Equals(exactExpectedReference) || files == null ||
                ticket == null || (kind != CheckpointNativeMaterializationKind.Continue &&
                    kind != CheckpointNativeMaterializationKind.Fork)) return false;
            var item = new WorkItem
            {
                Kind = CheckpointTransferWorkKind.MaterializeReceivedEntry,
                OwnerTicket = exactPreparationTicket,
                EntryReadTicket = ticket,
                NativeSaveFolder = capturedNativeSaveFolder,
                EntryCampaignId = campaignId,
                ExpectedSelectionRecord = expectedSelectionRecord,
                ExpectedSelectionGeneration = expectedSelectionGeneration,
                ExpectedSelectionStoreId = expectedSelectionStoreId,
                ExpectedSelectionHead = expectedSelectionHead,
                EntryPassiveReceipt = exactPassiveReceipt,
                EntryExpectedReference = exactExpectedReference,
                EntryMetadataEvidence = exactMetadataEvidence,
                EntryMaterializationKind = kind,
                EntryFiles = files
            };
            return TryQueue(item);
        }

        /// <summary>Queues one exact bounded component read on an owned source.</summary>
        internal static bool TryQueueReceivedEntryComponentRead(object exactOwnerTicket,
            CheckpointTransferWorkTicket ticket,
            ReceivedEntrySnapshotHandle exactSnapshot, int componentIndex)
        {
            if (exactOwnerTicket == null || ticket == null || exactSnapshot == null ||
                componentIndex < 0 || componentIndex >= exactSnapshot.Manifest.ComponentCount)
                return false;
            CheckpointComponentReference component;
            int maxBytes;
            try
            {
                component = exactSnapshot.Manifest.GetComponent(componentIndex);
                maxBytes = componentIndex == 0
                    ? checked((int)CheckpointManifest.MaxNativeDataBytes)
                    : componentIndex == 1
                        ? checked((int)CheckpointManifest.MaxNativeInfoBytes)
                        : componentIndex == 2
                            ? checked((int)CheckpointManifest.MaxNativePositionsBytes)
                            : componentIndex == 3
                                ? checked((int)CheckpointManifest.MaxGrantLedgerBytes)
                                : componentIndex == 4
                                    ? checked((int)CheckpointManifest.MaxMutationReceiptsBytes)
                                    : checked((int)CheckpointManifest.MaxCharacterBytes);
            }
            catch (Exception) { return false; }
            if (component?.Blob == null || component.Blob.ByteLength == 0UL ||
                component.Blob.ByteLength > (ulong)maxBytes ||
                component.Blob.ByteLength > int.MaxValue) return false;
            int reservedBytes = (int)component.Blob.ByteLength;
            lock (gate)
            {
                if (admissionClosed || outstanding >= MaximumOutstandingOperations ||
                    reservedBytes > MaximumOutstandingReceivedEntryBytes -
                        outstandingReceivedEntryBytes || !EnsureWorkerStartedLocked()) return false;
                if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                outstanding++;
                outstandingReceivedEntryBytes = checked(outstandingReceivedEntryBytes + reservedBytes);
                work.Enqueue(new WorkItem
                {
                    Kind = CheckpointTransferWorkKind.ReadReceivedEntryComponent,
                    OwnerTicket = exactOwnerTicket,
                    EntryReadTicket = ticket,
                    EntrySnapshot = exactSnapshot,
                    EntryCleanupSlot = exactSnapshot.CleanupSlot,
                    EntryComponentIndex = componentIndex,
                    ReservedEntryBytes = reservedBytes
                });
            }
            signal.Set();
            return true;
        }

        /// <summary>Releases one exact source only on the worker.</summary>
        internal static bool TryQueueReceivedEntrySnapshotDisposal(
            object exactOwnerTicket, ReceivedEntrySnapshotHandle exactSnapshot)
        {
            if (exactSnapshot == null) return true;
            // The handle itself arbitrates duplicate retire calls. Its reserved
            // slot makes this handoff bounded even after CloseAdmission.
            if (!exactSnapshot.TryBeginDisposal()) return true;
            var cleanup = new Completion
            {
                Kind = CheckpointTransferWorkKind.DisposeReceivedEntrySnapshot,
                OwnerTicket = exactOwnerTicket,
                EntrySnapshot = exactSnapshot,
                EntryCleanupSlot = exactSnapshot.CleanupSlot
            };
            lock (gate)
            {
                if (admissionClosed)
                {
                    EnqueueReceivedEntryCleanupLocked(
                        new DeferredCleanup(cleanup, accounted: false), late: true);
                    if (worker == null) EnsureWorkerStartedLocked();
                }
                else
                {
                    if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                    EnqueueReceivedEntryCleanupLocked(
                        new DeferredCleanup(cleanup, accounted: false), late: false);
                    if (worker == null) EnsureWorkerStartedLocked();
                }
            }
            signal.Set();
            return true;
        }

        internal static bool TryQueueShutdownHostDisposal(
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source,
            HostSourceCursor cursor)
        {
            if (source == null && cursor == null) return true;
            return TryQueueShutdownCleanup(new Completion
            {
                Kind = CheckpointTransferWorkKind.DisposeHostSource,
                Source = source,
                Cursor = cursor
            });
        }

        internal static bool TryQueueShutdownReceiverCleanup(
            CheckpointTransferAttempt attempt,
            CheckpointTransferReservation reservation)
        {
            if (attempt == null) return true;
            return TryQueueShutdownCleanup(new Completion
            {
                Kind = CheckpointTransferWorkKind.CleanupReceiverReservation,
                Attempt = attempt,
                Support = attempt.Support,
                Reservation = reservation
            });
        }

        internal static bool TryDequeueCompletion(out Completion result)
        {
            lock (gate)
            {
                result = completed.Count == 0 ? null : completed.Dequeue();
                if (result == null) return false;
                // Once the main thread owns this result it is no longer a worker
                // completion-cleanup record. If it rejects an unadopted Open,
                // it can enqueue only that snapshot's separately reserved,
                // idempotent owner disposal; the result and disposal are not
                // both re-enqueued as operation work.
                outstanding--;
                outstandingChunkBytes -= result.ReservedChunkBytes;
                if (outstanding < 0 || outstandingChunkBytes < 0)
                    throw new InvalidOperationException("Checkpoint worker accounting underflow.");
            }
            return true;
        }

        private static bool TryQueue(WorkItem item)
        {
            lock (gate)
            {
                if (admissionClosed || outstanding >= MaximumOutstandingOperations)
                    return false;
                int nextChunkBytes;
                try { nextChunkBytes = checked(outstandingChunkBytes + item.ReservedChunkBytes); }
                catch (OverflowException) { return false; }
                if (nextChunkBytes > MaximumOutstandingChunkBytes) return false;
                if (!EnsureWorkerStartedLocked()) return false;
                if (callerThreadId == 0) callerThreadId = Thread.CurrentThread.ManagedThreadId;
                outstanding++;
                outstandingChunkBytes = nextChunkBytes;
                work.Enqueue(item);
            }
            signal.Set();
            return true;
        }

        private static bool TryQueueShutdownCleanup(Completion cleanup)
        {
            if (cleanup == null) return false;
            lock (gate)
            {
                if (admissionClosed)
                {
                    if (!TryQueueLateCleanupLocked(cleanup)) return false;
                }
                else
                {
                    if (shutdownCleanup.Count + receivedEntryCleanup.Count + lateCleanup.Count +
                            (deferredCleanupActive ? 1 : 0) >=
                        MaximumShutdownCleanupOperations) return false;
                    shutdownCleanup.Enqueue(new DeferredCleanup(cleanup, accounted: false));
                }
            }
            signal.Set();
            return true;
        }

        // The closed worker accepts cleanup ownership only. This path never
        // admits storage work; if the old worker has exited, it starts a new
        // background cleanup worker while the same gate protects the handoff.
        private static bool TryQueueLateCleanupLocked(Completion cleanup)
        {
            if (cleanup == null ||
                lateCleanup.Count + (deferredCleanupActive ? 1 : 0) >=
                    MaximumLateCleanupOperations) return false;
            lateCleanup.Enqueue(new DeferredCleanup(cleanup, accounted: false));
            // Preserve the exact resource ownership in the worker queue even if
            // thread creation is temporarily unavailable. A later cleanup
            // handoff or repeated CloseAdmission can retry starting the worker.
            if (worker == null) EnsureWorkerStartedLocked();
            return true;
        }

        private static bool EnsureWorkerStartedLocked()
        {
            if (worker != null) return true;
            try
            {
                var candidate = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "BFTG checkpoint transfer IO"
                };
                worker = candidate;
                candidate.Start();
                return true;
            }
            catch (Exception)
            {
                worker = null;
                return false;
            }
        }

        /// <summary>
        /// Stops accepting new work and transfers all queued results and exact
        /// owner cleanups to the worker. The Unity/main thread never joins,
        /// waits for, or disposes the worker thread or its signal.
        /// </summary>
        internal static void CloseAdmission()
        {
            lock (gate)
            {
                if (!admissionClosed)
                {
                    admissionClosed = true;
                    CancelWorkItem(currentWorkItem);
                    foreach (WorkItem item in work) CancelWorkItem(item);
                    // These already-published results still consume their
                    // outstanding-operation credits until worker cleanup.
                    while (completed.Count != 0)
                        EnqueueLateCompletionLocked(completed.Dequeue(), accounted: true);
                    while (shutdownCleanup.Count != 0)
                        lateCleanup.Enqueue(shutdownCleanup.Dequeue());
                }
                if (worker == null && lateCleanup.Count != 0)
                    EnsureWorkerStartedLocked();
                if (worker == null && (receivedEntryCleanup.Count != 0 ||
                    lateReceivedEntryCleanup.Count != 0)) EnsureWorkerStartedLocked();
            }
            signal.Set();
        }

        private static void CancelWorkItem(WorkItem item)
        {
            if (item == null) return;
            item.HostTicket?.Cancel();
            item.EntryReadTicket?.Cancel();
            item.Attempt?.TryCancel();
        }

        private static void WorkerLoop()
        {
            workerThreadId = Thread.CurrentThread.ManagedThreadId;
            while (true)
            {
                WorkItem item = null;
                DeferredCleanup deferred = null;
                lock (gate)
                {
                    if (work.Count != 0)
                    {
                        item = work.Dequeue();
                        currentWorkItem = item;
                    }
                    else if (receivedEntryCleanup.Count != 0)
                    {
                        deferred = receivedEntryCleanup.Dequeue();
                        deferredCleanupActive = true;
                        activeReceivedEntryCleanupCount++;
                    }
                    else if (admissionClosed && lateReceivedEntryCleanup.Count != 0)
                    {
                        deferred = lateReceivedEntryCleanup.Dequeue();
                        deferredCleanupActive = true;
                        activeReceivedEntryCleanupCount++;
                    }
                    else if (admissionClosed && lateCleanup.Count != 0)
                    {
                        deferred = lateCleanup.Dequeue();
                        deferredCleanupActive = true;
                    }
                    else if (admissionClosed)
                    {
                        currentWorkItem = null;
                        if (ReferenceEquals(worker, Thread.CurrentThread)) worker = null;
                        return;
                    }
                }
                if (deferred != null)
                {
                    try
                    {
                        CleanupLateCompletion(deferred.Completion);
                    }
                    catch (Exception) { }
                    finally
                    {
                        if (deferred.Accounted) CompleteAccounting(deferred.Completion);
                        lock (gate)
                        {
                            if (deferred.Completion?.EntryCleanupSlot != null ||
                                deferred.Completion?.Kind ==
                                    CheckpointTransferWorkKind.DisposeReceivedEntrySnapshot)
                                activeReceivedEntryCleanupCount--;
                            if (activeReceivedEntryCleanupCount < 0)
                                throw new InvalidOperationException(
                                    "Checkpoint entry cleanup activity accounting underflow.");
                            deferredCleanupActive = false;
                        }
                    }
                    continue;
                }
                if (item == null)
                {
                    signal.WaitOne();
                    continue;
                }

                Completion result;
                try { result = Execute(item); }
                catch (Exception)
                {
                    result = new Completion
                    {
                        Kind = item.Kind,
                        TransferId = item.TransferId,
                        OwnerTicket = item.OwnerTicket,
                        HostTicket = item.HostTicket,
                        Target = item.Target,
                        Failure = CheckpointTransferWorkFailure.Storage,
                        Source = item.Kind == CheckpointTransferWorkKind.OpenHostCursor
                            ? null : item.Source,
                        Cursor = item.Cursor,
                        SourceRetention = item.SourceRetention,
                        SourceReference = item.SourceReference,
                        SourceLength = item.SourceLength,
                        Attempt = item.Attempt,
                        Support = item.Support,
                        Reservation = item.Reservation,
                        Offset = item.Offset,
                        ReservedChunkBytes = item.ReservedChunkBytes,
                        EntryReadTicket = item.EntryReadTicket,
                        EntrySnapshot = item.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot
                            ? null : item.EntrySnapshot,
                        EntryCleanupSlot = item.EntryCleanupSlot,
                        EntryComponentIndex = item.EntryComponentIndex,
                        ReservedEntryBytes = item.ReservedEntryBytes,
                        SelectionFailure = ActiveCampaignSelectionFailure.StorageFailure,
                        MaterializationFailure = CheckpointNativeMaterializationFailure.StorageFailure
                    };
                    item.Cursor?.Dispose();
                    item.Cursor = null;
                    item.SourceRetention?.Dispose();
                    item.SourceRetention = null;
                    if (item.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot)
                        item.EntrySnapshot = null;
                }

#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
                try { BeforeCompletionPublishForTest?.Invoke(result); }
                catch (Exception) { }
#endif

#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
                bool queuedForMainThread = false;
#endif
                lock (gate)
                {
                    currentWorkItem = null;
                    if (admissionClosed)
                        EnqueueLateCompletionLocked(result, accounted: true);
                    else
                    {
                        completed.Enqueue(result);
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
                        queuedForMainThread = true;
#endif
                    }
                }
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
                if (queuedForMainThread)
                {
                    try { AfterCompletionEnqueueForTest?.Invoke(result); }
                    catch (Exception) { }
                }
#endif
            }
        }

        private static void CleanupLateCompletion(Completion result)
        {
            if (result == null) return;
            Interlocked.Exchange(ref cleanupThreadId, Thread.CurrentThread.ManagedThreadId);
            result.ReleaseEntryBufferReservation();
            if (result.EntrySnapshot != null)
            {
                try { result.EntrySnapshot.DisposeOnWorker(); }
                catch (Exception) { }
            }
            else result.ReleaseEntryCleanupSlot();
            if (result.Cursor != null)
            {
                try { result.Cursor.Dispose(); }
                catch (Exception) { }
            }
            else
            {
                try { result.SourceRetention?.Dispose(); }
                catch (Exception) { }
            }
            if (result.Source != null &&
                result.Kind != CheckpointTransferWorkKind.OpenHostCursor)
            {
                try { result.Source.Dispose(); }
                catch (Exception) { }
            }

            if (result.Reservation != null)
            {
                SettleOrAbandonExactReservation(result.Reservation);
            }
            else if (result.Attempt != null)
            {
                try { result.Attempt.TryAcknowledgeNoWorker(); }
                catch (Exception) { }
            }
        }

        private static void EnqueueLateCompletionLocked(Completion result, bool accounted)
        {
            var deferred = new DeferredCleanup(result, accounted);
            if (result?.EntryCleanupSlot != null)
            {
                // Worker-published/read results are bounded by outstanding;
                // this exact cleanup record keeps that credit until settled.
                // Main-dequeued results never reach this branch.
                EnqueueReceivedEntryCleanupLocked(deferred, late: true);
                return;
            }
            if (lateCleanup.Count + (deferredCleanupActive ? 1 : 0) >=
                MaximumLateCleanupOperations)
                throw new InvalidOperationException(
                    "Checkpoint worker late-cleanup capacity was exceeded.");
            lateCleanup.Enqueue(deferred);
            if (worker == null) EnsureWorkerStartedLocked();
        }

        private static int ReceivedEntryCleanupRecordCountLocked() =>
            receivedEntryCleanup.Count + lateReceivedEntryCleanup.Count +
            activeReceivedEntryCleanupCount;

        private static void EnqueueReceivedEntryCleanupLocked(
            DeferredCleanup cleanup, bool late)
        {
            if (cleanup == null || cleanup.Completion == null)
                throw new ArgumentNullException(nameof(cleanup));
            if (ReceivedEntryCleanupRecordCountLocked() >=
                MaximumReceivedEntryCleanupRecords)
                throw new InvalidOperationException(
                    "Reserved checkpoint entry cleanup credits were exceeded.");
            if (late) lateReceivedEntryCleanup.Enqueue(cleanup);
            else receivedEntryCleanup.Enqueue(cleanup);
            int current = ReceivedEntryCleanupRecordCountLocked();
            if (current > maximumObservedReceivedEntryCleanupRecordCount)
                maximumObservedReceivedEntryCleanupRecordCount = current;
        }

        private static void CompleteAccounting(Completion result)
        {
            lock (gate)
            {
                if (result == null) return;
                outstanding--;
                outstandingChunkBytes -= result.ReservedChunkBytes;
                if (outstanding < 0 || outstandingChunkBytes < 0)
                    throw new InvalidOperationException("Checkpoint worker accounting underflow.");
            }
        }

        private static Completion Execute(WorkItem item)
        {
            var result = new Completion
            {
                Kind = item.Kind,
                TransferId = item.TransferId,
                OwnerTicket = item.OwnerTicket,
                HostTicket = item.HostTicket,
                Target = item.Target,
                Attempt = item.Attempt,
                Support = item.Support,
                Reservation = item.Reservation,
                Source = item.Kind == CheckpointTransferWorkKind.OpenHostCursor
                    ? null : item.Source,
                Cursor = item.Cursor,
                SourceRetention = item.SourceRetention,
                SourceReference = item.SourceReference,
                SourceLength = item.SourceLength,
                Offset = item.Offset,
                ReservedChunkBytes = item.ReservedChunkBytes,
                EntryReadTicket = item.EntryReadTicket,
                EntrySnapshot = item.EntrySnapshot,
                EntryCleanupSlot = item.EntryCleanupSlot ??
                    item.EntrySnapshot?.CleanupSlot,
                EntryComponentIndex = item.EntryComponentIndex,
                ReservedEntryBytes = item.ReservedEntryBytes,
                SelectionBaseline = item.ExpectedSelectionRecord,
                SelectionBaselinePresent = item.ExpectedSelectionGeneration != 0,
                SelectionBaselineHead = item.ExpectedSelectionHead,
                SelectionPassiveReceipt = item.EntryPassiveReceipt,
                ExpectedSelectionGeneration = item.ExpectedSelectionGeneration,
                ExpectedSelectionStoreId = item.ExpectedSelectionStoreId
            };
            switch (item.Kind)
            {
                case CheckpointTransferWorkKind.PrepareHostSource:
                    ExecuteHostPreparation(item, result);
                    break;
                case CheckpointTransferWorkKind.OpenHostCursor:
                    ExecuteHostCursorOpen(item, result);
                    break;
                case CheckpointTransferWorkKind.ReadHostChunk:
                    ExecuteHostChunkRead(item, result);
                    break;
                case CheckpointTransferWorkKind.DisposeHostSource:
                    Interlocked.Exchange(ref cleanupThreadId, Thread.CurrentThread.ManagedThreadId);
                    item.Cursor?.Dispose();
                    item.SourceRetention?.Dispose();
                    item.Source?.Dispose();
                    break;
                case CheckpointTransferWorkKind.ReserveReceiver:
                    ExecuteReceiverReservation(item, result);
                    break;
                case CheckpointTransferWorkKind.AppendReceiverChunk:
                    ExecuteReceiverAppend(item, result);
                    break;
                case CheckpointTransferWorkKind.InstallReceiverReplica:
                    ExecuteReceiverInstall(item, result);
                    break;
                case CheckpointTransferWorkKind.CleanupReceiverReservation:
                    Interlocked.Exchange(ref cleanupThreadId, Thread.CurrentThread.ManagedThreadId);
                    ExecuteReceiverCleanup(item, result);
                    break;
                case CheckpointTransferWorkKind.OpenReceivedEntrySnapshot:
                    ExecuteReceivedEntrySnapshotOpen(item, result);
                    break;
                case CheckpointTransferWorkKind.ReadReceivedEntryComponent:
                    ExecuteReceivedEntryComponentRead(item, result);
                    break;
                case CheckpointTransferWorkKind.DisposeReceivedEntrySnapshot:
                    Interlocked.Exchange(ref cleanupThreadId, Thread.CurrentThread.ManagedThreadId);
                    item.EntrySnapshot?.DisposeOnWorker();
                    break;
                case CheckpointTransferWorkKind.CaptureReceivedSelectionBaseline:
                    ExecuteReceivedSelectionBaseline(item, result);
                    break;
                case CheckpointTransferWorkKind.MaterializeReceivedEntry:
                    ExecuteReceivedEntryMaterialization(item, result);
                    break;
                case CheckpointTransferWorkKind.BuildReceiverAckEvidence:
                    ExecuteReceiverAckEvidence(item, result);
                    break;
                case CheckpointTransferWorkKind.PersistHostReplicaAck:
                    ExecuteHostReplicaAckPersist(item, result);
                    break;
                default:
                    result.Failure = CheckpointTransferWorkFailure.Storage;
                    break;
            }
            return result;
        }

        private static void ExecuteHostPreparation(WorkItem item, Completion result)
        {
            if (item.HostTicket == null || item.HostTicket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }
            if (!LocalHostNativeReadCoordinator.TryCapturePinnedCheckpointTransferSource(
                    item.Target, out var source, out var selectionFailure,
                    out var supportFailure) || source == null)
            {
                result.Failure = selectionFailure == ActiveCampaignSelectionFailure.GenerationConflict
                    ? CheckpointTransferWorkFailure.SelectionChanged
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }

            bool keepSource = false;
            try
            {
                if (item.HostTicket.IsCancelled)
                {
                    result.Failure = CheckpointTransferWorkFailure.Cancelled;
                    return;
                }
                CampaignRevisionReference reference = source.Reference;
                if (reference == null ||
                    !CheckpointCampaignIdentitySupportCodec.TryDecode(
                        source.GetIdentitySupportBytes(),
                        out CampaignRevisionReference supportReference,
                        out _, out _) || !reference.Equals(supportReference))
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                byte[] witness = source.GetWitnessBytes();
                byte[] support = source.GetIdentitySupportBytes();
                byte[] supportDigest = source.GetIdentitySupportDigest();
                if (witness == null || witness.Length == 0 || support == null ||
                    support.Length == 0 || supportDigest == null ||
                    supportDigest.Length != 32 ||
                    !TryHash(witness, out byte[] witnessDigest))
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                long expectedLength = source.ContainerLength;
                if (expectedLength <= 0 ||
                    (ulong)expectedLength > CheckpointTransferMessageCodec.MaximumContainerBytes)
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                long length = 0;
                using (Stream stream = source.OpenContainerRead())
                {
                    if (stream == null || !stream.CanRead)
                    {
                        result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                        return;
                    }
                    Interlocked.Increment(ref ioOperationCount);
                    if (!CheckpointTransferSequentialReader.TryComputeDigest(stream,
                            expectedLength, item.HostTicket,
                            out result.ContainerDigest, out length, out bool cancelled))
                    {
                        result.Failure = cancelled
                            ? CheckpointTransferWorkFailure.Cancelled
                            : CheckpointTransferWorkFailure.InvalidSource;
                        return;
                    }
                    Interlocked.Add(ref ioBytesRead, length);
                    if (result.ContainerDigest == null || result.ContainerDigest.Length != 32)
                    {
                        result.Failure = CheckpointTransferWorkFailure.Storage;
                        return;
                    }
                    result.ContainerLength = length;
                }

                Stream chunkStream = source.OpenContainerRead();
                if (chunkStream == null || !chunkStream.CanRead)
                {
                    chunkStream?.Dispose();
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                if (item.HostTicket.IsCancelled)
                {
                    chunkStream.Dispose();
                    result.Failure = CheckpointTransferWorkFailure.Cancelled;
                    return;
                }
                if (!source.TryRetain(out LocalHostNativeReadCoordinator
                        .PinnedCheckpointTransferSource.PinnedCheckpointTransferSourceRetention
                        retention))
                {
                    chunkStream.Dispose();
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                result.Cursor = new HostSourceCursor(source, retention, chunkStream,
                    expectedLength);

                if (witnessDigest == null || witnessDigest.Length != 32)
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                result.Reference = reference;
                result.WitnessBytes = witness;
                result.IdentitySupportBytes = support;
                result.IdentitySupportDigest = supportDigest;
                result.Source = source;
                keepSource = true;
            }
            catch (Exception)
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
            }
            finally
            {
                if (!keepSource)
                {
                    if (result.Cursor != null)
                    {
                        try { result.Cursor.Dispose(); }
                        catch (Exception) { }
                        result.Cursor = null;
                    }
                    else
                    {
                        source.Dispose();
                    }
                    result.Source = null;
                }
            }
        }

        private static void ExecuteHostCursorOpen(WorkItem item, Completion result)
        {
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source = item.Source;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                .PinnedCheckpointTransferSourceRetention retention = item.SourceRetention;
            Stream stream = null;
            bool keepOwnership = false;
            try
            {
                if (item.HostTicket == null || item.HostTicket.IsCancelled ||
                    source == null || retention == null)
                {
                    result.Failure = CheckpointTransferWorkFailure.Cancelled;
                    return;
                }
                stream = retention.OpenContainerRead();
                if (stream == null || !stream.CanRead || item.HostTicket.IsCancelled)
                {
                    result.Failure = item.HostTicket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                long length = item.SourceLength;
                if (length <= 0 ||
                    (ulong)length > CheckpointTransferMessageCodec.MaximumContainerBytes)
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                result.Cursor = new HostSourceCursor(source, retention, stream, length);
                stream = null;
                keepOwnership = true;
                item.SourceRetention = null;
                result.Source = source;
                result.ContainerLength = length;
                result.Reference = item.SourceReference;
                if (result.Reference == null)
                {
                    result.Cursor.Dispose();
                    result.Cursor = null;
                    result.Source = null;
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    keepOwnership = true; // cursor already released the retention
                }
            }
            catch (Exception)
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
            }
            finally
            {
                try { stream?.Dispose(); }
                finally
                {
                    if (!keepOwnership)
                    {
                        retention?.Dispose();
                        item.SourceRetention = null;
                    }
                }
            }
        }

        private static void ExecuteHostChunkRead(WorkItem item, Completion result)
        {
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source = item.Source;
            HostSourceCursor cursor = item.Cursor;
            if (item.HostTicket == null || item.HostTicket.IsCancelled ||
                source == null || cursor == null ||
                !ReferenceEquals(cursor.Source, source) || item.Offset < 0)
            {
                result.Failure = item.HostTicket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }
            try
            {
                if (!cursor.ReadChunk(item.Offset, item.HostTicket, out byte[] bytes))
                {
                    result.Failure = item.HostTicket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : cursor.Position != item.Offset
                        ? CheckpointTransferWorkFailure.InvalidOffset
                        : CheckpointTransferWorkFailure.Storage;
                    return;
                }
                result.ChunkBytes = bytes;
                result.Cursor = cursor;
                Interlocked.Increment(ref ioOperationCount);
                Interlocked.Add(ref ioBytesRead, bytes.Length);
            }
            catch (Exception)
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
            }
        }

        private static void ExecuteReceiverReservation(WorkItem item, Completion result)
        {
            if (item.Attempt == null || item.Support == null ||
                !item.Attempt.IsAttemptCurrent ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    item.Support.NativeSaveFolder, out string root))
            {
                result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                item.Attempt?.TryAcknowledgeNoWorker();
                return;
            }
            if (!CheckpointTransferReservationStore.TryReserve(root, item.Attempt,
                    out CheckpointTransferReservation reservation,
                    out CheckpointTransferReservationFailure failure) || reservation == null)
            {
                result.Failure = failure == CheckpointTransferReservationFailure.Cancelled
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.Storage;
                item.Attempt.TryAcknowledgeNoWorker();
                return;
            }
            result.Reservation = reservation;
            if (reservation.Preparation == CheckpointTransferPreparation.ExactInstalled ||
                reservation.Preparation == CheckpointTransferPreparation.RecoveredExactInstall)
            {
                result.InstallReceipt = reservation.CompletedReceipt;
                if (result.InstallReceipt == null || !reservation.TrySettleAfterWorker())
                    result.Failure = CheckpointTransferWorkFailure.Install;
            }
        }

        private static void ExecuteReceiverAppend(WorkItem item, Completion result)
        {
            if (item.Attempt == null || item.Reservation == null || item.Support == null ||
                !item.Attempt.IsAttemptCurrent ||
                !ReferenceEquals(item.Reservation.Attempt, item.Attempt) ||
                !ReferenceEquals(item.Attempt.Support, item.Support) ||
                item.ChunkBytes == null)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }
            if (item.Reservation.Preparation != CheckpointTransferPreparation.Receive)
            {
                result.Failure = CheckpointTransferWorkFailure.InvalidOffset;
                return;
            }
            if (!item.Reservation.Spool.TryAppend(item.Offset, item.ChunkBytes,
                    out long persistedThrough) ||
                persistedThrough != checked(item.Offset + item.ChunkBytes.Length))
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
                return;
            }
            result.PersistedThrough = persistedThrough;
            Interlocked.Increment(ref ioOperationCount);
            Interlocked.Add(ref ioBytesWritten, item.ChunkBytes.Length);
        }

        private static void ExecuteReceiverInstall(WorkItem item, Completion result)
        {
            if (item.Attempt == null || item.Reservation == null || item.Support == null ||
                !item.Attempt.IsAttemptCurrent ||
                !ReferenceEquals(item.Reservation.Attempt, item.Attempt) ||
                !ReferenceEquals(item.Attempt.Support, item.Support))
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }
            if (item.Reservation.Preparation == CheckpointTransferPreparation.ExactInstalled ||
                item.Reservation.Preparation == CheckpointTransferPreparation.RecoveredExactInstall)
            {
                result.InstallReceipt = item.Reservation.CompletedReceipt;
                result.Failure = result.InstallReceipt == null ||
                    !PersistLegacyOrigin(item)
                    ? CheckpointTransferWorkFailure.Install
                    : CheckpointTransferWorkFailure.None;
                item.Reservation.TrySettleAfterWorker();
                return;
            }
            if (!item.Reservation.TryOpenVerifiedContainer(item.Support,
                    out CheckpointStagedCandidate candidate, out _ ) || candidate == null)
            {
                result.Failure = CheckpointTransferWorkFailure.Content;
                SettleOrAbandonExactReservation(item.Reservation);
                return;
            }

            try
            {
                if (!CheckpointReplicaInstallStore.TryInstallReceivedPassiveReplica(
                        item.Reservation.ManagedRoot, item.Reservation, item.Support,
                        candidate, item.Reservation.Files,
                        out CheckpointReplicaInstallReceipt receipt,
                        out CheckpointReplicaInstallFailure failure))
                {
                    result.InstallFailure = failure;
                    result.Failure = CheckpointTransferWorkFailure.Install;
                    return;
                }
                result.InstallReceipt = receipt;
                result.Failure = receipt == null || !PersistLegacyOrigin(item)
                    ? CheckpointTransferWorkFailure.Install
                    : CheckpointTransferWorkFailure.None;
            }
            finally
            {
                try
                {
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
                    BeforeCandidateDisposeForTest?.Invoke(item.TransferId, candidate);
#endif
                    candidate.Dispose();
                }
                finally { SettleOrAbandonExactReservation(item.Reservation); }
            }
        }

        /// <summary>
        /// Keeps one authenticated schema-4 origin frame beside the receiver's
        /// catalog before world entry. The frame remains opaque here; the
        /// world-entry newcomer reader alone decodes it and refuses a campaign,
        /// claim or ancestry mismatch. A missing frame is ordinary. A present
        /// frame that cannot be kept fails the transfer install rather than
        /// letting a known legacy member be treated as a newcomer.
        /// </summary>
        private static bool PersistLegacyOrigin(WorkItem item)
        {
            byte[] origin = item?.Support?.GetLegacyOriginBytes();
            if (origin == null) return true;
            if (item.Reservation == null || item.Support.Reference == null ||
                item.Reservation.Files == null ||
                string.IsNullOrEmpty(item.Reservation.ManagedRoot)) return false;
            return LegacyOriginTransferFile.TryWrite(item.Reservation.ManagedRoot,
                item.Support.Reference.CampaignId, origin, item.Reservation.Files, out _);
        }

        private static void ExecuteReceiverCleanup(WorkItem item, Completion result)
        {
            if (item.Attempt == null) return;
            if (item.Reservation == null)
            {
                item.Attempt.TryAcknowledgeNoWorker();
                return;
            }
            SettleOrAbandonExactReservation(item.Reservation);
            result.Reservation = item.Reservation;
        }

        private static void ExecuteReceivedEntrySnapshotOpen(WorkItem item,
            Completion result)
        {
            CheckpointCommittedSnapshot opened = null;
            CheckpointTransferWorkTicket ticket = item.EntryReadTicket;
            try
            {
                if (ticket == null || ticket.IsCancelled || item.OwnerTicket == null ||
                    item.EntryStoreId == Guid.Empty || item.EntryReference == null ||
                    item.EntryReceipt == null || item.EntrySupport == null ||
                    item.EntryFiles == null ||
                    !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        item.NativeSaveFolder, out string catalogRoot))
                {
                    result.Failure = ticket?.IsCancelled == true
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                    catalogRoot, item.EntryStoreId);
                if (!CheckpointReplicaInstallStore.TryReadInstalledReceiptReadOnly(
                        catalogRoot, item.EntryStoreId, item.EntryReference,
                        item.EntryFiles, out CheckpointReplicaInstallReceipt currentReceipt,
                        out _) || currentReceipt == null ||
                    !ReceivedCheckpointIdentitySupport.BytesEqual(currentReceipt.GetDigest(),
                        item.EntryReceipt.GetDigest()) ||
                    currentReceipt.Record.ContainerLength != item.EntrySupport.ContainerLength ||
                    !ReceivedCheckpointIdentitySupport.BytesEqual(
                        currentReceipt.Record.GetContainerDigest(),
                        item.EntrySupport.GetContainerDigest()) ||
                    !ReceivedCheckpointIdentitySupport.BytesEqual(
                        currentReceipt.Record.GetIdentitySupportDigest(),
                        item.EntrySupport.GetSupportDigest()) ||
                    !ReceivedCheckpointIdentitySupport.BytesEqual(
                        currentReceipt.Record.GetWitnessDigest(),
                        item.EntrySupport.GetWitnessDigest()) || ticket.IsCancelled)
                {
                    result.Failure = ticket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot,
                        item.EntryReference, item.EntryFiles,
                        out opened, out _) || opened == null || ticket.IsCancelled ||
                    !opened.Reference.Equals(item.EntryReference) ||
                    opened.ContainerLength != item.EntrySupport.ContainerLength ||
                    !CheckpointManifestCodec.TryGetReference(opened.Manifest,
                        out CampaignRevisionReference manifestReference, out _) ||
                    !manifestReference.Equals(item.EntryReference) ||
                    !opened.Manifest.Lineage.CampaignId.Equals(
                        item.EntryReference.CampaignId))
                {
                    result.Failure = ticket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }

                CheckpointManifest parentManifest = null;
                if (opened.Manifest.Lineage.Kind != CampaignLineageKind.NewCampaign)
                {
                    CampaignRevisionReference expectedParent = opened.Manifest.Lineage.Parent;
                    if (expectedParent == null ||
                        !opened.TryReadExactParentManifest(expectedParent,
                            out parentManifest) || parentManifest == null || ticket.IsCancelled ||
                        !CheckpointManifestCodec.TryGetReference(parentManifest,
                            out CampaignRevisionReference parentReference, out _) ||
                        !parentReference.Equals(expectedParent))
                    {
                        result.Failure = ticket.IsCancelled
                            ? CheckpointTransferWorkFailure.Cancelled
                            : CheckpointTransferWorkFailure.InvalidSource;
                        return;
                    }
                }

                result.EntrySnapshot = ReceivedEntrySnapshotHandle
                    .TakeWorkerOwnedSnapshot(opened, item.EntryCleanupSlot, parentManifest);
                opened = null;
                result.Reference = item.EntryReference;
                result.SourceLength = item.EntrySupport.ContainerLength;
                result.Failure = CheckpointTransferWorkFailure.None;
                Interlocked.Increment(ref ioOperationCount);
            }
            catch (Exception)
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
            }
            finally
            {
                try { opened?.Dispose(); }
                catch (Exception) { }
            }
        }

        private static void ExecuteReceiverAckEvidence(WorkItem item, Completion result)
        {
            CheckpointTransferWorkTicket ticket = item.EntryReadTicket;
            result.AckBuildFailure = CheckpointReplicaAckFailure.InvalidInput;
            if (ticket == null || ticket.IsCancelled || item.OwnerTicket == null ||
                item.AckOffer == null || item.EntryStoreId == Guid.Empty ||
                item.AckLocalSteamId == 0UL || item.EntryFiles == null ||
                string.IsNullOrWhiteSpace(item.AckCatalogRoot))
            {
                result.Failure = ticket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }
            if (!CheckpointReplicaAckEvidenceBuilder.TryBuild(item.AckCatalogRoot,
                    item.EntryStoreId, item.AckLocalSteamId, item.AckOffer, item.EntryFiles,
                    out CheckpointReplicaAckEvidence evidence,
                    out CheckpointReplicaAckFailure failure) || evidence == null)
            {
                result.AckBuildFailure = failure;
                result.Failure = ticket.IsCancelled
                    ? CheckpointTransferWorkFailure.Cancelled
                    : failure == CheckpointReplicaAckFailure.StorageFailure ||
                      failure == CheckpointReplicaAckFailure.ReceiptUnavailable
                        ? CheckpointTransferWorkFailure.Storage
                        : CheckpointTransferWorkFailure.Content;
                return;
            }
            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }
            result.AckEvidence = evidence;
            result.AckBuildFailure = CheckpointReplicaAckFailure.None;
            result.Failure = CheckpointTransferWorkFailure.None;
        }

        private static void ExecuteHostReplicaAckPersist(WorkItem item, Completion result)
        {
            CheckpointTransferWorkTicket ticket = item.EntryReadTicket;
            result.AckAction = item.AckAction;
            if (ticket == null || ticket.IsCancelled || item.EntryFiles == null)
            {
                result.Failure = ticket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }
            if (item.AckAction == HostReplicaAckAction.Accept)
            {
                if (item.AckEvidence == null || item.AckSubjectSteamId == 0UL)
                {
                    result.Failure = CheckpointTransferWorkFailure.InvalidSource;
                    return;
                }
                result.AckEvidence = item.AckEvidence;
                result.AckAccepted = HostReplicaAckProduction.TryAcceptReport(
                    item.AckSubjectSteamId, item.AckEvidence, item.EntryFiles,
                    out CheckpointReplicaAckOwnerFailure ownerFailure,
                    out CheckpointReplicaAckFailure storeFailure);
                result.AckOwnerFailure = ownerFailure;
                result.AckStoreFailure = storeFailure;
                result.Failure = result.AckAccepted
                    ? CheckpointTransferWorkFailure.None
                    : ownerFailure == CheckpointReplicaAckOwnerFailure.StorageBusy ||
                      ownerFailure == CheckpointReplicaAckOwnerFailure.StorageFailure
                        ? CheckpointTransferWorkFailure.Storage
                        : CheckpointTransferWorkFailure.Content;
                return;
            }
            if (item.AckAction == HostReplicaAckAction.MarkFailed &&
                item.AckFailureOperation != null)
            {
                result.AckMarked = HostReplicaAckProduction.ApplyPeerFailure(
                    item.AckFailureOperation, item.EntryFiles);
                result.Failure = CheckpointTransferWorkFailure.None;
                return;
            }
            result.Failure = CheckpointTransferWorkFailure.InvalidSource;
        }

        private static void ExecuteReceivedSelectionBaseline(WorkItem item,
            Completion result)
        {
            CheckpointTransferWorkTicket ticket = item.EntryReadTicket;
            result.SelectionFailure = ActiveCampaignSelectionFailure.InvalidRoot;
            if (ticket == null || ticket.IsCancelled || item.OwnerTicket == null ||
                item.EntryCampaignId == Guid.Empty || item.EntryFiles == null ||
                string.IsNullOrWhiteSpace(item.NativeSaveFolder) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    item.NativeSaveFolder, out string catalogRoot))
            {
                result.Failure = ticket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }

            ActiveCampaignSelectionRecord captured = null;
            ActiveCampaignSelectionFailure readFailure;
            bool present;
            if (!TryClassifySelectionCatalog(catalogRoot, item.NativeSaveFolder,
                    out bool catalogMissing))
            {
                result.SelectionFailure = ActiveCampaignSelectionFailure.InvalidRoot;
                result.Failure = CheckpointTransferWorkFailure.Storage;
                return;
            }
            if (catalogMissing)
            {
                // A safe, genuinely absent catalog is an empty baseline. This
                // is observation only: later exact CAS still detects any
                // competing selection created after this point.
                present = false;
                readFailure = ActiveCampaignSelectionFailure.Missing;
            }
            else
            {
                present = ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                    item.EntryCampaignId, item.EntryFiles,
                    out captured, out readFailure);
            }
            if (!present && readFailure != ActiveCampaignSelectionFailure.Missing)
            {
                result.SelectionFailure = readFailure;
                result.Failure = CheckpointTransferWorkFailure.Storage;
                return;
            }
            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }

            CampaignRevisionReference capturedHead = null;
            if (present)
            {
                if (captured == null || captured.CampaignId != item.EntryCampaignId ||
                    captured.Generation == 0 || captured.StoreId == Guid.Empty ||
                    !ActiveCampaignSelectionStore.TryAcquireCurrentStoreLease(catalogRoot,
                        item.EntryCampaignId, item.EntryFiles,
                        out ActiveCheckpointStoreLease selected, out readFailure) ||
                    selected == null || selected.SelectionGeneration != captured.Generation ||
                    selected.StoreId != captured.StoreId ||
                    !ActiveCampaignSelectionStore.IsCurrent(catalogRoot, captured,
                        selected.CurrentHead, item.EntryFiles) || ticket.IsCancelled)
                {
                    result.SelectionFailure = readFailure == ActiveCampaignSelectionFailure.None
                        ? ActiveCampaignSelectionFailure.GenerationConflict : readFailure;
                    result.Failure = ticket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.SelectionChanged;
                    return;
                }
                capturedHead = selected.CurrentHead;
            }

            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }
            result.SelectionBaseline = captured;
            result.SelectionBaselinePresent = present;
            result.SelectionBaselineHead = capturedHead;
            result.ExpectedSelectionGeneration = present ? captured.Generation : 0UL;
            result.ExpectedSelectionStoreId = present ? captured.StoreId : Guid.Empty;
            result.ExpectedSelectionHead = capturedHead;
            result.SelectionFailure = present
                ? ActiveCampaignSelectionFailure.None
                : ActiveCampaignSelectionFailure.Missing;
            result.Failure = CheckpointTransferWorkFailure.None;
            Interlocked.Increment(ref ioOperationCount);
        }

        private static bool TryClassifySelectionCatalog(string catalogRoot,
            string nativeSaveFolder, out bool missing)
        {
            missing = false;
            if (string.IsNullOrWhiteSpace(catalogRoot) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out string resolved) ||
                !string.Equals(catalogRoot, resolved, StringComparison.Ordinal))
                return false;

            try
            {
                FileAttributes attributes = File.GetAttributes(catalogRoot);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != FileAttributes.Directory)
                    return false;

                // Close a replacement/reparse race after inspecting the path.
                return CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out resolved) &&
                    string.Equals(catalogRoot, resolved, StringComparison.Ordinal);
            }
            catch (FileNotFoundException)
            {
                return TryConfirmAbsentSafeCatalog(catalogRoot, nativeSaveFolder,
                    out missing);
            }
            catch (DirectoryNotFoundException)
            {
                return TryConfirmAbsentSafeCatalog(catalogRoot, nativeSaveFolder,
                    out missing);
            }
            catch (Exception)
            {
                // Access, sharing, device, and other path errors must never be
                // folded into the absent-selection case.
                return false;
            }
        }

        private static bool TryConfirmAbsentSafeCatalog(string catalogRoot,
            string nativeSaveFolder, out bool missing)
        {
            missing = false;
            if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out string resolved) ||
                !string.Equals(catalogRoot, resolved, StringComparison.Ordinal))
                return false;

            try
            {
                FileAttributes attributes = File.GetAttributes(catalogRoot);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != FileAttributes.Directory)
                    return false;

                return CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out resolved) &&
                    string.Equals(catalogRoot, resolved, StringComparison.Ordinal);
            }
            catch (FileNotFoundException)
            {
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        nativeSaveFolder, out resolved) ||
                    !string.Equals(catalogRoot, resolved, StringComparison.Ordinal))
                    return false;
                missing = true;
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        nativeSaveFolder, out resolved) ||
                    !string.Equals(catalogRoot, resolved, StringComparison.Ordinal))
                    return false;
                missing = true;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ExecuteReceivedEntryMaterialization(WorkItem item,
            Completion result)
        {
            CheckpointTransferWorkTicket ticket = item.EntryReadTicket;
            result.SelectionFailure = ActiveCampaignSelectionFailure.InvalidRecord;
            result.MaterializationFailure = CheckpointNativeMaterializationFailure.InvalidInput;
            if (ticket == null || ticket.IsCancelled || item.OwnerTicket == null ||
                item.EntryCampaignId == Guid.Empty || item.EntryFiles == null ||
                item.EntryPassiveReceipt == null || item.EntryExpectedReference == null ||
                item.EntryMetadataEvidence == null ||
                !item.EntryMetadataEvidence.SourceReference.Equals(item.EntryExpectedReference) ||
                !item.EntryPassiveReceipt.Reference.Equals(item.EntryExpectedReference) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    item.NativeSaveFolder, out string catalogRoot))
            {
                result.Failure = ticket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }

            if (!IsExpectedSelectionStillCaptured(item, catalogRoot,
                    out ActiveCampaignSelectionFailure selectionFailure))
            {
                result.SelectionFailure = selectionFailure;
                result.Failure = selectionFailure == ActiveCampaignSelectionFailure.GenerationConflict ||
                    selectionFailure == ActiveCampaignSelectionFailure.Missing
                    ? CheckpointTransferWorkFailure.SelectionChanged
                    : CheckpointTransferWorkFailure.Storage;
                return;
            }
            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }

#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            try
            {
                BeforeReceivedSelectionCompareExchangeForTest?.Invoke(
                    item.ExpectedSelectionRecord, item.ExpectedSelectionHead);
            }
            catch (Exception)
            {
                result.Failure = CheckpointTransferWorkFailure.Storage;
                result.SelectionFailure = ActiveCampaignSelectionFailure.StorageFailure;
                return;
            }
#endif
            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }

            if (!ActiveCampaignSelectionStore.TryCompareExchangeReceivedSelection(catalogRoot,
                    item.EntryCampaignId, item.ExpectedSelectionRecord,
                    item.ExpectedSelectionHead, item.ExpectedSelectionGeneration,
                    item.ExpectedSelectionStoreId, item.EntryPassiveReceipt,
                    item.EntryFiles, out ActiveCampaignSelectionRecord selected,
                    out ActiveCampaignSelectionStore.ReceivedSelectionTransitionProof
                        transitionProof, out selectionFailure) || selected == null ||
                transitionProof == null || !transitionProof.MatchesCapturedAttempt(
                    item.ExpectedSelectionRecord, item.ExpectedSelectionHead,
                    item.ExpectedSelectionGeneration, item.ExpectedSelectionStoreId,
                    item.EntryPassiveReceipt, selected) ||
                selected.StoreId != item.EntryPassiveReceipt.StoreId ||
                selected.CampaignId != item.EntryCampaignId ||
                !selected.AnchorReference.Equals(item.EntryExpectedReference))
            {
                result.SelectionFailure = selectionFailure;
                result.Failure = selectionFailure == ActiveCampaignSelectionFailure.GenerationConflict ||
                    selectionFailure == ActiveCampaignSelectionFailure.Missing
                    ? CheckpointTransferWorkFailure.SelectionChanged
                    : CheckpointTransferWorkFailure.Storage;
                return;
            }

            // Selection is durable now. Cancellation after this point retires
            // gameplay handoff only; the exact local selection is not rolled back.
            result.MaterializedSelection = selected;
            result.SelectionTransitionProof = transitionProof;
            result.SelectionFailure = ActiveCampaignSelectionFailure.None;
            if (ticket.IsCancelled)
            {
                result.Failure = CheckpointTransferWorkFailure.Cancelled;
                return;
            }

            if (!CheckpointNativeMaterializationStore.TryMaterialize(catalogRoot,
                    item.NativeSaveFolder, item.EntryCampaignId,
                    selected.Generation, selected.StoreId, item.EntryExpectedReference,
                    item.EntryMaterializationKind, item.EntryFiles,
                    item.EntryMetadataEvidence,
                    out CheckpointNativeMaterializationReadReceipt receipt,
                    out CheckpointNativeMaterializationFailure materializationFailure) ||
                receipt == null || ticket.IsCancelled)
            {
                result.MaterializationFailure = materializationFailure;
                result.MaterializationReceipt = receipt;
                result.Failure = ticket.IsCancelled
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.Install;
                return;
            }
            result.MaterializationReceipt = receipt;
            result.MaterializationFailure = CheckpointNativeMaterializationFailure.None;

            // Reopen the persisted siblings and acquire the exact final
            // selection/folder admission on this worker. No lease crosses the
            // main-thread completion boundary.
            CheckpointNativeMaterializationReadSource source = null;
            CheckpointNativeMaterializationFinalAdmissionLease finalLease = null;
            try
            {
                if (!CheckpointNativeMaterializationStore.TryBindNativeReadSource(
                        receipt, item.EntryMetadataEvidence, out source, out materializationFailure) ||
                    source == null || ticket.IsCancelled ||
                    !source.TryAcquireFinalAdmissionLease(item.EntryMetadataEvidence,
                        out finalLease) || finalLease == null || ticket.IsCancelled ||
                    !finalLease.IsCurrent(item.EntryMetadataEvidence) ||
                    !finalLease.IsCustodyCurrent() || ticket.IsCancelled)
                {
                    result.MaterializationFailure = materializationFailure ==
                        CheckpointNativeMaterializationFailure.None
                            ? CheckpointNativeMaterializationFailure.InvalidReceipt
                            : materializationFailure;
                    result.Failure = ticket.IsCancelled
                        ? CheckpointTransferWorkFailure.Cancelled
                        : CheckpointTransferWorkFailure.Install;
                    return;
                }
                result.FinalMaterializationFencePassed = true;
                result.Failure = CheckpointTransferWorkFailure.None;
                Interlocked.Increment(ref ioOperationCount);
            }
            catch (Exception)
            {
                result.MaterializationFailure = CheckpointNativeMaterializationFailure.StorageFailure;
                result.Failure = CheckpointTransferWorkFailure.Storage;
            }
            finally
            {
                try { finalLease?.Dispose(); }
                catch (Exception) { }
                try { source?.Dispose(); }
                catch (Exception) { }
            }
        }

        private static bool IsExpectedSelectionStillCaptured(WorkItem item,
            string catalogRoot, out ActiveCampaignSelectionFailure failure)
        {
            failure = ActiveCampaignSelectionFailure.InvalidRecord;
            bool present = ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                item.EntryCampaignId, item.EntryFiles,
                out ActiveCampaignSelectionRecord current, out failure);
            if (item.ExpectedSelectionGeneration == 0)
            {
                if (!present && failure == ActiveCampaignSelectionFailure.Missing)
                    return true;
                if (present && failure == ActiveCampaignSelectionFailure.None)
                    failure = ActiveCampaignSelectionFailure.GenerationConflict;
                return false;
            }
            if (!present || current == null || item.ExpectedSelectionRecord == null ||
                failure != ActiveCampaignSelectionFailure.None ||
                !item.ExpectedSelectionRecord.ExactlyEquals(current) ||
                current.Generation != item.ExpectedSelectionGeneration ||
                current.StoreId != item.ExpectedSelectionStoreId ||
                item.ExpectedSelectionHead == null)
            {
                if (failure == ActiveCampaignSelectionFailure.None)
                    failure = ActiveCampaignSelectionFailure.GenerationConflict;
                return false;
            }
            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreLease(catalogRoot,
                    item.EntryCampaignId, item.EntryFiles,
                    out ActiveCheckpointStoreLease selected,
                    out ActiveCampaignSelectionFailure acquireFailure) ||
                selected == null || selected.SelectionGeneration != current.Generation ||
                selected.StoreId != current.StoreId ||
                !selected.CurrentHead.Equals(item.ExpectedSelectionHead) ||
                !ActiveCampaignSelectionStore.IsCurrent(catalogRoot, current,
                    item.ExpectedSelectionHead, item.EntryFiles))
            {
                failure = acquireFailure == ActiveCampaignSelectionFailure.None
                    ? ActiveCampaignSelectionFailure.GenerationConflict : acquireFailure;
                return false;
            }
            failure = ActiveCampaignSelectionFailure.None;
            return true;
        }

        private static void ExecuteReceivedEntryComponentRead(WorkItem item,
            Completion result)
        {
            if (item.OwnerTicket == null || item.EntryReadTicket == null ||
                item.EntrySnapshot == null || item.EntryReadTicket.IsCancelled)
            {
                result.Failure = item.EntryReadTicket?.IsCancelled == true
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.InvalidSource;
                return;
            }
            if (!item.EntrySnapshot.TryReadComponent(item.EntryComponentIndex,
                    item.EntryReadTicket, out byte[] bytes) || bytes == null ||
                bytes.Length != item.ReservedEntryBytes ||
                item.EntryReadTicket.IsCancelled)
            {
                result.Failure = item.EntryReadTicket.IsCancelled
                    ? CheckpointTransferWorkFailure.Cancelled
                    : CheckpointTransferWorkFailure.Content;
                return;
            }
            result.EntryComponentBytes = bytes;
            Interlocked.Increment(ref ioOperationCount);
            Interlocked.Add(ref ioBytesRead, bytes.Length);
            result.Failure = CheckpointTransferWorkFailure.None;
        }

        private static void ReleaseReceivedEntryBytes(int bytes)
        {
            lock (gate)
            {
                outstandingReceivedEntryBytes -= bytes;
                if (outstandingReceivedEntryBytes < 0)
                    throw new InvalidOperationException(
                        "Checkpoint entry worker byte accounting underflow.");
            }
        }

        /// <summary>
        /// Retire only this reservation's in-memory worker slot. Before a journal
        /// exists, remove temporary evidence when storage can prove that safe; if
        /// cleanup refuses or throws, settle the exact live attempt while
        /// retaining its durable mapping/stage evidence for recovery. This never
        /// substitutes a successor reservation.
        /// </summary>
        private static bool SettleOrAbandonExactReservation(
            CheckpointTransferReservation reservation)
        {
            if (reservation == null) return true;
            try
            {
                if (reservation.HasBegunJournal)
                    return reservation.TrySettleAfterWorker();
                if (reservation.TryAbandonBeforeJournal()) return true;
                return reservation.TrySettleAfterWorker();
            }
            catch (Exception)
            {
                try { return reservation.TrySettleAfterWorker(); }
                catch (Exception) { return false; }
            }
        }

        private static bool TryHash(byte[] bytes, out byte[] digest)
        {
            digest = null;
            if (bytes == null) return false;
            try
            {
                using (SHA256 sha = SHA256.Create())
                    digest = sha.ComputeHash(bytes);
                return digest != null && digest.Length == 32;
            }
            catch (Exception)
            {
                digest = null;
                return false;
            }
        }
    }
}
