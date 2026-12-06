using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Produces the actual EnrollmentComplete H2 from one exact committed H1 and
    /// an admitted fresh revision-1 capsule for every accepted entrant, then
    /// reserves, stages, binds, publishes, resolves an uncertain exact
    /// transaction, and reopens the committed result. This is storage custody
    /// only: H2 is not an own-install receipt, runtime entry permit, native
    /// slot write, or gameplay release.
    /// </summary>
    internal static partial class NativeBootstrapH2Publication
    {
#if CHECKPOINT_DURABILITY_TEST_SEAM || NATIVE_BOOTSTRAP_H2_INTEGRATION_TEST
        internal static Action<string> StageCallbackForTest;
        private static void StageForTest(string stage) => StageCallbackForTest?.Invoke(stage);
#else
        // Product build: each stage names the loading phase it belongs to
        // and, through the diagnostics sink wired at startup, its name and the
        // time since the previous stage. The portable suites leave both sinks
        // null and observe nothing.
        internal static Func<bool> StageProgressEnabled;
        internal static Action<string> StageProgress;
        internal static Action<string> StagePhase;
        [ThreadStatic] private static long previousStageTimestamp;

        /// <summary>Wires the stage sinks. Only the product calls this, at startup.</summary>
        internal static void InitializeStageProgress(Func<bool> enabled,
            Action<string> progress, Action<string> phase)
        {
            StageProgressEnabled = enabled;
            StageProgress = progress;
            StagePhase = phase;
        }

        private static void StageForTest(string stage)
        {
            // The commit writes the world checkpoint; reopening it finishes
            // the world setup.
            try
            {
                StagePhase?.Invoke(
                    stage == "h2 reopen committed revision" ||
                    stage == "h2 publish complete"
                        ? "Finishing The World Setup"
                        : "Writing The World Checkpoint");
            }
            catch (Exception) { }
            // Diagnostics must never refuse or fail the publication.
            try
            {
                if (StageProgress == null ||
                    StageProgressEnabled?.Invoke() != true)
                    return;
                long now = Stopwatch.GetTimestamp();
                long previous = previousStageTimestamp;
                previousStageTimestamp = now;
                StageProgress("H2 publication stage '" + stage + "': " +
                    (previous == 0L ? "first stage"
                        : "+" + (now - previous) * 1000L / Stopwatch.Frequency +
                            "ms since the previous stage"));
            }
            catch (Exception) { }
        }
#endif

        /// <summary>
        /// Durably reserves the H2 Continue operation against the exact H1 head
        /// before any H2 content is assembled. The H1 namespace claim must still
        /// be exact; the reservation is never deleted on later refusal.
        /// </summary>
        internal static bool TryReserve(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference, Guid operationId, Guid stageId,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out CheckpointPublicationReservation reservation)
        {
            reservation = null;
            if (h1Namespace == null || h1Reference == null ||
                h1Reference.CampaignId != h1Namespace.CampaignId ||
                h1Reference.Revision != 1UL ||
                !DistinctOperationIdentity(h1Namespace, operationId, stageId) ||
                underlyingFiles == null || liveOwnerFence == null)
                return false;

            var fence = new NativeBootstrapH2OperationFence(h1Namespace, h1Reference,
                operationId, stageId, liveOwnerFence, underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles, fence.IsCurrent);
            try
            {
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsCurrent))
                {
                    if (!fence.IsLiveCurrent() ||
                        !CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                            h1Namespace.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || !head.Equals(h1Reference) || !fence.IsLiveCurrent())
                        return false;
                    if (!CheckpointPublicationStore.TryReserveBeforeCapture(
                            h1Namespace.StoreRoot, h1Namespace.CampaignId, operationId,
                            stageId, CampaignLineageKind.Continue, h1Reference, null,
                            fencedFiles, out CheckpointPublicationReservation reserved,
                            out CheckpointPublicationFailure failure) ||
                        reserved == null || reserved.CampaignId != h1Namespace.CampaignId ||
                        reserved.OperationId != operationId || reserved.StageId != stageId ||
                        reserved.LineageKind != CampaignLineageKind.Continue ||
                        reserved.SelectedParent == null ||
                        !reserved.SelectedParent.Equals(h1Reference) ||
                        !fence.IsLiveCurrent())
                    {
                        GC.KeepAlive(failure);
                        return false;
                    }
                    reservation = reserved;
                    return true;
                }
            }
            catch (Exception)
            {
                reservation = null;
                return false;
            }
        }

        internal static bool TryPublish(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            CheckpointPublicationReservation reservation,
            IReadOnlyList<NativeBootstrapH2EntrantAdmission> entrants,
            object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence,
            out NativeBootstrapH2PublicationReceipt receipt, out string refusal) =>
            TryPublish(h1Namespace, h1Reference, reservation, entrants, exactOwner,
                underlyingFiles, liveOwnerFence, out receipt, out _, out _, out refusal);

        /// <summary>
        /// Publishes H2 and reports its durable outcome separately from the
        /// returned receipt. <paramref name="committedReference"/> is set
        /// whenever H2 is durably the campaign head (published or exactly
        /// recovered), even if the committed revision could not be reopened
        /// afterwards. <paramref name="outcomeUncertain"/> is set when the
        /// journal outlived a refusal and exact recovery did not prove the
        /// candidate, so a later recovery may still complete or roll back H2.
        /// Neither value is set for a refusal that left H1 as the head with no
        /// journal.
        /// </summary>
        internal static bool TryPublish(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            CheckpointPublicationReservation reservation,
            IReadOnlyList<NativeBootstrapH2EntrantAdmission> entrants,
            object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence,
            out NativeBootstrapH2PublicationReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal) =>
            TryPublishWithIntent(h1Namespace, h1Reference, reservation, entrants,
                exactOwner, underlyingFiles, liveOwnerFence, null, out receipt,
                out committedReference, out outcomeUncertain, out refusal);

        internal static bool TryPublishWithIntent(
            NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            CheckpointPublicationReservation reservation,
            IReadOnlyList<NativeBootstrapH2EntrantAdmission> entrants,
            object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence,
            CheckpointNativeMaterializationIntentOwner intentOwner,
            out NativeBootstrapH2PublicationReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal)
        {
            receipt = null;
            committedReference = null;
            outcomeUncertain = false;
            refusal = "native bootstrap H2 publication was refused";
            if (h1Namespace == null || h1Reference == null || reservation == null ||
                entrants == null || exactOwner == null || underlyingFiles == null ||
                liveOwnerFence == null ||
                h1Reference.CampaignId != h1Namespace.CampaignId ||
                h1Reference.Revision != 1UL ||
                reservation.CampaignId != h1Namespace.CampaignId ||
                reservation.LineageKind != CampaignLineageKind.Continue ||
                reservation.SelectedParent == null ||
                !reservation.SelectedParent.Equals(h1Reference) ||
                !DistinctOperationIdentity(h1Namespace, reservation.OperationId,
                    reservation.StageId))
                return false;

            var fence = new NativeBootstrapH2OperationFence(h1Namespace, h1Reference,
                reservation.OperationId, reservation.StageId, liveOwnerFence,
                underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles, fence.IsCurrent);
            CheckpointCommittedSnapshot h1Snapshot = null;
            bool commitStarted = false;
            CampaignRevisionReference candidateReference = null;
            // The intent-store lease is gated by the bootstrap fence; defer an
            // owed abandonment until the fence scope has exited.
            CampaignRevisionReference abandonCandidate = null;
            try
            {
                StageForTest("h2 publish entered");
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsCurrent))
                {
                    if (!fence.IsLiveCurrent())
                        return Refuse("the exact H2 owner was not current at the publication boundary", out refusal);

                    StageForTest("h2 reopen h1");
                    if (!CheckpointPublicationStore.TryOpenCommitted(h1Namespace.StoreRoot,
                            h1Reference, fencedFiles, out h1Snapshot,
                            out CheckpointPublicationFailure h1OpenFailure) ||
                        h1Snapshot == null || !h1Snapshot.Reference.Equals(h1Reference) ||
                        !fence.IsLiveCurrent())
                    {
                        GC.KeepAlive(h1OpenFailure);
                        return Refuse("the exact committed H1 could not be reopened as the current head", out refusal);
                    }

                    if (!TryReadH1Inputs(h1Namespace, h1Snapshot, out H1Inputs inputs,
                            out refusal) || !fence.IsLiveCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the exact H1 inputs changed before H2 assembly" : refusal,
                            out refusal);

                    if (!TryFreezeEntrants(inputs, entrants, exactOwner, h1Reference,
                            out NativeBootstrapH2EntrantAdmission[] frozenEntrants,
                            out refusal) || !fence.IsLiveCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the admitted entrant set no longer matched the exact H1 roster" : refusal,
                            out refusal);

                    if (!TryCreateComponents(inputs, h1Reference, frozenEntrants,
                            out CheckpointManifest manifest,
                            out Dictionary<CheckpointComponentKind, byte[]> components,
                            out Dictionary<ulong, byte[]> capsules,
                            out CheckpointCharacterReference[] characters,
                            out ulong[] roster, out refusal) || !fence.IsLiveCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the exact H2 components could not be assembled" : refusal,
                            out refusal);

                    commitStarted = true;
                    if (!TryCommitCandidate(h1Namespace, h1Reference, reservation, fence,
                            fencedFiles, underlyingFiles, inputs.Manifest, manifest,
                            components, capsules, characters, roster, intentOwner,
                            ref candidateReference,
                            out CampaignRevisionReference committed, out refusal))
                    {
                        ClassifyRefusedCommit(h1Namespace, h1Reference, candidateReference,
                            underlyingFiles, out committedReference, out outcomeUncertain);
                        if (intentOwner != null && candidateReference != null &&
                            committedReference == null && !outcomeUncertain)
                            abandonCandidate = candidateReference;
                        return false;
                    }
                    // H2 is durable from here, whatever the reopen below decides.
                    committedReference = committed;

                    // The candidate (and its fenced streams) is closed before the
                    // committed result is reopened, so a disposal-time fence can
                    // neither replace the refusal nor discard a minted receipt.
                    StageForTest("h2 reopen committed revision");
                    if (!fence.CanReadCommitted(committed) ||
                        !TryOpenExactH2(h1Namespace, h1Reference, committed, fencedFiles,
                            fence.CanReadCommitted, out receipt, out refusal))
                    {
                        receipt?.Dispose();
                        receipt = null;
                        if (string.IsNullOrEmpty(refusal))
                            refusal = "the exact committed H2 could not be reopened";
                        return false;
                    }
                }
                refusal = string.Empty;
                StageForTest("h2 publish complete");
                return true;
            }
            catch (Exception ex)
            {
                receipt?.Dispose();
                receipt = null;
                refusal = "native bootstrap H2 storage failed: " + ex.GetType().Name;
                // A throw after the durable commit keeps its committed reference;
                // one during the commit is classified from the durable state.
                if (committedReference == null && commitStarted)
                {
                    ClassifyRefusedCommit(h1Namespace, h1Reference, candidateReference,
                        underlyingFiles, out committedReference, out outcomeUncertain);
                    if (intentOwner != null && candidateReference != null &&
                        committedReference == null && !outcomeUncertain)
                        abandonCandidate = candidateReference;
                }
                return false;
            }
            finally
            {
                try { h1Snapshot?.Dispose(); }
                catch (Exception) { }
                if (abandonCandidate != null && intentOwner != null)
                {
                    try
                    {
                        intentOwner.TryAbandonUncommitted(abandonCandidate,
                            reservation.OperationId);
                    }
                    catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// Reads the committed H1 facts H2 preparation needs (bootstrap identity,
        /// saved host, frozen roster, saved-host position, and the exact host
        /// body) by reopening H1 as the current head under the caller's fence.
        /// Content only: it grants no enrollment or publication authority.
        /// </summary>
        internal static bool TryReadH1BootstrapFacts(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out NativeBootstrapH1BootstrapFacts facts, out string refusal) =>
            NativeBootstrapH1BootstrapFacts.TryRead(h1Namespace, h1Reference,
                underlyingFiles, liveOwnerFence, out facts, out refusal);

        /// <summary>
        /// Reopens an H2 that is already the exact committed head of this
        /// bootstrap's campaign, for example after the publisher's owner was
        /// revoked after commit. (No API reopens an H1 namespace after a
        /// process restart yet, so that case is not served.) It validates the
        /// phase, bootstrap identity, saved host, frozen roster, and exact H1
        /// parent; it never publishes or repairs anything.
        /// </summary>
        internal static bool TryReopenCommitted(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out NativeBootstrapH2PublicationReceipt receipt, out string refusal)
        {
            receipt = null;
            refusal = "the committed H2 could not be reopened";
            if (h1Namespace == null || h1Reference == null || underlyingFiles == null ||
                liveOwnerFence == null || h1Reference.CampaignId != h1Namespace.CampaignId ||
                h1Reference.Revision != 1UL)
                return false;
            var fence = new NativeBootstrapH2OperationFence(h1Namespace, h1Reference,
                Guid.Empty, Guid.Empty, liveOwnerFence, underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                fence.IsLiveCurrent);
            try
            {
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsLiveCurrent))
                {
                    if (!fence.IsLiveCurrent() ||
                        !CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                            h1Namespace.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || head.CampaignId != h1Namespace.CampaignId ||
                        head.Revision != 2UL || !fence.IsLiveCurrent())
                        return Refuse("the campaign head is not a revision-two H2", out refusal);
                    if (!TryOpenExactH2(h1Namespace, h1Reference, head, fencedFiles,
                            reference => fence.IsLiveCurrent(), out receipt, out refusal))
                    {
                        receipt?.Dispose();
                        receipt = null;
                        return false;
                    }
                    refusal = string.Empty;
                    return true;
                }
            }
            catch (Exception ex)
            {
                receipt?.Dispose();
                receipt = null;
                refusal = "the committed H2 reopen failed: " + ex.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// Classifies a refused or failed commit from durable state alone:
        /// committed when no journal remains and the head is exactly the
        /// staged candidate; not committed when no journal remains and H1 is
        /// still the head; otherwise uncertain.
        /// </summary>
        private static void ClassifyRefusedCommit(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference, CampaignRevisionReference candidate,
            ICheckpointPublicationFiles files, out CampaignRevisionReference committed,
            out bool uncertain)
        {
            committed = null;
            uncertain = false;
            try
            {
                string journal = CheckpointPublicationStore.JournalPath(h1Namespace.StoreRoot,
                    h1Namespace.CampaignId);
                bool journalAbsent = !files.FileExists(journal) && !files.DirectoryExists(journal);
                if (journalAbsent && candidate != null &&
                    CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                        h1Namespace.CampaignId, out CampaignRevisionReference head, out _) &&
                    head != null && head.Equals(candidate))
                {
                    committed = candidate;
                    return;
                }
                uncertain = !IsRefusedBeforeJournal(h1Namespace, h1Reference, files);
            }
            catch (Exception)
            {
                uncertain = true;
            }
        }

        private static bool TryCommitCandidate(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference,
            CheckpointPublicationReservation reservation,
            NativeBootstrapH2OperationFence fence,
            NativeBootstrapH1FencedFiles fencedFiles,
            ICheckpointPublicationFiles underlyingFiles, CheckpointManifest parent,
            CheckpointManifest manifest,
            Dictionary<CheckpointComponentKind, byte[]> components,
            Dictionary<ulong, byte[]> capsules,
            CheckpointCharacterReference[] characters, ulong[] roster,
            CheckpointNativeMaterializationIntentOwner intentOwner,
            ref CampaignRevisionReference candidateReference,
            out CampaignRevisionReference committed, out string refusal)
        {
            committed = null;
            refusal = "the exact H2 candidate could not be committed";
            CheckpointStagedCandidate candidate = null;
            try
            {
                StageForTest("h2 stage candidate");
                if (!CheckpointStagingStore.TryStage(h1Namespace.StoreRoot,
                        reservation.StageId, manifest,
                        component => OpenComponent(components, capsules, component),
                        (ICheckpointStagingFiles)fencedFiles,
                        out candidate, out CheckpointStagingFailure stageFailure) ||
                    candidate == null)
                {
                    refusal = "the exact H2 candidate could not be staged: " + stageFailure;
                    return false;
                }
                candidateReference = candidate.Reference;

                // Seal the exact target before binding, before the selection
                // exists. Startup recovery may install the expected selection
                // only from the H2 target shape and the H1 anchor.
                if (intentOwner != null &&
                    !intentOwner.TryPrepare(h1Reference, candidateReference,
                        reservation.OperationId, out refusal))
                {
                    refusal = "the H2 native-slot recovery intent could not be sealed: " +
                        refusal;
                    return false;
                }

                StageForTest("h2 bind candidate");
                CheckpointPublicationFailure bindFailure =
                    CheckpointPublicationFailure.StorageFailure;
                if (!fence.IsLiveCurrent() ||
                    !CheckpointPublicationStore.TryBindCandidate(h1Namespace.StoreRoot,
                        reservation, candidate, fencedFiles, out bindFailure))
                {
                    refusal = "the exact H2 candidate could not be bound: " + bindFailure;
                    return false;
                }

                CheckpointPublicationFailure publishFailure =
                    CheckpointPublicationFailure.StorageFailure;
                StageForTest("h2 publish candidate");
                bool published = fence.IsLiveCurrent() &&
                    CheckpointPublicationStore.TryPublish(h1Namespace.StoreRoot,
                        candidate, parent, h1Reference, roster, characters,
                        reservation.OperationId, fencedFiles, out committed,
                        out publishFailure);
                if (published && committed != null && committed.Equals(candidate.Reference) &&
                    fence.IsLiveCurrent())
                {
                    refusal = string.Empty;
                    return true;
                }

                // A refusal that never wrote the journal leaves H1 as the head;
                // report it as a clean refusal instead of an uncertain commit.
                if (IsRefusedBeforeJournal(h1Namespace, h1Reference, underlyingFiles))
                {
                    committed = null;
                    refusal = "H2 publication was refused before its journal was written; H1 remains the head: " +
                        publishFailure;
                    return false;
                }

                StageForTest("h2 recover candidate");
                fence.EnableExactRecovery(candidate.Reference);
                CheckpointRecoveryOutcome recovery = CheckpointRecoveryOutcome.Ambiguous;
                CampaignRevisionReference recoveredHead = null;
                CheckpointPublicationFailure recoveryFailure =
                    CheckpointPublicationFailure.StorageFailure;
                if (!fence.IsRecoveryCurrent() ||
                    !CheckpointPublicationStore.TryRecover(h1Namespace.StoreRoot,
                        h1Namespace.CampaignId, fencedFiles, out recovery,
                        out recoveredHead, out recoveryFailure) ||
                    recoveredHead == null || !recoveredHead.Equals(candidate.Reference))
                {
                    committed = null;
                    refusal = "H2 publication remained uncertain; exact recovery did not prove its candidate";
                    GC.KeepAlive(publishFailure);
                    GC.KeepAlive(recoveryFailure);
                    GC.KeepAlive(recovery);
                    return false;
                }
                committed = recoveredHead;
                refusal = string.Empty;
                return true;
            }
            finally
            {
                try { candidate?.Dispose(); }
                catch (Exception)
                {
                    // Stream disposal re-runs the operation fence. A revoked
                    // owner may reject that check; the first decision stands.
                }
            }
        }

        private static bool IsRefusedBeforeJournal(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference, ICheckpointPublicationFiles files)
        {
            try
            {
                string journal = CheckpointPublicationStore.JournalPath(h1Namespace.StoreRoot,
                    h1Namespace.CampaignId);
                return !files.FileExists(journal) && !files.DirectoryExists(journal) &&
                    CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                        h1Namespace.CampaignId, out CampaignRevisionReference head, out _) &&
                    head != null && head.Equals(h1Reference);
            }
            catch (Exception) { return false; }
        }

        private static bool TryOpenExactH2(NativeBootstrapH1Namespace h1Namespace,
            CampaignRevisionReference h1Reference, CampaignRevisionReference committed,
            NativeBootstrapH1FencedFiles fencedFiles,
            Func<CampaignRevisionReference, bool> canRead,
            out NativeBootstrapH2PublicationReceipt receipt, out string refusal)
        {
            receipt = null;
            refusal = "the exact committed H2 could not be reopened";
            CheckpointCommittedSnapshot reopened = null;
            try
            {
                if (committed == null || committed.CampaignId != h1Namespace.CampaignId ||
                    committed.Revision != 2UL || !canRead(committed) ||
                    !CheckpointPublicationStore.TryOpenCommitted(h1Namespace.StoreRoot,
                        committed, fencedFiles, out reopened,
                        out CheckpointPublicationFailure openFailure) || reopened == null)
                    return false;
                CheckpointManifest manifest = reopened.Manifest;
                CheckpointBootstrapPurpose purpose = manifest?.BootstrapPurpose;
                ulong[] roster = null;
                if (purpose != null)
                {
                    roster = new ulong[purpose.AcceptedRosterCount];
                    for (int i = 0; i < roster.Length; i++)
                        roster[i] = purpose.GetAcceptedRosterMember(i);
                }
                if (!reopened.Reference.Equals(committed) || purpose == null ||
                    purpose.Phase != CheckpointBootstrapPhase.EnrollmentComplete ||
                    purpose.BootstrapId != h1Namespace.BootstrapId ||
                    purpose.HostSteamId != h1Namespace.HostSteamId ||
                    !h1Namespace.MatchesRoster(roster, purpose.HostSteamId) ||
                    manifest.Lineage == null ||
                    manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                    manifest.Lineage.Parent == null ||
                    !manifest.Lineage.Parent.Equals(h1Reference) || !canRead(committed))
                {
                    refusal = "the reopened head was not this bootstrap's exact EnrollmentComplete H2";
                    return false;
                }
                receipt = new NativeBootstrapH2PublicationReceipt(h1Namespace.StoreId,
                    h1Reference, committed, reopened);
                reopened = null;
                refusal = string.Empty;
                return true;
            }
            finally
            {
                try { reopened?.Dispose(); }
                catch (Exception) { }
            }
        }

        private static bool DistinctOperationIdentity(NativeBootstrapH1Namespace h1Namespace,
            Guid operationId, Guid stageId) =>
            h1Namespace != null && operationId != Guid.Empty && stageId != Guid.Empty &&
            operationId != stageId &&
            operationId != h1Namespace.OperationId && stageId != h1Namespace.StageId &&
            operationId != h1Namespace.StageId && stageId != h1Namespace.OperationId;

        /// <summary>
        /// Chooses the published campaign as this installation's visible local
        /// campaign by its exact revision-one H1 local-genesis anchor. The
        /// moving head (H2) is read from the store; this changes no checkpoint
        /// bytes and grants no world entry or gameplay authority.
        /// </summary>
        /// <summary>
        /// Builds the exact generation-one LocalCommit selection the H2
        /// publisher will install from its H1 anchor. It writes nothing and
        /// grants no selection: the intent seal may carry it before the record
        /// exists, and startup recovery may install only this exact record.
        /// </summary>
        internal static bool TryCreateExpectedLocalSelection(
            NativeBootstrapH1Namespace h1Namespace,
            CheckpointLocalCommitAnchorStore.ReopenedAnchor h1Anchor,
            out ActiveCampaignSelectionRecord selection)
        {
            selection = null;
            if (h1Namespace == null || h1Anchor == null ||
                h1Anchor.StoreId != h1Namespace.StoreId ||
                h1Anchor.Reference == null ||
                h1Anchor.Reference.CampaignId != h1Namespace.CampaignId ||
                h1Anchor.Reference.Revision != 1UL ||
                h1Anchor.GetDigest() == null)
                return false;
            Guid lifecycleId = h1Anchor.EnrollmentSeedId != Guid.Empty &&
                h1Anchor.GetEnrollmentSeedDigest() != null
                    ? h1Anchor.EnrollmentSeedId
                    : Guid.Empty;
            return ActiveCampaignSelectionCodec.TryCreate(h1Namespace.CampaignId, 1UL,
                    h1Namespace.StoreId, h1Anchor.Reference,
                    ActiveCampaignSelectionAnchorKind.LocalCommit, h1Anchor.GetDigest(),
                    lifecycleId, out selection) && selection != null;
        }

        internal static bool TrySelectLocalCampaign(NativeBootstrapH1Namespace h1Namespace,
            CheckpointLocalCommitAnchorStore.ReopenedAnchor h1Anchor,
            NativeBootstrapH2PublicationReceipt h2Receipt,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out ActiveCampaignSelectionRecord selection, out string refusal)
        {
            selection = null;
            refusal = "the exact published H2 campaign could not be selected locally";
            if (h1Namespace == null || h1Anchor == null || h2Receipt == null ||
                underlyingFiles == null || liveOwnerFence == null ||
                h1Anchor.StoreId != h1Namespace.StoreId ||
                h1Anchor.Reference == null || h2Receipt.H1Reference == null ||
                !h1Anchor.Reference.Equals(h2Receipt.H1Reference) ||
                h2Receipt.StoreId != h1Namespace.StoreId ||
                h2Receipt.Reference == null ||
                h2Receipt.Reference.CampaignId != h1Namespace.CampaignId ||
                h2Receipt.Reference.Revision != 2UL)
                return false;

            var fence = new NativeBootstrapH2OperationFence(h1Namespace,
                h2Receipt.H1Reference, Guid.Empty, Guid.Empty, liveOwnerFence,
                underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                fence.IsLiveCurrent);
            try
            {
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsLiveCurrent))
                {
                    if (!fence.IsLiveCurrent() ||
                        !CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                            h1Namespace.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || !head.Equals(h2Receipt.Reference) ||
                        !fence.IsLiveCurrent())
                        return Refuse("the published H2 is no longer the exact campaign head", out refusal);
                    if (!ActiveCampaignSelectionStore.TryCompareExchangeLocalSelection(
                            h1Namespace.CatalogRoot, h1Namespace.CampaignId, 0UL,
                            Guid.Empty, h1Anchor, fencedFiles,
                            out ActiveCampaignSelectionRecord selected,
                            out ActiveCampaignSelectionFailure failure) ||
                        selected == null || selected.CampaignId != h1Namespace.CampaignId ||
                        selected.StoreId != h1Namespace.StoreId ||
                        selected.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                        selected.AnchorReference == null ||
                        !selected.AnchorReference.Equals(h1Anchor.Reference) ||
                        !fence.IsLiveCurrent())
                        return Refuse("the local H2 campaign selection was refused: " + failure,
                            out refusal);
                    selection = selected;
                    refusal = string.Empty;
                    return true;
                }
            }
            catch (Exception ex)
            {
                selection = null;
                refusal = "the local H2 campaign selection failed: " + ex.GetType().Name;
                return false;
            }
        }

        private sealed class H1Inputs
        {
            internal CheckpointManifest Manifest;
            internal Guid BootstrapId;
            internal ulong HostSteamId;
            internal ulong[] AcceptedRoster;
            internal byte[] NativeData;
            internal byte[] NativeInfo;
            internal byte[] GrantLedger;
            internal byte[] HostBody;
            internal string PositionSlot;
            internal CheckpointCharacterPosition HostPosition;
        }

        private static bool TryReadH1Inputs(NativeBootstrapH1Namespace h1Namespace,
            CheckpointCommittedSnapshot h1Snapshot, out H1Inputs inputs,
            out string refusal)
        {
            inputs = null;
            refusal = "the committed H1 was not the exact FreshEnrollmentBase of this bootstrap";
            CheckpointManifest manifest = h1Snapshot?.Manifest;
            CheckpointBootstrapPurpose purpose = manifest?.BootstrapPurpose;
            if (manifest == null || purpose == null || !manifest.IsFreshEnrollmentBase ||
                manifest.Lineage == null ||
                manifest.Lineage.Kind != CampaignLineageKind.NewCampaign ||
                manifest.Lineage.Revision != 1UL ||
                manifest.Lineage.CampaignId != h1Namespace.CampaignId ||
                purpose.BootstrapId != h1Namespace.BootstrapId ||
                purpose.HostSteamId != h1Namespace.HostSteamId ||
                purpose.AcceptedRosterCount < 1 ||
                purpose.AcceptedRosterCount > CheckpointManifest.MaxActivePlayers ||
                manifest.HistoryFrontier == null ||
                manifest.CharacterCount != 1 || manifest.ActivePlayerCount != 1 ||
                manifest.GetActivePlayer(0) != purpose.HostSteamId ||
                manifest.GetCharacter(0).SteamId != purpose.HostSteamId ||
                manifest.GetCharacter(0).Revision != 1UL)
                return false;

            var roster = new ulong[purpose.AcceptedRosterCount];
            for (int i = 0; i < roster.Length; i++)
                roster[i] = purpose.GetAcceptedRosterMember(i);
            if (!h1Namespace.MatchesRoster(roster, purpose.HostSteamId))
            {
                refusal = "the committed H1 roster no longer matched the exact durable claim";
                return false;
            }

            byte[] nativeData = ReadRole(h1Snapshot, CheckpointComponentKind.NativeData);
            byte[] nativeInfo = ReadRole(h1Snapshot, CheckpointComponentKind.NativeInfo);
            byte[] positionsBytes = ReadRole(h1Snapshot, CheckpointComponentKind.NativePositions);
            byte[] grantLedger = ReadRole(h1Snapshot, CheckpointComponentKind.GrantLedger);
            byte[] hostCapsule = ReadCharacter(h1Snapshot, purpose.HostSteamId);
            if (nativeData == null || nativeInfo == null || positionsBytes == null ||
                grantLedger == null || hostCapsule == null)
            {
                refusal = "the exact committed H1 components could not be read";
                return false;
            }

            if (!CheckpointCharacterPositionsCodec.TryDecode(positionsBytes,
                    out CheckpointCharacterPositions positions, out _) ||
                positions == null || positions.PlayerCount != 1 ||
                positions.GetPlayer(0).SteamId != purpose.HostSteamId ||
                !positions.GetPlayer(0).IsHost)
            {
                refusal = "the committed H1 positions were not exactly one saved-host row";
                return false;
            }

            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(hostCapsule,
                    out CampaignCharacterRecordFrame hostFrame, out _) ||
                hostFrame == null ||
                hostFrame.EncodingVersion != CampaignCharacterRecordCodec.CapsuleV2Version ||
                hostFrame.SteamId != purpose.HostSteamId ||
                hostFrame.CharacterRevision != 1UL ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(hostFrame.ProfileFormatVersion) ||
                hostFrame.GrantReceipts == null || hostFrame.GrantReceipts.Count != 0 ||
                hostFrame.ArtifactProjections == null || hostFrame.ArtifactProjections.Count != 0)
            {
                refusal = "the committed H1 host capsule was not the exact fresh revision-one record";
                return false;
            }
            byte[] hostBody = hostFrame.GetProfileBody();
            if (hostBody == null || hostBody.Length == 0) return false;

            inputs = new H1Inputs
            {
                Manifest = manifest,
                BootstrapId = purpose.BootstrapId,
                HostSteamId = purpose.HostSteamId,
                AcceptedRoster = roster,
                NativeData = nativeData,
                NativeInfo = nativeInfo,
                GrantLedger = grantLedger,
                HostBody = hostBody,
                PositionSlot = positions.Slot,
                HostPosition = positions.GetPlayer(0)
            };
            refusal = string.Empty;
            return true;
        }

        private static bool TryFreezeEntrants(H1Inputs inputs,
            IReadOnlyList<NativeBootstrapH2EntrantAdmission> entrants, object exactOwner,
            CampaignRevisionReference h1Reference,
            out NativeBootstrapH2EntrantAdmission[] frozen, out string refusal)
        {
            frozen = null;
            refusal = "the admitted entrants did not exactly cover the accepted H1 roster";
            int expected = inputs.AcceptedRoster.Length - 1;
            if (entrants.Count != expected) return false;
            var byOwner = new SortedDictionary<ulong, NativeBootstrapH2EntrantAdmission>();
            for (int i = 0; i < entrants.Count; i++)
            {
                NativeBootstrapH2EntrantAdmission entrant = entrants[i];
                if (entrant == null || entrant.OwnerSteamId == 0UL ||
                    entrant.OwnerSteamId == inputs.HostSteamId ||
                    Array.BinarySearch(inputs.AcceptedRoster, entrant.OwnerSteamId) < 0 ||
                    byOwner.ContainsKey(entrant.OwnerSteamId) ||
                    !entrant.IsBoundTo(exactOwner, inputs.BootstrapId, h1Reference))
                    return false;
                // Every fresh entrant starts at the campaign's committed saved-host
                // default position, independently of the caller-supplied floats.
                if (!SameBits(entrant.X, inputs.HostPosition.X) ||
                    !SameBits(entrant.Y, inputs.HostPosition.Y) ||
                    !SameBits(entrant.Z, inputs.HostPosition.Z))
                {
                    refusal = "an admitted entrant is not at the exact H1 saved-host position";
                    return false;
                }
                byOwner.Add(entrant.OwnerSteamId, entrant);
            }
            if (byOwner.Count != expected) return false;
            frozen = new NativeBootstrapH2EntrantAdmission[byOwner.Count];
            byOwner.Values.CopyTo(frozen, 0);
            refusal = string.Empty;
            return true;
        }

        private static bool TryCreateComponents(H1Inputs inputs,
            CampaignRevisionReference h1Reference,
            NativeBootstrapH2EntrantAdmission[] entrants,
            out CheckpointManifest manifest,
            out Dictionary<CheckpointComponentKind, byte[]> components,
            out Dictionary<ulong, byte[]> capsules,
            out CheckpointCharacterReference[] characters, out ulong[] roster,
            out string refusal)
        {
            manifest = null;
            components = null;
            capsules = null;
            characters = null;
            roster = null;
            refusal = "the exact EnrollmentComplete H2 components were not admitted";
            try
            {
                if (!CampaignLineage.TryContinue(h1Reference,
                        out CampaignLineage lineage, out _) ||
                    lineage.Kind != CampaignLineageKind.Continue ||
                    lineage.Revision != 2UL ||
                    !inputs.Manifest.HistoryFrontier.TryAppend(h1Reference,
                        out CheckpointHistoryFrontier history, out _, out _))
                    return false;
                var peaks = new CheckpointHistoryNode[history.PeakCount];
                for (int i = 0; i < peaks.Length; i++) peaks[i] = history.GetPeak(i);

                if (!CheckpointBootstrapPurpose.TryCreate(
                        CheckpointBootstrapPhase.EnrollmentComplete,
                        inputs.BootstrapId, inputs.HostSteamId, inputs.AcceptedRoster,
                        out CheckpointBootstrapPurpose purpose, out _))
                    return false;

                // The host's character advances one revision without new
                // content: H1 and H2 both precede any gameplay release.
                byte[] hostBody = (byte[])inputs.HostBody.Clone();
                if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(
                        inputs.HostSteamId, 2UL, Hash(hostBody),
                        out CampaignCharacterArtifactProjectionSection hostArtifacts, out _) ||
                    !CampaignCharacterRecordCodec.TryEncodeCapsuleV2(inputs.HostSteamId, 2UL,
                        CampaignCharacterRecordCodec.FormatOfProfileBody(hostBody), hostBody,
                        CampaignCharacterCapsuleGrantReceipts.CreateEmpty(inputs.HostSteamId, 2UL),
                        hostArtifacts, out CampaignCharacterRecordFrame hostFrame, out _) ||
                    hostFrame == null ||
                    !hostFrame.TryGetBlobReference(out CheckpointBlobReference hostBlob, out _) ||
                    !CheckpointCharacterReference.TryCreate(inputs.HostSteamId, 2UL,
                        hostBlob, out CheckpointCharacterReference hostCharacter, out _))
                    return false;

                capsules = new Dictionary<ulong, byte[]>
                {
                    [inputs.HostSteamId] = hostFrame.GetEncodedBytes()
                };
                var characterList = new List<CheckpointCharacterReference> { hostCharacter };
                var positionRows = new List<CheckpointCharacterPosition>
                {
                    new CheckpointCharacterPosition(inputs.HostSteamId, true,
                        inputs.HostPosition.X, inputs.HostPosition.Y, inputs.HostPosition.Z)
                };
                var participants = new List<MutationReceiptParticipantRevision>();
                for (int i = 0; i < entrants.Length; i++)
                {
                    NativeBootstrapH2EntrantAdmission entrant = entrants[i];
                    byte[] capsule = entrant.CopyCapsule();
                    if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsule,
                            out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                        frame.SteamId != entrant.OwnerSteamId ||
                        frame.CharacterRevision != 1UL ||
                        !BytesEqual(Hash(frame.GetProfileBody()),
                            entrant.CopyProfileBodyDigest()) ||
                        !frame.TryGetBlobReference(out CheckpointBlobReference blob, out _) ||
                        !CheckpointCharacterReference.TryCreate(entrant.OwnerSteamId, 1UL,
                            blob, out CheckpointCharacterReference character, out _))
                        return false;
                    capsules.Add(entrant.OwnerSteamId, capsule);
                    characterList.Add(character);
                    positionRows.Add(new CheckpointCharacterPosition(entrant.OwnerSteamId,
                        false, entrant.X, entrant.Y, entrant.Z));
                }

                // Receipt participants and position rows are canonical only
                // in ascending Steam-ID order; the host is an ordinary member.
                positionRows.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
                characterList.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
                for (int i = 0; i < characterList.Count; i++)
                {
                    ulong actor = characterList[i].SteamId;
                    MutationReceiptParticipantRevision participant;
                    bool created = actor == inputs.HostSteamId
                        ? MutationReceiptParticipantRevision.TryCreate(actor, 1UL, 2UL,
                            out participant)
                        : MutationReceiptParticipantRevision.TryCreateEnrollment(actor,
                            out participant);
                    if (!created || participant == null) return false;
                    participants.Add(participant);
                }

                string savedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                if (!CheckpointCharacterPositionsCodec.TryEncode(inputs.PositionSlot,
                        savedAtUtc, positionRows, out CheckpointCharacterPositions positions,
                        out _) || positions == null ||
                    !MutationReceipts.TryCreateClosedInterval(h1Reference, lineage,
                        participants, ActorOperationJournal.CreateEmpty(),
                        ActorOperationTerminalReceiptSet.CreateEmpty(),
                        out MutationReceipts receipts, out _) ||
                    !MutationReceiptsCodec.TryEncode(receipts, out byte[] mutationBytes, out _))
                    return false;

                byte[] positionBytes = positions.GetEncodedBytes();
                if (!CheckpointBlobReference.TryCreate(CheckpointCharacterPositionsCodec.Version,
                        (ulong)positionBytes.Length, Hash(positionBytes),
                        out CheckpointBlobReference positionReference, out _) ||
                    !CheckpointBlobReference.TryCreate(MutationReceiptsCodec.Version,
                        (ulong)mutationBytes.Length, Hash(mutationBytes),
                        out CheckpointBlobReference mutationReference, out _))
                    return false;

                roster = (ulong[])inputs.AcceptedRoster.Clone();
                characters = characterList.ToArray();
                // The native bytes are H1's, so H1's digest set describes them. A parent with no
                // set keeps the retained layout (an open decision; see the report).
                bool h2Created = inputs.Manifest.HasRootMemberDigests
                    ? CheckpointManifest.TryCreateWithRootDigests(lineage,
                        inputs.Manifest.NativeData, inputs.Manifest.NativeInfo,
                        positionReference, inputs.Manifest.GrantLedger, mutationReference,
                        characters, roster, inputs.Manifest.HistoryStartRevision, peaks,
                        purpose, inputs.Manifest.RootMemberDigests, out manifest, out _)
                    : CheckpointManifest.TryCreateWithBootstrapPurpose(lineage,
                        inputs.Manifest.NativeData, inputs.Manifest.NativeInfo,
                        positionReference, inputs.Manifest.GrantLedger, mutationReference,
                        characters, roster, inputs.Manifest.HistoryStartRevision, peaks,
                        purpose, out manifest, out _);
                if (!h2Created || manifest == null ||
                    !CheckpointManifestSelection.TryValidateHistoryTransition(
                        manifest, inputs.Manifest, h1Reference, out _))
                {
                    manifest = null;
                    return false;
                }

                components = new Dictionary<CheckpointComponentKind, byte[]>
                {
                    [CheckpointComponentKind.NativeData] = (byte[])inputs.NativeData.Clone(),
                    [CheckpointComponentKind.NativeInfo] = (byte[])inputs.NativeInfo.Clone(),
                    [CheckpointComponentKind.NativePositions] = positionBytes,
                    [CheckpointComponentKind.GrantLedger] = (byte[])inputs.GrantLedger.Clone(),
                    [CheckpointComponentKind.MutationReceipts] = mutationBytes
                };
                Dictionary<CheckpointComponentKind, byte[]> ownedComponents = components;
                Dictionary<ulong, byte[]> ownedCapsules = capsules;
                if (!CheckpointContentVerifier.TryVerify(manifest,
                        component => OpenComponent(ownedComponents, ownedCapsules, component),
                        out _, out _))
                {
                    manifest = null;
                    return false;
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                manifest = null;
                components = null;
                capsules = null;
                characters = null;
                roster = null;
                return false;
            }
        }

        private static Stream OpenComponent(
            IDictionary<CheckpointComponentKind, byte[]> components,
            IDictionary<ulong, byte[]> capsules,
            CheckpointComponentReference component)
        {
            if (components == null || capsules == null || component == null) return null;
            byte[] payload;
            if (component.Kind == CheckpointComponentKind.CharacterState)
            {
                if (!capsules.TryGetValue(component.SteamId, out payload)) return null;
            }
            else if (!components.TryGetValue(component.Kind, out payload))
                return null;
            return payload == null ? null : new MemoryStream((byte[])payload.Clone(), false);
        }

        private static byte[] ReadRole(CheckpointCommittedSnapshot snapshot,
            CheckpointComponentKind kind)
        {
            CheckpointManifest manifest = snapshot.Manifest;
            for (int i = 0; i < manifest.ComponentCount; i++)
            {
                CheckpointComponentReference component = manifest.GetComponent(i);
                if (component.Kind != kind) continue;
                using (Stream source = snapshot.OpenComponentRead(component))
                    return ReadBounded(source, component.Blob.ByteLength);
            }
            return null;
        }

        private static byte[] ReadCharacter(CheckpointCommittedSnapshot snapshot,
            ulong steamId)
        {
            if (!snapshot.Manifest.TryGetCharacter(steamId,
                    out CheckpointCharacterReference character) || character == null)
                return null;
            using (Stream source = snapshot.OpenCharacterRead(steamId))
                return ReadBounded(source, character.State.ByteLength);
        }

        private static byte[] ReadBounded(Stream source, ulong declaredLength)
        {
            if (source == null || declaredLength == 0UL ||
                declaredLength > CheckpointManifest.MaxNativeDataBytes)
                return null;
            var bytes = new byte[(int)declaredLength];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = source.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0) return null;
                offset += read;
            }
            return source.ReadByte() < 0 ? bytes : null;
        }

        private static byte[] Hash(byte[] value)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static bool SameBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }

        /// <summary>
        /// Immutable facts read from one exact committed H1: bootstrap
        /// identity, saved host, frozen roster, saved-host position, and the
        /// exact committed host body. Only <see cref="TryRead"/> mints them, so
        /// the host recipe proof can only ever compare against the committed
        /// H1 body. Content only: no enrollment or publication authority.
        /// </summary>
        internal sealed class NativeBootstrapH1BootstrapFacts
        {
            private readonly ulong[] roster;
            private readonly byte[] hostBody;

            private NativeBootstrapH1BootstrapFacts(CampaignRevisionReference h1Reference,
                Guid bootstrapId, ulong hostSteamId, ulong[] acceptedRoster, float x,
                float y, float z, byte[] exactHostBody)
            {
                H1Reference = h1Reference;
                BootstrapId = bootstrapId;
                HostSteamId = hostSteamId;
                roster = (ulong[])acceptedRoster.Clone();
                X = x;
                Y = y;
                Z = z;
                hostBody = (byte[])exactHostBody.Clone();
            }

            internal CampaignRevisionReference H1Reference { get; }
            internal Guid BootstrapId { get; }
            internal ulong HostSteamId { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            internal int RosterCount => roster.Length;
            internal ulong[] CopyRoster() => (ulong[])roster.Clone();
            internal byte[] CopyHostBody() => (byte[])hostBody.Clone();

            /// <summary>
            /// Reopens the exact H1 as the current head under the caller's
            /// fence and reads its facts.
            /// </summary>
            internal static bool TryRead(NativeBootstrapH1Namespace h1Namespace,
                CampaignRevisionReference h1Reference,
                ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
                out NativeBootstrapH1BootstrapFacts facts, out string refusal)
            {
                facts = null;
                refusal = "the committed H1 bootstrap facts could not be read";
                if (h1Namespace == null || h1Reference == null || underlyingFiles == null ||
                    liveOwnerFence == null || h1Reference.CampaignId != h1Namespace.CampaignId ||
                    h1Reference.Revision != 1UL)
                    return false;
                var fence = new NativeBootstrapH2OperationFence(h1Namespace, h1Reference,
                    Guid.Empty, Guid.Empty, liveOwnerFence, underlyingFiles);
                var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                    fence.IsLiveCurrent);
                CheckpointCommittedSnapshot h1Snapshot = null;
                try
                {
                    using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsLiveCurrent))
                    {
                        if (!fence.IsLiveCurrent() ||
                            !CheckpointPublicationStore.TryOpenCommitted(h1Namespace.StoreRoot,
                                h1Reference, fencedFiles, out h1Snapshot, out _) ||
                            h1Snapshot == null || !h1Snapshot.Reference.Equals(h1Reference) ||
                            !TryReadH1Inputs(h1Namespace, h1Snapshot, out H1Inputs inputs,
                                out refusal) || !fence.IsLiveCurrent())
                        {
                            if (string.IsNullOrEmpty(refusal))
                                refusal = "the exact committed H1 could not be reopened as the current head";
                            return false;
                        }
                        facts = new NativeBootstrapH1BootstrapFacts(h1Reference,
                            inputs.BootstrapId, inputs.HostSteamId, inputs.AcceptedRoster,
                            inputs.HostPosition.X, inputs.HostPosition.Y,
                            inputs.HostPosition.Z, inputs.HostBody);
                        refusal = string.Empty;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    facts = null;
                    refusal = "the committed H1 bootstrap facts failed safely: " + ex.GetType().Name;
                    return false;
                }
                finally
                {
                    try { h1Snapshot?.Dispose(); }
                    catch (Exception) { }
                }
            }

