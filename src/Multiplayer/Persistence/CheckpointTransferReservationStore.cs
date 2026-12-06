using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointTransferReservationFailure
    {
        None,
        InvalidAdmission,
        Busy,
        InvalidRoot,
        UnsafeInventory,
        QuotaExceeded,
        CapacityExceeded,
        ConflictingReservation,
        RecoveryRequired,
        StorageFailure,
        Cancelled
    }

    internal enum CheckpointTransferPreparation
    {
        NotPrepared,
        Receive,
        ExactInstalled,
        RecoveredExactInstall
    }

    internal enum CheckpointTransferMappingState : byte
    {
        Receiving = 1,
        JournalIntent = 2,
        Journaled = 3,
        Installed = 4,
        Retryable = 5,
        Uncertain = 6
    }

    /// <summary>
    /// Per-Offer in-memory handle. It contains only the immutable admitted value
    /// and one private cancellation/journal gate; it has no path, StoreId, stream,
    /// or durable reservation authority.
    /// </summary>
    internal sealed class CheckpointTransferAttempt
    {
        private readonly object outcomeGate = new object();
        private bool wasCancelled;
        private bool workerSettled;
        private bool journalStarted;
        private bool completionAccepted;

        internal CheckpointTransferAttempt(ReceivedCheckpointIdentitySupport support,
            Guid attemptId)
        {
            Support = support ?? throw new ArgumentNullException(nameof(support));
            AttemptId = attemptId;
        }

        internal ReceivedCheckpointIdentitySupport Support { get; }
        internal Guid AttemptId { get; }
        internal bool IsAttemptCurrent => CheckpointTransferReservationStore.IsAttemptCurrent(this);
        internal bool HasBegunJournal => CheckpointTransferReservationStore.HasBegunJournal(this);
        internal bool IsCancelled => CheckpointTransferReservationStore.IsCancelled(this);
        internal bool IsSettled => CheckpointTransferReservationStore.IsSettled(this);
        internal bool WasCancelled
        {
            get { lock (outcomeGate) return wasCancelled; }
        }
        internal bool WorkerSettled
        {
            get { lock (outcomeGate) return workerSettled; }
        }
        internal bool CanAcceptCompletion
        {
            get
            {
                lock (outcomeGate)
                    return workerSettled && !wasCancelled && !completionAccepted;
            }
        }

        /// <summary>Retires only this exact Offer attempt; it never touches a successor.</summary>
        internal bool TryCancel() => CheckpointTransferReservationStore.TryCancel(this);

        internal bool TryAcceptCompletion()
            => CheckpointTransferReservationStore.TryAcceptCompletion(this);

        internal bool TryAcknowledgeNoWorker()
            => CheckpointTransferReservationStore.TryAcknowledgeNoWorker(this);

        internal bool TryBeginJournal()
            => CheckpointTransferReservationStore.TryBeginJournal(this);

        internal bool TryMarkCancelled()
        {
            lock (outcomeGate)
            {
                if (completionAccepted) return false;
                wasCancelled = true;
                return true;
            }
        }

        internal void MarkJournalStarted()
        {
            lock (outcomeGate) journalStarted = true;
        }

        internal bool HasJournalStarted
        {
            get { lock (outcomeGate) return journalStarted; }
        }

        internal void MarkWorkerSettled(bool cancelled)
        {
            lock (outcomeGate)
            {
                if (cancelled) wasCancelled = true;
                workerSettled = true;
            }
        }

        internal bool TryClaimCompletion()
        {
            lock (outcomeGate)
            {
                if (!workerSettled || wasCancelled || completionAccepted) return false;
                completionAccepted = true;
                return true;
            }
        }
    }

    /// <summary>
    /// Durable, locally-owned transfer mapping plus the exact live attempt that
    /// created it. This handle is minted only on the storage worker after the
    /// mapping has been durably written and reopened.
    /// </summary>
    internal sealed class CheckpointTransferReservation : ICheckpointReplicaInstallJournalFence
    {
        private CheckpointTransferSpool spool;
        private CheckpointReplicaInstallReceipt completedReceipt;
        private readonly string managedRoot;
        private readonly ICheckpointPublicationFiles files;
        private readonly object appendGate = new object();
        private long completedThrough;

        internal CheckpointTransferReservation(CheckpointTransferAttempt attempt,
            CheckpointTransferMapping mapping, string ownedManagedRoot,
            ICheckpointPublicationFiles ownedFiles)
        {
            Attempt = attempt ?? throw new ArgumentNullException(nameof(attempt));
            Mapping = mapping ?? throw new ArgumentNullException(nameof(mapping));
            managedRoot = ownedManagedRoot ?? throw new ArgumentNullException(nameof(ownedManagedRoot));
            files = ownedFiles ?? throw new ArgumentNullException(nameof(ownedFiles));
        }

        internal CheckpointTransferAttempt Attempt { get; }
        internal Guid StoreId => Mapping.StoreId;
        internal Guid ReservationId => Mapping.ReservationId;
        internal CampaignRevisionReference Reference => Mapping.Reference;
        internal long ContainerLength => Mapping.ContainerLength;
        internal long PersistedThrough
        {
            get { lock (appendGate) return completedThrough; }
        }
        internal CheckpointTransferPreparation Preparation { get; set; }
        internal CheckpointTransferSpool Spool => spool;
        internal CheckpointReplicaInstallReceipt CompletedReceipt => completedReceipt;
        internal bool IsAttemptCurrent => Attempt.IsAttemptCurrent;
        internal bool HasBegunJournal => Attempt.HasBegunJournal;
        bool ICheckpointReplicaInstallJournalFence.IsCurrent =>
            CheckpointTransferReservationStore.IsOwnedReservation(this) && Attempt.IsAttemptCurrent;

        bool ICheckpointReplicaInstallJournalFence.IsOwnedBy(object exactOwner)
            => ReferenceEquals(this, exactOwner) &&
                CheckpointTransferReservationStore.IsOwnedReservation(this);

        bool ICheckpointReplicaInstallJournalFence.TryPrepareJournalIntent(
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
            => CheckpointTransferReservationStore.TryPrepareJournalIntent(this,
                heldCatalogLease, heldStoreLease, stageId);

        bool ICheckpointReplicaInstallJournalFence.TryBeginJournal()
            => CheckpointTransferReservationStore.IsOwnedReservation(this) &&
                CheckpointTransferReservationStore.TryBeginJournal(Attempt);

        bool ICheckpointReplicaInstallJournalFence.TryAbortJournalIntent(
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
            => CheckpointTransferReservationStore.TryAbortJournalIntent(this,
                heldCatalogLease, heldStoreLease, stageId);

        bool ICheckpointReplicaInstallJournalFence.TryMarkJournaled(
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
            => CheckpointTransferReservationStore.TryMarkJournaled(this,
                heldCatalogLease, heldStoreLease, stageId);

        bool ICheckpointReplicaInstallJournalFence.TryMarkInstalled(
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease,
            CheckpointReplicaInstallReceipt receipt)
            => CheckpointTransferReservationStore.TryMarkInstalled(this,
                heldCatalogLease, heldStoreLease, receipt);

        internal CheckpointTransferMapping Mapping { get; set; }
        internal string ManagedRoot => managedRoot;
        internal ICheckpointPublicationFiles Files => files;

        internal void SetSpool(CheckpointTransferSpool ownedSpool)
            => spool = ownedSpool;

        internal void SetCompletedReceipt(CheckpointReplicaInstallReceipt ownedReceipt)
            => completedReceipt = ownedReceipt;

        internal bool TryAdvancePersistedThrough(long expectedOffset, long writtenThrough)
        {
            lock (appendGate)
            {
                if (completedThrough != expectedOffset || writtenThrough <= expectedOffset ||
                    writtenThrough > ContainerLength) return false;
                completedThrough = writtenThrough;
                return true;
            }
        }

        internal bool TrySettleAfterWorker()
            => CheckpointTransferReservationStore.TrySettleAfterWorker(this);

        internal bool TryAbandonBeforeJournal()
            => CheckpointTransferReservationStore.TryAbandonBeforeJournal(this);

        internal bool TryOpenVerifiedContainer(
            ReceivedCheckpointIdentitySupport support,
            out CheckpointStagedCandidate candidate,
            out CheckpointStagingFailure failure)
        {
            candidate = null;
            if (Preparation != CheckpointTransferPreparation.Receive || spool == null ||
                !ReferenceEquals(Attempt.Support, support) || !IsAttemptCurrent)
            {
                failure = CheckpointStagingFailure.InvalidReference;
                return false;
            }
            return spool.TryOpenVerifiedContainer(support, out candidate, out failure);
        }
    }

    internal sealed class CheckpointTransferMapping
    {
        private readonly byte[] fingerprint;
        private readonly byte[] containerDigest;
        private readonly byte[] witnessDigest;
        private readonly byte[] supportDigest;

        internal CheckpointTransferMapping(Guid reservationId, Guid storeId,
            CampaignRevisionReference reference, long containerLength,
            byte[] ownedFingerprint, byte[] ownedContainerDigest,
            byte[] ownedWitnessDigest, byte[] ownedSupportDigest,
            uint generation, CheckpointTransferMappingState state,
            Guid stageId, long outstandingGrowthBytes)
        {
            ReservationId = reservationId;
            StoreId = storeId;
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            ContainerLength = containerLength;
            fingerprint = (byte[])ownedFingerprint.Clone();
            containerDigest = (byte[])ownedContainerDigest.Clone();
            witnessDigest = (byte[])ownedWitnessDigest.Clone();
            supportDigest = (byte[])ownedSupportDigest.Clone();
            Generation = generation;
            State = state;
            StageId = stageId;
            OutstandingGrowthBytes = outstandingGrowthBytes;
        }

        internal Guid ReservationId { get; }
        internal Guid StoreId { get; }
        internal CampaignRevisionReference Reference { get; }
        internal long ContainerLength { get; }
        internal uint Generation { get; }
        internal CheckpointTransferMappingState State { get; }
        internal Guid StageId { get; }
        internal long OutstandingGrowthBytes { get; }
        internal byte[] GetFingerprint() => (byte[])fingerprint.Clone();
        internal byte[] GetContainerDigest() => (byte[])containerDigest.Clone();
        internal byte[] GetWitnessDigest() => (byte[])witnessDigest.Clone();
        internal byte[] GetSupportDigest() => (byte[])supportDigest.Clone();

        internal bool Matches(ReceivedCheckpointIdentitySupport support)
            => support != null && Reference.Equals(support.Reference) &&
                ContainerLength == support.ContainerLength &&
                CheckpointTransferReservationStore.BytesEqual(fingerprint,
                    support.GetFingerprint()) &&
                CheckpointTransferReservationStore.BytesEqual(containerDigest,
                    support.GetContainerDigest()) &&
                CheckpointTransferReservationStore.BytesEqual(witnessDigest,
                    support.GetWitnessDigest()) &&
                CheckpointTransferReservationStore.BytesEqual(supportDigest,
                    support.GetSupportDigest());

        internal CheckpointTransferMapping With(CheckpointTransferMappingState state,
            Guid stageId, long outstandingGrowthBytes)
        {
            if (Generation == uint.MaxValue) return null;
            return new CheckpointTransferMapping(ReservationId, StoreId, Reference,
                ContainerLength, fingerprint, containerDigest, witnessDigest,
                supportDigest, Generation + 1, state, stageId, outstandingGrowthBytes);
        }
    }

    /// <summary>
    /// Bounded durable identity map and quota owner for received checkpoint
    /// transfers. The map key is content identity, never a peer path, StoreId,
    /// TransferId, session, or attempt nonce supplied by the wire.
    /// </summary>
    internal static class CheckpointTransferReservationStore
    {
        internal const long MaximumContainerBytes = 1073750023L;
        internal const long MetadataAllowanceBytes = 16777216L;
        internal const long AdmissionQuotaBytes = 17179869184L;
        internal const int MaximumDurableMappings = 64;
        internal const int NewEntriesPerReservation = 1024;
        internal const int MaximumInventoryEntries = 65536;
        internal const int MaximumInventoryDepth = 16;
        internal const int MaximumManagedStoreDirectories = 1024;
        internal const int MaximumStoresPerCampaign = 9;
        internal const int MaximumMappingBytes = 32 * 1024;
        internal const int MaximumLiveMappingVersions = 4;
        internal const int MaximumInboundOrUnresolved = 1;
        internal const int MaximumHeavyIoJobs = 1;
        internal const string ManagedDirectoryName = ".checkpoint-transfers";

        private const string MappingDirectoryName = "mappings";
        private const string SpoolDirectoryName = "spools";
        private const string MappingExtension = ".map";
        private const string MappingNextExtension = ".next";
        private const string SpoolExtension = ".gkcp";
        private static readonly byte[] MappingMagic = { (byte)'G', (byte)'K', (byte)'C', (byte)'T' };
        private const byte MappingVersion = 1;
        private const int DigestBytes = 32;
        private static readonly object AttemptGate = new object();
        private static CheckpointTransferAttempt activeAttempt;
        private static CheckpointTransferReservation activeReservation;
        private static bool activeCancelled;
        private static bool activeJournalStarted;
        private static bool activeSettled;
        private static long catalogInventoryScanCount;
        private static long durableMappingInventoryReadCount;

        // Read-only counters let bounded-spool regression tests prove that an
        // append does not trigger a catalog scan or durable mapping inventory
        // pass. They grant no transfer authority and are not resettable.
        internal static long CatalogInventoryScanCount
            => Interlocked.Read(ref catalogInventoryScanCount);
        internal static long DurableMappingInventoryReadCount
            => Interlocked.Read(ref durableMappingInventoryReadCount);

        internal static bool TryCalculateFreshGrowth(long containerLength, out long growth)
            => TryCalculateGrowth(containerLength, 3, out growth);

        internal static bool TryCalculateRecoveryGrowth(long containerLength, out long growth)
            => TryCalculateGrowth(containerLength, 2, out growth);

        internal static bool TryCalculateReceiptReopenGrowth(long containerLength,
            out long growth) => TryCalculateGrowth(containerLength, 1, out growth);

        private static bool TryCalculateGrowth(long containerLength, int copies,
            out long growth)
        {
            growth = 0;
            if (containerLength <= 0 || containerLength > MaximumContainerBytes ||
                copies < 1 || copies > 3) return false;
            try
            {
                growth = checked(checked(containerLength * copies) + MetadataAllowanceBytes);
                return true;
            }
            catch (OverflowException)
            {
                growth = 0;
                return false;
            }
        }

        internal static bool TryCheckQuota(long existingBytes, long outstandingGrowth,
            long requestedGrowth)
        {
            if (existingBytes < 0 || outstandingGrowth < 0 || requestedGrowth < 0)
                return false;
            try
            {
                long charged = checked(checked(existingBytes + outstandingGrowth) + requestedGrowth);
                return charged <= AdmissionQuotaBytes;
            }
            catch (OverflowException) { return false; }
        }

        internal static bool TryCheckEntryBudget(int existingEntries)
        {
            if (existingEntries < 0) return false;
            try { return checked(existingEntries + NewEntriesPerReservation) <= MaximumInventoryEntries; }
            catch (OverflowException) { return false; }
        }

        internal static bool TryCheckMappingBudget(int existingMappings)
            => existingMappings >= 0 && existingMappings < MaximumDurableMappings;

        internal static bool TryScanCatalogForInstall(string managedRoot,
            out long byteCount, out int entryCount)
        {
            byteCount = 0;
            entryCount = 0;
            if (!CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                if (!TryScanCatalog(managedRoot, lease,
                        out InventorySnapshot inventory)) return false;
                byteCount = inventory.ByteCount;
                entryCount = inventory.EntryCount;
                return true;
            }
        }

        internal static bool TryScanCatalogForInstall(string managedRoot,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid storeId,
            out long byteCount, out int entryCount)
        {
            byteCount = 0;
            entryCount = 0;
            string storeRoot = storeId == Guid.Empty ? null : StoreRoot(managedRoot, storeId);
            if (heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                !TryScanCatalog(managedRoot, heldCatalogLease,
                    out InventorySnapshot inventory, heldStoreLease, storeRoot)) return false;
            byteCount = inventory.ByteCount;
            entryCount = inventory.EntryCount;
            return true;
        }

        internal static bool TryReadMappingsForInstall(string managedRoot,
            ICheckpointPublicationFiles files,
            out List<CheckpointTransferMapping> mappings)
            => TryReadMappings(managedRoot, files, out mappings);

        internal static bool TryFindReservationForInstall(
            List<CheckpointTransferMapping> mappings, Guid reservationId,
            out CheckpointTransferMapping mapping)
            => TryFindReservation(mappings, reservationId, out mapping);

        internal static bool TrySumOutstandingGrowthForInstall(
            List<CheckpointTransferMapping> mappings, out long growth)
            => TrySumOutstandingGrowth(mappings, out growth);

        internal static bool SameMappingForInstall(CheckpointTransferMapping left,
            CheckpointTransferMapping right) => SameMapping(left, right);

        internal static bool TryCreateAttempt(ReceivedCheckpointIdentitySupport support,
            out CheckpointTransferAttempt attempt)
        {
            attempt = null;
            if (support == null || support.Reference == null || support.TransferId == Guid.Empty)
                return false;
            lock (AttemptGate)
            {
                if (activeAttempt != null && !activeSettled) return false;
                attempt = new CheckpointTransferAttempt(support, Guid.NewGuid());
                activeAttempt = attempt;
                activeReservation = null;
                activeCancelled = false;
                activeJournalStarted = false;
                activeSettled = false;
                return true;
            }
        }

        internal static bool IsAttemptCurrent(CheckpointTransferAttempt attempt)
        {
            lock (AttemptGate)
                return attempt != null && ReferenceEquals(activeAttempt, attempt) &&
                    !activeCancelled && !activeSettled;
        }

        internal static bool IsCancelled(CheckpointTransferAttempt attempt)
        {
            return attempt == null || attempt.WasCancelled;
        }

        internal static bool HasBegunJournal(CheckpointTransferAttempt attempt)
        {
            return attempt != null && attempt.HasJournalStarted;
        }

        internal static bool IsSettled(CheckpointTransferAttempt attempt)
        {
            return attempt == null || attempt.WorkerSettled;
        }

        internal static bool TryCancel(CheckpointTransferAttempt attempt)
        {
            lock (AttemptGate)
            {
                if (attempt == null) return false;
                if (ReferenceEquals(activeAttempt, attempt) && !activeSettled)
                {
                    if (!attempt.TryMarkCancelled()) return false;
                    activeCancelled = true;
                    return true;
                }
                // A late cancellation only suppresses this old attempt's pending
                // completion. It cannot mutate the active successor's gate.
                return attempt.WorkerSettled && attempt.TryMarkCancelled();
            }
        }

        internal static bool CanAcceptCompletion(CheckpointTransferAttempt attempt)
            => attempt != null && attempt.CanAcceptCompletion;

        internal static bool TryAcceptCompletion(CheckpointTransferAttempt attempt)
            => attempt != null && attempt.TryClaimCompletion();

        internal static bool TryBeginJournal(CheckpointTransferAttempt attempt)
        {
            lock (AttemptGate)
            {
                if (attempt == null || !ReferenceEquals(activeAttempt, attempt) ||
                    activeCancelled || activeSettled || activeJournalStarted) return false;
                activeJournalStarted = true;
                attempt.MarkJournalStarted();
                return true;
            }
        }

        internal static bool TryAcknowledgeNoWorker(CheckpointTransferAttempt attempt)
        {
            lock (AttemptGate)
            {
                if (attempt == null || !ReferenceEquals(activeAttempt, attempt) ||
                    activeReservation != null || activeJournalStarted || activeSettled) return false;
                attempt.TryMarkCancelled();
                attempt.MarkWorkerSettled(cancelled: true);
                activeCancelled = true;
                activeSettled = true;
                activeAttempt = null;
                activeReservation = null;
                return true;
            }
        }

        internal static bool TryActivateRecoveredReservation(
            CheckpointTransferReservation reservation)
        {
            lock (AttemptGate)
            {
                if (reservation == null || activeReservation != null || activeSettled ||
                    activeCancelled || !ReferenceEquals(activeAttempt, reservation.Attempt))
                    return false;
                activeReservation = reservation;
                return true;
            }
        }

        private static bool TrySettle(CheckpointTransferAttempt attempt)
        {
            lock (AttemptGate)
            {
                if (attempt == null || !ReferenceEquals(activeAttempt, attempt) || activeSettled)
                    return false;
                attempt.MarkWorkerSettled(activeCancelled);
                activeSettled = true;
                activeAttempt = null;
                activeReservation = null;
                return true;
            }
        }

        internal static bool TrySettleAfterWorker(CheckpointTransferReservation reservation)
        {
            lock (AttemptGate)
            {
                if (reservation == null || !ReferenceEquals(activeReservation, reservation) ||
                    !ReferenceEquals(activeAttempt, reservation.Attempt) || activeSettled)
                    return false;
                reservation.Attempt.MarkWorkerSettled(activeCancelled);
                activeSettled = true;
                activeAttempt = null;
                activeReservation = null;
                return true;
            }
        }

        internal static bool IsOwnedReservation(CheckpointTransferReservation reservation)
        {
            lock (AttemptGate)
                return reservation != null && ReferenceEquals(activeReservation, reservation) &&
                    ReferenceEquals(activeAttempt, reservation.Attempt) && !activeSettled;
        }

        internal static bool IsOwnedSpool(CheckpointTransferSpool spool)
        {
            lock (AttemptGate)
                return spool != null && activeReservation != null &&
                    ReferenceEquals(activeReservation.Spool, spool) &&
                    ReferenceEquals(activeAttempt, activeReservation.Attempt) && !activeSettled;
        }

        internal static bool TryAppend(CheckpointTransferReservation reservation,
            CheckpointTransferSpool spool, long offset, byte[] bytes,
            out long completedThrough)
        {
            completedThrough = 0;
            if (offset < 0 || !IsOwnedReservation(reservation) || spool == null || bytes == null ||
                bytes.Length == 0 || bytes.Length > CheckpointTransferSpool.MaximumAppendBytes ||
                !ReferenceEquals(reservation.Spool, spool) ||
                !ReferenceEquals(reservation.Attempt.Support, spool.AttemptSupport) ||
                !reservation.IsAttemptCurrent || reservation.HasBegunJournal ||
                offset != reservation.PersistedThrough ||
                offset > reservation.ContainerLength - bytes.Length ||
                !spool.TryGetLength(out long currentLength) || currentLength != offset)
                return false;

            if (!spool.TryWriteAppend(offset, bytes, out long through) ||
                through != checked(offset + bytes.Length) ||
                through > reservation.ContainerLength ||
                !IsOwnedReservation(reservation) || !reservation.IsAttemptCurrent ||
                reservation.HasBegunJournal ||
                !reservation.TryAdvancePersistedThrough(offset, through)) return false;
            completedThrough = through;
            return true;
        }

        internal static bool TryAbandonBeforeJournal(
            CheckpointTransferReservation reservation)
        {
            if (!IsOwnedReservation(reservation) || reservation.HasBegunJournal ||
                reservation.Spool == null ||
                !TryResolveAdmissionRoot(reservation.Spool.ManagedRoot,
                    reservation.Attempt.Support, reservation.Files, out string managedRoot) ||
                !SamePath(managedRoot, reservation.Spool.ManagedRoot) ||
                !CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease lease, out _)) return false;
            using (lease)
            {
                if (!IsOwnedReservation(reservation) || reservation.HasBegunJournal ||
                    !TryReadMappings(managedRoot, reservation.Spool.Files,
                        out List<CheckpointTransferMapping> mappings) ||
                    !TryFindReservation(mappings, reservation.ReservationId,
                        out CheckpointTransferMapping mapping) ||
                    !mapping.Matches(reservation.Attempt.Support) ||
                    !TryCanRestartPreJournal(managedRoot, mapping, reservation.Spool.Files))
                    return false;
                string spoolPath = SpoolPath(Path.Combine(TransferRoot(managedRoot),
                    SpoolDirectoryName), mapping.ReservationId);
                if (!reservation.Spool.IsExactPath(spoolPath) ||
                    !TryDeleteExactPreJournalSpool(managedRoot, mapping,
                        spoolPath, reservation.Spool.Files)) return false;
                if (TrySetMapping(managedRoot,
                        Path.Combine(TransferRoot(managedRoot), MappingDirectoryName),
                        mapping, CheckpointTransferMappingState.Retryable,
                        Guid.Empty, 0, reservation.Spool.Files,
                        lease, out CheckpointTransferMapping retryable))
                    reservation.Mapping = retryable;
                return TrySettleAfterWorker(reservation);
            }
        }

        internal static bool TryPrepareJournalIntent(
            CheckpointTransferReservation reservation,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
        {
            string storeRoot = reservation == null ? null :
                StoreRoot(reservation.ManagedRoot, reservation.StoreId);
            if (!IsOwnedReservation(reservation) || !reservation.IsAttemptCurrent ||
                reservation.HasBegunJournal || reservation.Preparation != CheckpointTransferPreparation.Receive ||
                reservation.Spool == null || stageId == Guid.Empty ||
                heldCatalogLease == null || !heldCatalogLease.IsHeldFor(reservation.ManagedRoot) ||
                heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                !TryScanCatalog(reservation.ManagedRoot, heldCatalogLease,
                    out InventorySnapshot inventory, heldStoreLease, storeRoot) ||
                !TryReadMappings(reservation.ManagedRoot, reservation.Files,
                    out List<CheckpointTransferMapping> mappings) ||
                !TryFindReservation(mappings, reservation.ReservationId,
                    out CheckpointTransferMapping current) ||
                !SameMapping(current, reservation.Mapping) ||
                current.State != CheckpointTransferMappingState.Receiving ||
                current.StageId != Guid.Empty || !current.Matches(reservation.Attempt.Support) ||
                !reservation.Spool.TryGetLength(out long spoolLength) ||
                spoolLength != current.ContainerLength ||
                reservation.PersistedThrough != current.ContainerLength ||
                !TryCalculateFreshGrowth(current.ContainerLength, out long fullGrowth) ||
                current.OutstandingGrowthBytes != fullGrowth ||
                !TryCalculateRecoveryGrowth(current.ContainerLength, out long recoveryGrowth) ||
                !TrySumOutstandingGrowth(mappings, out long outstanding) ||
                outstanding < current.OutstandingGrowthBytes ||
                !TryCheckQuota(inventory.ByteCount,
                    outstanding - current.OutstandingGrowthBytes, recoveryGrowth) ||
                !TryCheckEntryBudget(inventory.EntryCount))
                return false;
            if (!TrySetMapping(reservation.ManagedRoot,
                    Path.Combine(TransferRoot(reservation.ManagedRoot), MappingDirectoryName),
                    current, CheckpointTransferMappingState.JournalIntent,
                    stageId, recoveryGrowth, reservation.Files,
                    heldCatalogLease, out CheckpointTransferMapping intent,
                    heldStoreLease)) return false;
            reservation.Mapping = intent;
            return IsOwnedReservation(reservation) && !reservation.HasBegunJournal;
        }

        internal static bool TryAbortJournalIntent(
            CheckpointTransferReservation reservation,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
        {
            string storeRoot = reservation == null ? null :
                StoreRoot(reservation.ManagedRoot, reservation.StoreId);
            if (!IsOwnedReservation(reservation) || reservation.HasBegunJournal ||
                reservation.Spool == null || stageId == Guid.Empty ||
                heldCatalogLease == null || !heldCatalogLease.IsHeldFor(reservation.ManagedRoot) ||
                heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                !TryReadMappings(reservation.ManagedRoot, reservation.Files,
                    out List<CheckpointTransferMapping> mappings) ||
                !TryFindReservation(mappings, reservation.ReservationId,
                    out CheckpointTransferMapping current) ||
                !current.Matches(reservation.Attempt.Support) ||
                current.State != CheckpointTransferMappingState.JournalIntent ||
                current.StageId != stageId ||
                EntryExists(reservation.Files,
                    CheckpointReplicaInstallStore.JournalPath(StoreRoot(
                        reservation.ManagedRoot, reservation.StoreId)))) return false;
            if (!TryCanRestartPreJournal(reservation.ManagedRoot, current,
                    reservation.Files)) return false;
            if (EntryExists(reservation.Files,
                    CheckpointStagingStore.StagePath(storeRoot, stageId))) return false;
            if (!TryCalculateFreshGrowth(current.ContainerLength, out long freshGrowth))
                return false;
            CheckpointTransferMapping receiving = current.With(
                CheckpointTransferMappingState.Receiving, Guid.Empty, freshGrowth);
            if (receiving == null || !TryPersistMapping(Path.Combine(
                    TransferRoot(reservation.ManagedRoot), MappingDirectoryName),
                    receiving, reservation.Files)) return false;
            reservation.Mapping = receiving;
            return true;
        }

        internal static bool TryMarkJournaled(
            CheckpointTransferReservation reservation,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId)
        {
            string storeRoot = reservation == null ? null :
                StoreRoot(reservation.ManagedRoot, reservation.StoreId);
            if (!IsOwnedReservation(reservation) || !reservation.HasBegunJournal ||
                stageId == Guid.Empty ||
                heldCatalogLease == null || !heldCatalogLease.IsHeldFor(reservation.ManagedRoot) ||
                heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                !TryReadMappings(reservation.ManagedRoot, reservation.Files,
                    out List<CheckpointTransferMapping> mappings) ||
                !TryFindReservation(mappings, reservation.ReservationId,
                    out CheckpointTransferMapping current) ||
                !current.Matches(reservation.Attempt.Support) ||
                current.State != CheckpointTransferMappingState.JournalIntent ||
                current.StageId != stageId ||
                !TryReadExactOwnedJournal(reservation, current,
                    out CheckpointReplicaInstallJournal journal)) return false;
            if (!TrySetMapping(reservation.ManagedRoot,
                    Path.Combine(TransferRoot(reservation.ManagedRoot), MappingDirectoryName),
                    current, CheckpointTransferMappingState.Journaled,
                    stageId, current.OutstandingGrowthBytes, reservation.Files,
                    heldCatalogLease, out CheckpointTransferMapping journaled,
                    heldStoreLease)) return false;
            reservation.Mapping = journaled;
            return true;
        }

        internal static bool TryMarkInstalled(
            CheckpointTransferReservation reservation,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease,
            CheckpointReplicaInstallReceipt receipt)
        {
            string storeRoot = reservation == null ? null :
                StoreRoot(reservation.ManagedRoot, reservation.StoreId);
            if (!IsOwnedReservation(reservation) || !reservation.HasBegunJournal ||
                receipt == null || heldCatalogLease == null ||
                !heldCatalogLease.IsHeldFor(reservation.ManagedRoot) ||
                heldStoreLease == null || !heldStoreLease.IsHeldFor(storeRoot) ||
                receipt.StoreId != reservation.StoreId || receipt.Record == null ||
                !receipt.Record.Reference.Equals(reservation.Reference) ||
                receipt.Record.ContainerLength != reservation.ContainerLength ||
                !BytesEqual(receipt.Record.GetContainerDigest(),
                    reservation.Attempt.Support.GetContainerDigest()) ||
                !BytesEqual(receipt.Record.GetWitnessDigest(),
                    reservation.Attempt.Support.GetWitnessDigest()) ||
                !BytesEqual(receipt.Record.GetIdentitySupportDigest(),
                    reservation.Attempt.Support.GetSupportDigest()) ||
                !TryReadMappings(reservation.ManagedRoot, reservation.Files,
                    out List<CheckpointTransferMapping> mappings) ||
                !TryFindReservation(mappings, reservation.ReservationId,
                    out CheckpointTransferMapping current) ||
                !current.Matches(reservation.Attempt.Support) ||
                (current.State != CheckpointTransferMappingState.Journaled &&
                    current.State != CheckpointTransferMappingState.JournalIntent &&
                    current.State != CheckpointTransferMappingState.Uncertain) ||
                current.StageId == Guid.Empty ||
                !TryReadExactRetiredJournal(reservation, current)) return false;
            if (!TrySetMapping(reservation.ManagedRoot,
                    Path.Combine(TransferRoot(reservation.ManagedRoot), MappingDirectoryName),
                    current, CheckpointTransferMappingState.Installed,
                    current.StageId, 0, reservation.Files,
                    heldCatalogLease, out CheckpointTransferMapping installed,
                    heldStoreLease)) return false;
            reservation.Mapping = installed;
            reservation.Preparation = CheckpointTransferPreparation.ExactInstalled;
            reservation.SetCompletedReceipt(receipt);
            return true;
        }

        private static bool TryReadExactOwnedJournal(
            CheckpointTransferReservation reservation,
            CheckpointTransferMapping mapping,
            out CheckpointReplicaInstallJournal journal)
        {
            journal = null;
            string path = CheckpointReplicaInstallStore.JournalPath(
                StoreRoot(reservation.ManagedRoot, reservation.StoreId));
            if (!TryReadBounded(reservation.Files, path,
                    CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                    out byte[] bytes) ||
                !CheckpointReplicaInstallJournalCodec.TryDecode(bytes,
                    out CheckpointReplicaInstallJournal decoded, out _) ||
                decoded.StoreId != mapping.StoreId || decoded.OperationId == Guid.Empty ||
                decoded.StageId != mapping.StageId || decoded.Reference == null ||
                !decoded.Reference.Equals(mapping.Reference) || decoded.ExpectedPriorHead != null ||
                decoded.GetCatchUpEvidenceBytes() != null ||
                !BytesEqual(decoded.GetWitnessBytes(),
                    reservation.Attempt.Support.GetEncodedWitness()) ||
                !BytesEqual(decoded.GetIdentitySupportBytes(),
                    reservation.Attempt.Support.GetEncodedSupport()) ||
                !CheckpointReplicaInstallJournalCodec.TryEncode(decoded,
                    out byte[] canonical) || !BytesEqual(bytes, canonical)) return false;
            journal = decoded;
            return true;
        }

        private static bool TryReadExactRetiredJournal(
            CheckpointTransferReservation reservation,
            CheckpointTransferMapping mapping)
        {
            string storeRoot = StoreRoot(reservation.ManagedRoot, reservation.StoreId);
            string activePath = CheckpointReplicaInstallStore.JournalPath(storeRoot);
            string retiredPath = CheckpointReplicaInstallStore.RetiredJournalPath(storeRoot);
            if (EntryExists(reservation.Files, activePath) ||
                !TryReadBounded(reservation.Files, retiredPath,
                    CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                    out byte[] bytes) ||
                !CheckpointReplicaInstallJournalCodec.TryDecode(bytes,
                    out CheckpointReplicaInstallJournal journal, out _) ||
                journal.StoreId != mapping.StoreId || journal.OperationId == Guid.Empty ||
                journal.StageId != mapping.StageId || journal.Reference == null ||
                !journal.Reference.Equals(mapping.Reference) || journal.ExpectedPriorHead != null ||
                journal.GetCatchUpEvidenceBytes() != null ||
                !BytesEqual(journal.GetWitnessBytes(),
                    reservation.Attempt.Support.GetEncodedWitness()) ||
                !BytesEqual(journal.GetIdentitySupportBytes(),
                    reservation.Attempt.Support.GetEncodedSupport()) ||
                !CheckpointReplicaInstallJournalCodec.TryEncode(journal,
                    out byte[] canonical) || !BytesEqual(bytes, canonical)) return false;
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, mapping.Reference.CampaignId),
                reservation.Files, out bool present);
            return present && head != null && head.Equals(mapping.Reference);
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
            => ReceivedCheckpointIdentitySupport.BytesEqual(left, right);

        internal static bool TryReserve(string root, CheckpointTransferAttempt attempt,
            out CheckpointTransferReservation reservation,
            out CheckpointTransferReservationFailure failure)
            => TryReserve(root, attempt,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out reservation, out failure);

        internal static bool TryReserve(string root, CheckpointTransferAttempt attempt,
            ICheckpointPublicationFiles files,
            out CheckpointTransferReservation reservation,
            out CheckpointTransferReservationFailure failure)
        {
            reservation = null;
            failure = CheckpointTransferReservationFailure.InvalidAdmission;
            if (attempt == null || files == null || attempt.Support == null ||
                !IsAttemptCurrent(attempt)) return false;
            if (!TryResolveAdmissionRoot(root, attempt.Support, files,
                    out string managedRoot))
            {
                failure = CheckpointTransferReservationFailure.InvalidRoot;
                SettleAttemptIfUnreserved(attempt);
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease rootLease, out _))
            {
                failure = CheckpointTransferReservationFailure.StorageFailure;
                SettleAttemptIfUnreserved(attempt);
                return false;
            }

            using (rootLease)
            {
                if (!IsAttemptCurrent(attempt))
                {
                    failure = CheckpointTransferReservationFailure.Cancelled;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (!TryScanCatalog(managedRoot, rootLease, out InventorySnapshot inventory) ||
                    !TryReadMappings(managedRoot, files, out List<CheckpointTransferMapping> mappings))
                {
                    failure = CheckpointTransferReservationFailure.UnsafeInventory;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (!TryCheckEntryBudget(inventory.EntryCount))
                {
                    failure = CheckpointTransferReservationFailure.CapacityExceeded;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                long oldGrowth;
                if (!TrySumOutstandingGrowth(mappings, out oldGrowth))
                {
                    failure = CheckpointTransferReservationFailure.UnsafeInventory;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }

                CheckpointTransferMapping existing = null;
                if (!TryFindMapping(mappings, attempt.Support, out existing))
                {
                    failure = CheckpointTransferReservationFailure.ConflictingReservation;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (existing != null && !existing.Matches(attempt.Support))
                {
                    failure = CheckpointTransferReservationFailure.ConflictingReservation;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (HasOtherUnresolvedReservation(managedRoot, mappings,
                        existing, files))
                {
                    failure = CheckpointTransferReservationFailure.Busy;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (existing == null)
                {
                    if (!TryCheckForOrphanExactReceipt(managedRoot,
                            attempt.Support, files, out bool orphanReceipt))
                    {
                        failure = CheckpointTransferReservationFailure.UnsafeInventory;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    if (orphanReceipt)
                    {
                        // An exact installed receipt without its transfer mapping
                        // is evidence of a lost durable StoreId binding. Never
                        // repair it by minting a replacement StoreId.
                        failure = CheckpointTransferReservationFailure.RecoveryRequired;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    if (!TryCheckMappingBudget(mappings.Count))
                    {
                        failure = CheckpointTransferReservationFailure.CapacityExceeded;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    if (!TryCalculateFreshGrowth(attempt.Support.ContainerLength,
                            out long freshGrowth))
                    {
                        failure = CheckpointTransferReservationFailure.InvalidAdmission;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    if (!TryCheckQuota(inventory.ByteCount, oldGrowth, freshGrowth))
                    {
                        failure = CheckpointTransferReservationFailure.QuotaExceeded;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    Guid newStoreId = Guid.NewGuid();
                    Guid reservedStoreId;
                    if (!TryCheckPendingStoreBudget(managedRoot, mappings,
                            attempt.Support.Reference.CampaignId, newStoreId, files,
                            out reservedStoreId) || reservedStoreId != newStoreId)
                    {
                        failure = CheckpointTransferReservationFailure.CapacityExceeded;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    if (!TryCreateTransferLayout(managedRoot, files,
                            out string transferRoot, out string mappingsPath,
                            out string spoolsPath))
                    {
                        failure = CheckpointTransferReservationFailure.StorageFailure;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    var newMapping = new CheckpointTransferMapping(Guid.NewGuid(),
                        newStoreId, attempt.Support.Reference,
                        attempt.Support.ContainerLength,
                        attempt.Support.GetFingerprint(),
                        attempt.Support.GetContainerDigest(),
                        attempt.Support.GetWitnessDigest(),
                        attempt.Support.GetSupportDigest(), 1,
                        CheckpointTransferMappingState.Receiving, Guid.Empty, freshGrowth);
                    if (!TryPersistMapping(mappingsPath, newMapping, files) ||
                        !TryScanCatalog(managedRoot, rootLease, out inventory) ||
                        !TryReadMappings(managedRoot, files, out mappings) ||
                        !TrySumOutstandingGrowth(mappings, out oldGrowth) ||
                        !TryCheckQuota(inventory.ByteCount, oldGrowth, 0) ||
                        !TryCheckEntryBudget(inventory.EntryCount))
                    {
                        failure = CheckpointTransferReservationFailure.QuotaExceeded;
                        SettleAttemptIfUnreserved(attempt);
                        return false;
                    }
                    string spoolPath = SpoolPath(spoolsPath, newMapping.ReservationId);
                    if (!TryCreateOwnedSpool(managedRoot, rootLease, attempt, newMapping, spoolPath, files,
                            out reservation, out failure))
                    {
                        SettleFailedReservationAttempt(attempt, ref reservation);
                        return false;
                    }
                    failure = CheckpointTransferReservationFailure.None;
                    return true;
                }

                if (!TryCreateTransferLayout(managedRoot, files,
                        out string existingTransferRoot, out string existingMappingsPath,
                        out string existingSpoolsPath))
                {
                    failure = CheckpointTransferReservationFailure.StorageFailure;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }

                if (existing.State == CheckpointTransferMappingState.Installed ||
                    existing.State == CheckpointTransferMappingState.Journaled ||
                    existing.State == CheckpointTransferMappingState.JournalIntent ||
                    existing.State == CheckpointTransferMappingState.Uncertain)
                {
                    if (CheckpointReplicaInstallStore.TryRecoverOrReopenReceivedUnderCatalogLease(
                            managedRoot, rootLease, attempt, existing, files,
                            out CheckpointTransferReservation recovered,
                            out CheckpointReplicaInstallFailure installFailure))
                    {
                        reservation = recovered;
                        failure = CheckpointTransferReservationFailure.None;
                        return true;
                    }
                    failure = installFailure == CheckpointReplicaInstallFailure.StorageFailure
                        ? CheckpointTransferReservationFailure.StorageFailure
                        : CheckpointTransferReservationFailure.RecoveryRequired;
                    SettleAttemptIfUnreserved(attempt);
                    return false; // Preserve the exact StoreId and unresolved allowance.
                }

                if (existing.State != CheckpointTransferMappingState.Receiving &&
                    existing.State != CheckpointTransferMappingState.Retryable)
                {
                    failure = CheckpointTransferReservationFailure.RecoveryRequired;
                    return false;
                }
                if (!TryCanRestartPreJournal(managedRoot, existing, files))
                {
                    failure = CheckpointTransferReservationFailure.RecoveryRequired;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                string existingSpool = SpoolPath(existingSpoolsPath, existing.ReservationId);
                if (EntryExists(files, existingSpool) &&
                    (!TryDeleteExactPreJournalSpool(managedRoot, existing, existingSpool,
                        files) || EntryExists(files, existingSpool)))
                {
                    failure = CheckpointTransferReservationFailure.StorageFailure;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                if (!TryScanCatalog(managedRoot, rootLease, out inventory) ||
                    !TryReadMappings(managedRoot, files, out mappings) ||
                    !TrySumOutstandingGrowth(mappings, out oldGrowth) ||
                    !TryCheckEntryBudget(inventory.EntryCount) ||
                    !TryCalculateFreshGrowth(existing.ContainerLength, out long restartGrowth) ||
                    !TryCheckQuota(inventory.ByteCount,
                        oldGrowth - existing.OutstandingGrowthBytes, restartGrowth) ||
                    !TrySetMapping(managedRoot, existingMappingsPath, existing,
                        CheckpointTransferMappingState.Receiving, Guid.Empty,
                        restartGrowth, files, rootLease,
                        out CheckpointTransferMapping restarted))
                {
                    failure = CheckpointTransferReservationFailure.QuotaExceeded;
                    SettleAttemptIfUnreserved(attempt);
                    return false;
                }
                string restartedSpoolPath = SpoolPath(existingSpoolsPath,
                    restarted.ReservationId);
                if (!TryCreateOwnedSpool(managedRoot, rootLease, attempt, restarted,
                        restartedSpoolPath, files,
                        out reservation, out failure))
                {
                    SettleFailedReservationAttempt(attempt, ref reservation);
                    return false;
                }
                failure = CheckpointTransferReservationFailure.None;
                return true;
            }
        }

        private static void SettleAttemptIfUnreserved(CheckpointTransferAttempt attempt)
        {
            if (attempt == null || attempt.HasBegunJournal) return;
            TrySettle(attempt);
        }

        private static void SettleFailedReservationAttempt(
            CheckpointTransferAttempt attempt,
            ref CheckpointTransferReservation reservation)
        {
            if (reservation != null)
            {
                // Keep the durable full-growth mapping and any exact owned spool
                // for a future retry, but release this in-memory operation slot.
                // The worker treats a failed reservation result as having no
                // reservation to clean up or publish.
                TrySettleAfterWorker(reservation);
                reservation = null;
                return;
            }
            SettleAttemptIfUnreserved(attempt);
        }

        private static bool TryResolveAdmissionRoot(string root,
            ReceivedCheckpointIdentitySupport support, ICheckpointPublicationFiles files,
            out string managedRoot)
        {
            managedRoot = null;
            if (support == null || files == null ||
                string.IsNullOrWhiteSpace(support.NativeSaveFolder) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    support.NativeSaveFolder, out string expectedCatalogRoot) ||
                !SamePath(root, expectedCatalogRoot)) return false;
            if (!files.DirectoryExists(expectedCatalogRoot))
            {
                if (files.FileExists(expectedCatalogRoot) ||
                    !EnsureDurableDirectory(files, expectedCatalogRoot)) return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string resolvedRoot) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    resolvedRoot, support.NativeSaveFolder) ||
                !SamePath(expectedCatalogRoot, resolvedRoot)) return false;
            managedRoot = resolvedRoot;
            return true;
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison);
            }
            catch (Exception) { return false; }
        }

        private static bool TryCreateOwnedSpool(string managedRoot,
            CheckpointPublicationLease heldCatalogLease,
            CheckpointTransferAttempt attempt, CheckpointTransferMapping mapping,
            string path, ICheckpointPublicationFiles files,
            out CheckpointTransferReservation reservation,
            out CheckpointTransferReservationFailure failure)
        {
            reservation = null;
            failure = CheckpointTransferReservationFailure.StorageFailure;
            if (!IsAttemptCurrent(attempt) || attempt.IsCancelled ||
                mapping == null || mapping.StoreId == Guid.Empty ||
                mapping.ReservationId == Guid.Empty || string.IsNullOrEmpty(path))
                return false;
            if (!CheckpointTransferSpool.TryCreate(attempt, mapping, managedRoot,
                    path, files,
                    out CheckpointTransferSpool spool)) return false;
            var created = new CheckpointTransferReservation(attempt, mapping,
                managedRoot, files);
            created.SetSpool(spool);
            spool.AttachReservation(created);
            created.Preparation = CheckpointTransferPreparation.Receive;
            reservation = created;
            lock (AttemptGate)
            {
                if (!ReferenceEquals(activeAttempt, attempt) || activeSettled)
                {
                    failure = CheckpointTransferReservationFailure.Cancelled;
                    return false;
                }
                activeReservation = created;
                if (activeCancelled)
                {
                    failure = CheckpointTransferReservationFailure.Cancelled;
                    return false;
                }
            }
            if (!TryScanCatalog(managedRoot, heldCatalogLease,
                    out InventorySnapshot inventory) ||
                !TryReadMappings(managedRoot, files,
                    out List<CheckpointTransferMapping> mappings) ||
                !TrySumOutstandingGrowth(mappings, out long outstanding) ||
                !TryCheckQuota(inventory.ByteCount, outstanding, 0) ||
                !TryCheckEntryBudget(inventory.EntryCount))
            {
                failure = CheckpointTransferReservationFailure.QuotaExceeded;
                return false;
            }
            if (!IsAttemptCurrent(attempt) || attempt.IsCancelled)
            {
                // The worker owns the new stream and performs exact pre-journal
                // cleanup before acknowledging this cancelled attempt.
                failure = CheckpointTransferReservationFailure.Cancelled;
                return false;
            }
            failure = CheckpointTransferReservationFailure.None;
            return true;
        }

        private static bool TryCanRestartPreJournal(string managedRoot,
            CheckpointTransferMapping mapping, ICheckpointPublicationFiles files)
        {
            if (mapping == null || files == null ||
                mapping.StageId != Guid.Empty &&
                    mapping.State != CheckpointTransferMappingState.JournalIntent) return false;
            try
            {
                string storeRoot = StoreRoot(managedRoot, mapping.StoreId);
                string activeJournal = CheckpointReplicaInstallStore.JournalPath(storeRoot);
                string retiredJournal = CheckpointReplicaInstallStore.RetiredJournalPath(storeRoot);
                if (EntryExists(files, activeJournal) || EntryExists(files, retiredJournal)) return false;
                if (mapping.StageId != Guid.Empty && EntryExists(files,
                        CheckpointStagingStore.StagePath(storeRoot, mapping.StageId))) return false;
                if (!Directory.Exists(storeRoot)) return true;
                FileAttributes attributes = File.GetAttributes(storeRoot);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(storeRoot) &&
                    CheckpointPublicationReservationStore
                        .TryCanBeginSupportedIdentityImportUnderLease(storeRoot, files) &&
                    CheckpointReplicaInstallStore
                        .TryCanBeginSupportedReplicaImportUnderLease(storeRoot, files);
            }
            catch (Exception) { return false; }
        }

        private static bool HasOtherUnresolvedReservation(string managedRoot,
            List<CheckpointTransferMapping> mappings,
            CheckpointTransferMapping current,
            ICheckpointPublicationFiles files)
        {
            if (mappings == null || files == null) return true;
            string spoolsPath = Path.Combine(TransferRoot(managedRoot), SpoolDirectoryName);
            for (int index = 0; index < mappings.Count; index++)
            {
                CheckpointTransferMapping mapping = mappings[index];
                if (ReferenceEquals(mapping, current)) continue;
                if (mapping.State == CheckpointTransferMappingState.Installed &&
                    mapping.OutstandingGrowthBytes == 0) continue;
                if (mapping.State == CheckpointTransferMappingState.Retryable &&
                    mapping.OutstandingGrowthBytes == 0 && mapping.StageId == Guid.Empty)
                {
                    string spoolPath = SpoolPath(spoolsPath, mapping.ReservationId);
                    if (!EntryExists(files, spoolPath) &&
                        TryCanRestartPreJournal(managedRoot, mapping, files)) continue;
                }
                // Receiving, journal-intent, journaled, uncertain, malformed
                // retryable, and any mapping with leftover owned evidence retain
                // the one unresolved transfer allowance. Only this exact current
                // fingerprint may continue or recover it.
                return true;
            }
            return false;
        }

        private static bool TryDeleteExactPreJournalSpool(string managedRoot,
            CheckpointTransferMapping mapping, string spoolPath,
            ICheckpointPublicationFiles files)
        {
            if (mapping == null || string.IsNullOrEmpty(spoolPath) ||
                !TryCanRestartPreJournal(managedRoot, mapping, files)) return false;
            try
            {
                if (!files.FileExists(spoolPath) || files.DirectoryExists(spoolPath)) return false;
                FileAttributes attributes = File.GetAttributes(spoolPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                files.Delete(spoolPath);
                return !EntryExists(files, spoolPath);
            }
            catch (Exception) { return false; }
        }

        private static bool TryCreateTransferLayout(string managedRoot,
            ICheckpointPublicationFiles files, out string transferRoot,
            out string mappingsPath, out string spoolsPath)
        {
            transferRoot = TransferRoot(managedRoot);
            mappingsPath = Path.Combine(transferRoot, MappingDirectoryName);
            spoolsPath = Path.Combine(transferRoot, SpoolDirectoryName);
            try
            {
                if (!EnsureDurableDirectory(files, transferRoot) ||
                    !EnsureDurableDirectory(files, mappingsPath) ||
                    !EnsureDurableDirectory(files, spoolsPath) ||
                    !ValidateTransferNamespace(transferRoot, mappingsPath, spoolsPath))
                {
                    transferRoot = mappingsPath = spoolsPath = null;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                transferRoot = mappingsPath = spoolsPath = null;
                return false;
            }
        }

        private static bool EnsureDurableDirectory(ICheckpointPublicationFiles files,
            string path)
        {
            try
            {
                if (!files.DirectoryExists(path))
                {
                    if (files.FileExists(path)) return false;
                    string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (string.IsNullOrEmpty(parent) || !files.DirectoryExists(parent)) return false;
                    CheckpointPublicationDurability.CreateDirectory(path);
                }
                return files.DirectoryExists(path) && !files.FileExists(path) &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool ValidateTransferNamespace(string transferRoot,
            string mappingsPath, string spoolsPath)
        {
            try
            {
                FileAttributes rootAttributes = File.GetAttributes(transferRoot);
                if ((rootAttributes & FileAttributes.Directory) == 0 ||
                    (rootAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                foreach (string entry in Directory.EnumerateFileSystemEntries(transferRoot))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, MappingDirectoryName, StringComparison.Ordinal) ||
                        string.Equals(name, SpoolDirectoryName, StringComparison.Ordinal)) continue;
                    if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            mappingsPath, entry) ||
                        CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            spoolsPath, entry)) continue;
                    return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static string TransferRoot(string managedRoot)
            => Path.Combine(managedRoot, ManagedDirectoryName);

        private static string StoreRoot(string managedRoot, Guid storeId)
            => Path.Combine(Path.Combine(managedRoot,
                CheckpointReplicaInstallStore.ManagedDirectoryName), storeId.ToString("N"));

        private static string SpoolPath(string spoolsPath, Guid reservationId)
            => Path.Combine(spoolsPath, reservationId.ToString("N") + SpoolExtension);

        private static bool EntryExists(ICheckpointPublicationFiles files, string path)
            => files.FileExists(path) || files.DirectoryExists(path);

        private sealed class InventorySnapshot
        {
            internal long ByteCount;
            internal int EntryCount;
        }

        private static bool TryScanCatalog(string managedRoot,
            CheckpointPublicationLease heldCatalogLease,
            out InventorySnapshot inventory,
            CheckpointPublicationLease heldStoreLease = null,
            string heldStoreRoot = null)
        {
            Interlocked.Increment(ref catalogInventoryScanCount);
            inventory = null;
            if (string.IsNullOrEmpty(managedRoot)) return false;
            var acquiredSentinelLeases = new List<CheckpointPublicationLease>();
            try
            {
                string root = Path.GetFullPath(managedRoot);
                if (heldCatalogLease == null || !heldCatalogLease.IsHeldFor(root)) return false;
                string additionallyHeldStoreLock = null;
                if (heldStoreRoot != null)
                {
                    string normalizedStoreRoot = Path.GetFullPath(heldStoreRoot);
                    if (heldStoreLease == null ||
                        !heldStoreLease.IsHeldFor(normalizedStoreRoot) ||
                        !IsWithinRoot(root, normalizedStoreRoot) ||
                        !Directory.Exists(normalizedStoreRoot)) return false;
                    additionallyHeldStoreLock = Path.Combine(normalizedStoreRoot,
                        CheckpointPublicationLease.LockFileName);
                }
                else if (heldStoreLease != null) return false;
                FileAttributes rootAttributes = File.GetAttributes(root);
                if ((rootAttributes & FileAttributes.Directory) == 0 ||
                    (rootAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                var found = new InventorySnapshot();
                var pending = new Stack<DirectoryEntry>();
                pending.Push(new DirectoryEntry(root, 0));
                while (pending.Count > 0)
                {
                    DirectoryEntry current = pending.Pop();
                    if (current.Depth > MaximumInventoryDepth) return false;
                    using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                               current.Path).GetEnumerator())
                    {
                        while (entries.MoveNext())
                        {
                            if (found.EntryCount == MaximumInventoryEntries) return false;
                            found.EntryCount++;
                            string path = Path.GetFullPath(entries.Current);
                            if (!IsWithinRoot(root, path)) return false;
                            FileAttributes attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                                return false;
                            if ((attributes & FileAttributes.Directory) != 0)
                            {
                                pending.Push(new DirectoryEntry(path, current.Depth + 1));
                                continue;
                            }
                            bool isCatalogSentinel = string.Equals(path,
                                Path.Combine(root, CheckpointPublicationLease.LockFileName),
                                PathComparison);
                            bool isSuppliedStoreSentinel = additionallyHeldStoreLock != null &&
                                string.Equals(path, additionallyHeldStoreLock, PathComparison);
                            long length;
                            if (isCatalogSentinel)
                            {
                                if (!heldCatalogLease.TryGetLength(out length)) return false;
                            }
                            else if (isSuppliedStoreSentinel)
                            {
                                if (!heldStoreLease.TryGetLength(out length)) return false;
                            }
                            else if (string.Equals(Path.GetFileName(path),
                                         CheckpointPublicationLease.LockFileName,
                                         PathComparison))
                            {
                                // Validate the containing directory immediately before
                                // locking a discovered sentinel. The directory was also
                                // checked when it entered the traversal stack.
                                string parent = Path.GetDirectoryName(path);
                                FileAttributes parentAttributes = File.GetAttributes(parent);
                                if (!IsWithinRoot(root, parent) &&
                                    !string.Equals(root, parent, PathComparison) ||
                                    (parentAttributes & FileAttributes.Directory) == 0 ||
                                    (parentAttributes & (FileAttributes.ReparsePoint |
                                        FileAttributes.Device)) != 0 ||
                                    !CheckpointPublicationLease.TryAcquireExisting(parent,
                                        out CheckpointPublicationLease sentinelLease, out _))
                                    return false;
                                acquiredSentinelLeases.Add(sentinelLease);
                                if (!sentinelLease.TryGetLength(out length)) return false;
                            }
                            else
                            {
                                var info = new FileInfo(path);
                                length = info.Length;
                                if (length < 0) return false;
                                using (var stream = new FileStream(path, FileMode.Open,
                                           FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                                    if (!stream.CanRead || !stream.CanSeek || stream.Length != length)
                                        return false;
                            }
                            found.ByteCount = checked(found.ByteCount + length);
                        }
                    }
                }
                inventory = found;
                return true;
            }
            catch (Exception)
            {
                inventory = null;
                return false;
            }
            finally
            {
                for (int index = acquiredSentinelLeases.Count - 1; index >= 0; index--)
                {
                    try { acquiredSentinelLeases[index].Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        private sealed class DirectoryEntry
        {
            internal DirectoryEntry(string path, int depth) { Path = path; Depth = depth; }
            internal string Path { get; }
            internal int Depth { get; }
        }

        private static bool IsWithinRoot(string root, string path)
        {
            if (string.Equals(root, path, PathComparison)) return false;
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, PathComparison);
        }

        private static StringComparison PathComparison
            => Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static bool TryCheckPendingStoreBudget(string managedRoot,
            List<CheckpointTransferMapping> mappings, Guid campaignId,
            Guid targetStoreId, ICheckpointPublicationFiles files,
            out Guid storeId)
        {
            storeId = Guid.Empty;
            if (campaignId == Guid.Empty || targetStoreId == Guid.Empty || files == null)
                return false;
            string storesPath = Path.Combine(managedRoot,
                CheckpointReplicaInstallStore.ManagedDirectoryName);
            var counted = new HashSet<Guid>();
            var allStoreIds = new HashSet<Guid>();
            try
            {
                if (files.FileExists(storesPath)) return false;
                if (files.DirectoryExists(storesPath))
                {
                    FileAttributes attributes = File.GetAttributes(storesPath);
                    if ((attributes & FileAttributes.Directory) == 0 ||
                        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                        !CheckpointPublicationDurability.ValidateExistingDirectory(storesPath))
                        return false;
                    int inspected = 0;
                    foreach (string path in Directory.EnumerateDirectories(storesPath))
                    {
                        if (++inspected > MaximumManagedStoreDirectories) return false;
                        string name = Path.GetFileName(path);
                        if (!Guid.TryParseExact(name, "N", out Guid id) || id == Guid.Empty ||
                            !string.Equals(id.ToString("N"), name, StringComparison.Ordinal)) return false;
                        FileAttributes storeAttributes = File.GetAttributes(path);
                        if ((storeAttributes & FileAttributes.Directory) == 0 ||
                            (storeAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                            !CheckpointPublicationDurability.ValidateExistingDirectory(path)) return false;
                        allStoreIds.Add(id);
                        string headPath = CheckpointPublicationStore.HeadPath(path, campaignId);
                        string recordPath = Path.Combine(Path.Combine(path, ".replica-installs"),
                            campaignId.ToString("N"));
                        if (EntryExists(files, headPath) || EntryExists(files, recordPath))
                            counted.Add(id);
                    }
                }
                if (mappings != null)
                    for (int index = 0; index < mappings.Count; index++)
                    {
                        CheckpointTransferMapping mapping = mappings[index];
                        if (mapping == null || mapping.Reference == null ||
                            mapping.StoreId == Guid.Empty) return false;
                        allStoreIds.Add(mapping.StoreId);
                        if (mapping.Reference.CampaignId != campaignId) continue;
                        // A durable mapping reserves the StoreId whether or not
                        // installation has materialized its directory yet.
                        counted.Add(mapping.StoreId);
                    }
                allStoreIds.Add(targetStoreId);
                if (allStoreIds.Count > MaximumManagedStoreDirectories) return false;
                if (!counted.Contains(targetStoreId) &&
                    counted.Count >= MaximumStoresPerCampaign) return false;
                storeId = targetStoreId;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryCheckForOrphanExactReceipt(string managedRoot,
            ReceivedCheckpointIdentitySupport support,
            ICheckpointPublicationFiles files, out bool exactReceipt)
        {
            exactReceipt = false;
            if (string.IsNullOrEmpty(managedRoot) || support == null || files == null ||
                support.Reference == null) return false;
            string storesPath = Path.Combine(managedRoot,
                CheckpointReplicaInstallStore.ManagedDirectoryName);
            try
            {
                if (files.FileExists(storesPath)) return false;
                if (!files.DirectoryExists(storesPath)) return true;
                FileAttributes storesAttributes = File.GetAttributes(storesPath);
                if ((storesAttributes & FileAttributes.Directory) == 0 ||
                    (storesAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(storesPath))
                    return false;

                int inspected = 0;
                foreach (string storeRoot in Directory.EnumerateDirectories(storesPath))
                {
                    if (++inspected > MaximumManagedStoreDirectories) return false;
                    string name = Path.GetFileName(storeRoot);
                    if (!Guid.TryParseExact(name, "N", out Guid storeId) || storeId == Guid.Empty ||
                        !string.Equals(storeId.ToString("N"), name, StringComparison.Ordinal))
                        return false;
                    FileAttributes storeAttributes = File.GetAttributes(storeRoot);
                    if ((storeAttributes & FileAttributes.Directory) == 0 ||
                        (storeAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                        !CheckpointPublicationDurability.ValidateExistingDirectory(storeRoot))
                        return false;

                    string recordPath = CheckpointReplicaInstallStore.InstallRecordPath(
                        storeRoot, support.Reference);
                    string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                        support.Reference.CampaignId);
                    if (EntryExists(files, recordPath))
                    {
                        if (files.DirectoryExists(recordPath) ||
                            !CheckpointReplicaInstallStore.TryReadInstalledReceiptReadOnly(
                                managedRoot, storeId, support.Reference, files,
                                out CheckpointReplicaInstallReceipt receipt, out _) ||
                            receipt == null || receipt.Record == null)
                            return false;

                        bool exact = receipt.Record.ContainerLength == support.ContainerLength &&
                            BytesEqual(receipt.Record.GetContainerDigest(),
                                support.GetContainerDigest()) &&
                            BytesEqual(receipt.Record.GetWitnessDigest(),
                                support.GetWitnessDigest()) &&
                            BytesEqual(receipt.Record.GetIdentitySupportDigest(),
                                support.GetSupportDigest());
                        if (exact) exactReceipt = true;
                        continue;
                    }

                    CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                        headPath, files, out bool headPresent);
                    if (headPresent && (head == null || head.Equals(support.Reference)))
                        return false;
                    string committedPath = CheckpointPublicationStore.CommittedPath(
                        storeRoot, support.Reference);
                    if (EntryExists(files, committedPath)) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadMappings(string managedRoot,
            ICheckpointPublicationFiles files,
            out List<CheckpointTransferMapping> mappings)
        {
            Interlocked.Increment(ref durableMappingInventoryReadCount);
            mappings = new List<CheckpointTransferMapping>();
            string transferRoot = TransferRoot(managedRoot);
            string mappingPath = Path.Combine(transferRoot, MappingDirectoryName);
            string spoolPath = Path.Combine(transferRoot, SpoolDirectoryName);
            try
            {
                if (!Directory.Exists(transferRoot)) return true;
                if (!ValidateTransferNamespace(transferRoot, mappingPath, spoolPath)) return false;
                if (files.FileExists(mappingPath) || files.FileExists(spoolPath)) return false;
                if (!files.DirectoryExists(mappingPath) || !files.DirectoryExists(spoolPath))
                    return false;
                var byId = new Dictionary<Guid, MappingVersions>();
                foreach (string path in Directory.EnumerateFileSystemEntries(mappingPath))
                {
                    if (!TryReadMappingVersion(path, files, out Guid id,
                            out bool nextVersion, out CheckpointTransferMapping decoded)) return false;
                    if (!byId.TryGetValue(id, out MappingVersions versions))
                    {
                        versions = new MappingVersions();
                        byId[id] = versions;
                    }
                    if (++versions.Count > MaximumLiveMappingVersions) return false;
                    if (nextVersion)
                    {
                        if (versions.Next != null) return false;
                        versions.Next = decoded;
                        versions.NextPath = path;
                    }
                    else
                    {
                        if (versions.Current != null) return false;
                        versions.Current = decoded;
                        versions.CurrentPath = path;
                    }
                }
                if (byId.Count > MaximumDurableMappings) return false;
                foreach (KeyValuePair<Guid, MappingVersions> pair in byId)
                {
                    MappingVersions versions = pair.Value;
                    CheckpointTransferMapping selected;
                    if (versions.Current != null && versions.Next != null)
                    {
                        if (!SameImmutableMapping(versions.Current, versions.Next) ||
                            versions.Current.Generation == uint.MaxValue ||
                            versions.Next.Generation != versions.Current.Generation + 1 ||
                            !TryPromoteMappingVersion(versions.NextPath,
                                versions.CurrentPath, versions.Next, files)) return false;
                        selected = versions.Next;
                    }
                    else if (versions.Current != null) selected = versions.Current;
                    else if (versions.Next != null)
                    {
                        if (versions.Next.Generation != 1 ||
                            !TryPromoteMappingVersion(versions.NextPath,
                                MappingPath(mappingPath, pair.Key), versions.Next, files)) return false;
                        selected = versions.Next;
                    }
                    else return false;
                    mappings.Add(selected);
                }
                if (!ValidateSpoolInventory(spoolPath, mappings, files)) return false;
                return ValidateNoDuplicateFingerprints(mappings);
            }
            catch (Exception)
            {
                mappings = null;
                return false;
            }
        }

        private sealed class MappingVersions
        {
            internal int Count;
            internal CheckpointTransferMapping Current;
            internal string CurrentPath;
            internal CheckpointTransferMapping Next;
            internal string NextPath;
        }

        private static bool TryPromoteMappingVersion(string source, string destination,
            CheckpointTransferMapping expected, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(destination) ||
                expected == null || files == null || !EntryExists(files, source)) return false;
            try
            {
                if (EntryExists(files, destination)) files.Replace(source, destination);
                else files.Move(source, destination);
            }
            catch (Exception) { return false; }
            return !EntryExists(files, source) &&
                TryReadMappingVersion(destination, files, out Guid id,
                    out bool isNext, out CheckpointTransferMapping reopened) && !isNext &&
                id == expected.ReservationId && SameMapping(expected, reopened);
        }

        private static bool TryReadMappingVersion(string path,
            ICheckpointPublicationFiles files, out Guid reservationId,
            out bool nextVersion, out CheckpointTransferMapping mapping)
        {
            reservationId = Guid.Empty;
            nextVersion = false;
            mapping = null;
            try
            {
                string name = Path.GetFileName(path);
                if (name == null) return false;
                string stem;
                if (name.EndsWith(MappingExtension, StringComparison.Ordinal))
                    stem = name.Substring(0, name.Length - MappingExtension.Length);
                else if (name.EndsWith(MappingNextExtension, StringComparison.Ordinal))
                {
                    stem = name.Substring(0, name.Length - MappingNextExtension.Length);
                    nextVersion = true;
                }
                else return false;
                if (!Guid.TryParseExact(stem, "N", out reservationId) ||
                    reservationId == Guid.Empty ||
                    !string.Equals(reservationId.ToString("N"), stem, StringComparison.Ordinal) ||
                    !TryReadBounded(files, path, MaximumMappingBytes, out byte[] bytes) ||
                    !TryDecodeMapping(bytes, out mapping) || mapping.ReservationId != reservationId)
                    return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool ValidateSpoolInventory(string spoolsPath,
            List<CheckpointTransferMapping> mappings, ICheckpointPublicationFiles files)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < mappings.Count; index++)
                known.Add(mappings[index].ReservationId.ToString("N") + SpoolExtension);
            foreach (string path in Directory.EnumerateFileSystemEntries(spoolsPath))
            {
                string name = Path.GetFileName(path);
                if (name == null || !known.Contains(name) || files.DirectoryExists(path) ||
                    !files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long length = new FileInfo(path).Length;
                if (length < 0 || length > MaximumContainerBytes) return false;
            }
            return true;
        }

        private static bool ValidateNoDuplicateFingerprints(
            List<CheckpointTransferMapping> mappings)
        {
            for (int left = 0; left < mappings.Count; left++)
                for (int right = left + 1; right < mappings.Count; right++)
                    if (BytesEqual(mappings[left].GetFingerprint(),
                            mappings[right].GetFingerprint())) return false;
            return true;
        }

        private static bool TryFindMapping(List<CheckpointTransferMapping> mappings,
            ReceivedCheckpointIdentitySupport support,
            out CheckpointTransferMapping found)
        {
            found = null;
            if (mappings == null || support == null) return false;
            for (int index = 0; index < mappings.Count; index++)
            {
                CheckpointTransferMapping mapping = mappings[index];
                if (!BytesEqual(mapping.GetFingerprint(), support.GetFingerprint())) continue;
                if (found != null) return false;
                found = mapping;
            }
            return true;
        }

        private static bool TryFindReservation(List<CheckpointTransferMapping> mappings,
            Guid reservationId, out CheckpointTransferMapping found)
        {
            found = null;
            if (mappings == null || reservationId == Guid.Empty) return false;
            for (int index = 0; index < mappings.Count; index++)
            {
                CheckpointTransferMapping mapping = mappings[index];
                if (mapping.ReservationId != reservationId) continue;
                if (found != null) return false;
                found = mapping;
            }
            return found != null;
        }

        private static bool TrySumOutstandingGrowth(
            List<CheckpointTransferMapping> mappings, out long total)
        {
            total = 0;
            if (mappings == null) return false;
            try
            {
                for (int index = 0; index < mappings.Count; index++)
                {
                    long amount = mappings[index].OutstandingGrowthBytes;
                    if (amount < 0) return false;
                    total = checked(total + amount);
                }
                return true;
            }
            catch (OverflowException) { total = 0; return false; }
        }

        private static bool SameImmutableMapping(CheckpointTransferMapping left,
            CheckpointTransferMapping right)
            => left != null && right != null && left.ReservationId == right.ReservationId &&
                left.StoreId == right.StoreId && left.Reference.Equals(right.Reference) &&
                left.ContainerLength == right.ContainerLength &&
                BytesEqual(left.GetFingerprint(), right.GetFingerprint()) &&
                BytesEqual(left.GetContainerDigest(), right.GetContainerDigest()) &&
                BytesEqual(left.GetWitnessDigest(), right.GetWitnessDigest()) &&
                BytesEqual(left.GetSupportDigest(), right.GetSupportDigest());

        private static bool TryPersistMapping(string mappingsPath,
            CheckpointTransferMapping mapping, ICheckpointPublicationFiles files)
        {
            if (mapping == null || files == null) return false;
            string finalPath = MappingPath(mappingsPath, mapping.ReservationId);
            string temporaryPath = MappingNextPath(mappingsPath, mapping.ReservationId);
            if (EntryExists(files, temporaryPath)) return false;
            if (!TryEncodeMapping(mapping, out byte[] bytes) ||
                bytes.Length > MaximumMappingBytes) return false;
            try
            {
                using (Stream stream = files.CreateNew(temporaryPath))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadBounded(files, temporaryPath, MaximumMappingBytes,
                        out byte[] reopened) || !BytesEqual(bytes, reopened) ||
                    !TryDecodeMapping(reopened, out CheckpointTransferMapping decoded) ||
                    !SameMapping(mapping, decoded)) return false;
                if (EntryExists(files, finalPath)) files.Replace(temporaryPath, finalPath);
                else files.Move(temporaryPath, finalPath);
                return TryReadBounded(files, finalPath, MaximumMappingBytes,
                        out byte[] finalBytes) && BytesEqual(bytes, finalBytes) &&
                    TryDecodeMapping(finalBytes, out CheckpointTransferMapping finalMapping) &&
                    SameMapping(mapping, finalMapping);
            }
            catch (Exception)
            {
                // Preserve any temporary or destination whose exact durability
                // outcome is uncertain. The next held-lease inventory refuses
                // malformed or unpaired mapping evidence instead of deleting it.
                return false;
            }
        }

        private static bool TrySetMapping(string managedRoot, string mappingsPath,
            CheckpointTransferMapping current, CheckpointTransferMappingState state,
            Guid stageId, long growth, ICheckpointPublicationFiles files,
            CheckpointPublicationLease heldCatalogLease,
            out CheckpointTransferMapping updated,
            CheckpointPublicationLease heldStoreLease = null)
        {
            updated = null;
            if (current == null || growth < 0 || heldCatalogLease == null ||
                !heldCatalogLease.IsHeldFor(managedRoot)) return false;
            string storeRoot = StoreRoot(managedRoot, current.StoreId);
            if (heldStoreLease != null && !heldStoreLease.IsHeldFor(storeRoot)) return false;
            CheckpointTransferMapping next = current.With(state, stageId, growth);
            if (next == null || !TryPersistMapping(mappingsPath, next, files) ||
                !TryScanCatalog(managedRoot, heldCatalogLease,
                    out InventorySnapshot inventory,
                    heldStoreLease,
                    heldStoreLease == null ? null : storeRoot) ||
                !TryReadMappings(managedRoot, files, out List<CheckpointTransferMapping> mappings) ||
                !TrySumOutstandingGrowth(mappings, out long outstanding) ||
                !TryCheckQuota(inventory.ByteCount, outstanding, 0) ||
                !TryCheckEntryBudget(inventory.EntryCount)) return false;
            updated = next;
            return true;
        }

        private static string MappingPath(string mappingsPath, Guid reservationId)
            => Path.Combine(mappingsPath, reservationId.ToString("N") + MappingExtension);

        private static string MappingNextPath(string mappingsPath, Guid reservationId)
            => Path.Combine(mappingsPath, reservationId.ToString("N") + MappingNextExtension);

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            if (files == null || string.IsNullOrEmpty(path) || maximum <= 0) return false;
            Stream stream = null;
            byte[] contents = null;
            bool read = false;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long length = new FileInfo(path).Length;
                if (length < 0 || length > maximum) return false;
                stream = files.OpenRead(path);
                if (stream == null || !stream.CanRead || !stream.CanSeek || stream.CanWrite ||
                    stream.Length != length) return false;
                contents = new byte[(int)length];
                int offset = 0;
                while (offset < contents.Length)
                {
                    int chunkRead = stream.Read(contents, offset, contents.Length - offset);
                    if (chunkRead <= 0 || chunkRead > contents.Length - offset) return false;
                    offset += chunkRead;
                }
                if (stream.ReadByte() != -1) return false;
                read = true;
            }
            catch (Exception) { read = false; }
            finally
            {
                if (stream != null) try { stream.Dispose(); } catch (Exception) { read = false; }
            }
            bytes = read ? contents : null;
            return read;
        }

        private static bool TryEncodeMapping(CheckpointTransferMapping mapping,
            out byte[] bytes)
        {
            bytes = null;
            if (mapping == null || mapping.ReservationId == Guid.Empty ||
                mapping.StoreId == Guid.Empty || mapping.Reference == null ||
                mapping.ContainerLength <= 0 || mapping.ContainerLength > MaximumContainerBytes ||
                mapping.Generation == 0 || !Enum.IsDefined(typeof(CheckpointTransferMappingState),
                    mapping.State) || mapping.OutstandingGrowthBytes < 0 ||
                !CampaignLineageCodec.TryEncodeReference(mapping.Reference,
                    out byte[] referenceBytes, out _)) return false;
            byte[] fingerprint = mapping.GetFingerprint();
            byte[] containerDigest = mapping.GetContainerDigest();
            byte[] witnessDigest = mapping.GetWitnessDigest();
            byte[] supportDigest = mapping.GetSupportDigest();
            if (fingerprint.Length != DigestBytes || containerDigest.Length != DigestBytes ||
                witnessDigest.Length != DigestBytes || supportDigest.Length != DigestBytes) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(MappingMagic);
                    writer.Write(MappingVersion);
                    writer.Write((byte)mapping.State);
                    writer.Write(mapping.Generation);
                    writer.Write(mapping.ReservationId.ToByteArray());
                    writer.Write(mapping.StoreId.ToByteArray());
                    writer.Write((ushort)referenceBytes.Length);
                    writer.Write(referenceBytes);
                    writer.Write(mapping.ContainerLength);
                    writer.Write(fingerprint);
                    writer.Write(containerDigest);
                    writer.Write(witnessDigest);
                    writer.Write(supportDigest);
                    writer.Write(mapping.StageId.ToByteArray());
                    writer.Write(mapping.OutstandingGrowthBytes);
                    writer.Flush();
                    byte[] body = stream.ToArray();
                    byte[] digest = Hash(body);
                    byte[] framed = new byte[body.Length + digest.Length];
                    Buffer.BlockCopy(body, 0, framed, 0, body.Length);
                    Buffer.BlockCopy(digest, 0, framed, body.Length, digest.Length);
                    if (framed.Length > MaximumMappingBytes) return false;
                    bytes = framed;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool TryDecodeMapping(byte[] bytes,
            out CheckpointTransferMapping mapping)
        {
            mapping = null;
            if (bytes == null || bytes.Length < 4 + 1 + 1 + 4 + 16 + 16 + 2 +
                    CampaignLineageCodec.ReferenceSize + 8 + 32 * 4 + 16 + 8 + 32 ||
                bytes.Length > MaximumMappingBytes) return false;
            try
            {
                int bodyLength = bytes.Length - DigestBytes;
                byte[] body = new byte[bodyLength];
                Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
                byte[] digest = new byte[DigestBytes];
                Buffer.BlockCopy(bytes, bodyLength, digest, 0, DigestBytes);
                if (!BytesEqual(Hash(body), digest)) return false;
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    byte[] magic = reader.ReadBytes(4);
                    byte version = reader.ReadByte();
                    var state = (CheckpointTransferMappingState)reader.ReadByte();
                    uint generation = reader.ReadUInt32();
                    Guid reservationId = new Guid(ReadExact(reader, 16));
                    Guid storeId = new Guid(ReadExact(reader, 16));
                    ushort referenceLength = reader.ReadUInt16();
                    if (magic.Length != 4 || !BytesEqual(magic, MappingMagic) ||
                        version != MappingVersion || !Enum.IsDefined(typeof(CheckpointTransferMappingState), state) ||
                        generation == 0 || reservationId == Guid.Empty || storeId == Guid.Empty ||
                        referenceLength != CampaignLineageCodec.ReferenceSize) return false;
                    byte[] referenceBytes = ReadExact(reader, referenceLength);
                    if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                            out CampaignRevisionReference reference, out _)) return false;
                    long containerLength = reader.ReadInt64();
                    byte[] fingerprint = ReadExact(reader, DigestBytes);
                    byte[] containerDigest = ReadExact(reader, DigestBytes);
                    byte[] witnessDigest = ReadExact(reader, DigestBytes);
                    byte[] supportDigest = ReadExact(reader, DigestBytes);
                    Guid stageId = new Guid(ReadExact(reader, 16));
                    long growth = reader.ReadInt64();
                    if (stream.Position != stream.Length || containerLength <= 0 ||
                        containerLength > MaximumContainerBytes || growth < 0 ||
                        !CampaignLineageCodec.TryEncodeReference(reference,
                            out byte[] canonicalReference, out _) ||
                        !BytesEqual(referenceBytes, canonicalReference)) return false;
                    mapping = new CheckpointTransferMapping(reservationId, storeId,
                        reference, containerLength, fingerprint, containerDigest,
                        witnessDigest, supportDigest, generation, state, stageId, growth);
                    return TryEncodeMapping(mapping, out byte[] canonical) && BytesEqual(bytes, canonical);
                }
            }
            catch (Exception) { mapping = null; return false; }
        }

        private static byte[] ReadExact(BinaryReader reader, int length)
        {
            if (reader == null || length < 0) throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        private static bool SameMapping(CheckpointTransferMapping left,
            CheckpointTransferMapping right)
            => SameImmutableMapping(left, right) && left.Generation == right.Generation &&
                left.State == right.State && left.StageId == right.StageId &&
                left.OutstandingGrowthBytes == right.OutstandingGrowthBytes;

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }
    }
}