#if NATIVE_BOOTSTRAP_H2_FACTS_TEST_SEAM
            /// <summary>Test-only facts for recipe-proof unit tests without a store.</summary>
            internal static NativeBootstrapH1BootstrapFacts CreateForRecipeProofTests(
                CampaignRevisionReference h1Reference, Guid bootstrapId, ulong hostSteamId,
                ulong[] acceptedRoster, float x, float y, float z, byte[] exactHostBody) =>
                new NativeBootstrapH1BootstrapFacts(h1Reference, bootstrapId, hostSteamId,
                    acceptedRoster, x, y, z, exactHostBody);
#endif
        }
    }

    internal sealed class NativeBootstrapH2PublicationReceipt : IDisposable
    {
        private CheckpointCommittedSnapshot snapshot;

        internal NativeBootstrapH2PublicationReceipt(Guid storeId,
            CampaignRevisionReference h1Reference, CampaignRevisionReference reference,
            CheckpointCommittedSnapshot ownedSnapshot)
        {
            StoreId = storeId;
            H1Reference = h1Reference ?? throw new ArgumentNullException(nameof(h1Reference));
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            snapshot = ownedSnapshot ?? throw new ArgumentNullException(nameof(ownedSnapshot));
        }

        internal Guid StoreId { get; }
        internal CampaignRevisionReference H1Reference { get; }
        internal CampaignRevisionReference Reference { get; }
        internal CheckpointCommittedSnapshot Snapshot => snapshot;

        public void Dispose()
        {
            CheckpointCommittedSnapshot owned = snapshot;
            snapshot = null;
            try { owned?.Dispose(); }
            catch (Exception)
            {
                // Retirement is unconditional cleanup; the immutable reference
                // remains durable evidence and never revives a retired owner.
            }
        }
    }

    /// <summary>
    /// Live currency for one H2 operation: the caller's owner fence plus the
    /// exact H1 namespace claim. After an uncertain publication only the exact
    /// H2 transaction (journal or committed head) may continue recovery.
    /// </summary>
    internal sealed class NativeBootstrapH2OperationFence
    {
        internal static long IsLiveCurrentCallCount;
        internal static long IsLiveCurrentElapsedTicks;

        private readonly NativeBootstrapH1Namespace h1Namespace;
        private readonly CampaignRevisionReference h1Reference;
        private readonly Guid operationId;
        private readonly Guid stageId;
        private readonly Func<bool> liveFence;
        private readonly ICheckpointPublicationFiles files;
        private CampaignRevisionReference recoveryReference;
        private bool recoveryEnabled;

        internal NativeBootstrapH2OperationFence(NativeBootstrapH1Namespace ownedNamespace,
            CampaignRevisionReference exactH1Reference, Guid exactOperationId,
            Guid exactStageId, Func<bool> ownedLiveFence,
            ICheckpointPublicationFiles ownedFiles)
        {
            h1Namespace = ownedNamespace;
            h1Reference = exactH1Reference;
            operationId = exactOperationId;
            stageId = exactStageId;
            liveFence = ownedLiveFence;
            files = ownedFiles;
        }

        internal bool IsCurrent()
        {
            if (recoveryEnabled) return IsRecoveryCurrent();
            return IsLiveCurrent();
        }

        internal bool IsLiveCurrent()
        {
            long startedTimestamp = Stopwatch.GetTimestamp();
            try
            {
                if (liveFence == null || h1Namespace == null || h1Reference == null ||
                    files == null || !liveFence()) return false;
                // The claim is read once through the raw, non-recursive
                // evidence files, exactly as recovery reads it, between the
                // two live fences. Until now every stream operation of that
                // read paid its own live fence (fifteen evaluations per check).
                if (!h1Namespace.IsExactClaim(files)) return false;
                return liveFence();
            }
            catch (Exception) { return false; }
            finally
            {
                Interlocked.Increment(ref IsLiveCurrentCallCount);
                Interlocked.Add(ref IsLiveCurrentElapsedTicks,
                    Stopwatch.GetTimestamp() - startedTimestamp);
            }
        }

        internal void EnableExactRecovery(CampaignRevisionReference reference)
        {
            recoveryReference = reference;
            recoveryEnabled = reference != null && h1Namespace != null &&
                operationId != Guid.Empty && stageId != Guid.Empty &&
                reference.CampaignId == h1Namespace.CampaignId &&
                reference.Revision == 2UL;
        }

        internal bool IsRecoveryCurrent()
        {
            if (!recoveryEnabled || h1Namespace == null || files == null ||
                recoveryReference == null) return false;
            try
            {
                // Raw, non-recursive reads bracket the journal inspection so a
                // substituted same-campaign journal cannot borrow this owner.
                return h1Namespace.IsExactClaim(files) &&
                    IsExactRecoveryTransactionPresent() &&
                    h1Namespace.IsExactClaim(files) &&
                    IsExactRecoveryTransactionPresent();
            }
            catch (Exception) { return false; }
        }

        private bool IsExactRecoveryTransactionPresent()
        {
            string journalPath = CheckpointPublicationStore.JournalPath(
                h1Namespace.StoreRoot, h1Namespace.CampaignId);
            if (files.DirectoryExists(journalPath)) return false;
            if (files.FileExists(journalPath))
            {
                byte[] bytes;
                using (Stream stream = files.OpenRead(journalPath))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length < 5 ||
                        stream.Length > CheckpointPublicationJournal.MaxEncodedSize)
                        return false;
                    bytes = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0) throw new EndOfStreamException();
                        offset += read;
                    }
                }
                return CheckpointPublicationJournal.TryDecode(bytes,
                        out CheckpointPublicationJournal journal, out _) &&
                    journal.OperationId == operationId &&
                    journal.StageId == stageId &&
                    journal.ExpectedParent != null &&
                    journal.ExpectedParent.Equals(h1Reference) &&
                    !journal.IsFork && journal.ObservedSourceHead == null &&
                    journal.Candidate.Equals(recoveryReference);
            }

            return CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                       h1Namespace.CampaignId,
                       out CampaignRevisionReference head, out _) &&
                head != null && head.Equals(recoveryReference);
        }

        internal bool CanReadCommitted(CampaignRevisionReference reference)
        {
            if (reference == null || recoveryEnabled && !reference.Equals(recoveryReference))
                return false;
            return recoveryEnabled ? IsRecoveryCurrent() : IsLiveCurrent();
        }
    }
}
