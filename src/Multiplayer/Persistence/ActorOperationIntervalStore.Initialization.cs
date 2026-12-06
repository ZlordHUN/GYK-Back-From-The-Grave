using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal static partial class ActorOperationIntervalStore
    {
        // Bound witness reads and transition validation for delayed first birth.
        // A source farther away remains migration/recovery-required.
        internal const ulong MaximumInitializationSeedAncestryDepth =
            ActorOperationIntervalLifecycleStore.MaximumSeedAncestryDepth;

        internal sealed partial class WriterSession
        {
            /// <summary>
            /// Creates or resumes the content-only initial interval for the exact
            /// selected source activation. This does not grant live actor or
            /// gameplay authority.
            /// </summary>
            internal bool TryInitializeContentOnly(
                ActiveCampaignSelectionMutationLease selectionLease,
                out ActorOperationIntervalState state,
                out ActorOperationIntervalFailure failure)
            {
                lock (gate)
                {
                    state = null;
                    if (!IsOpen)
                    {
                        failure = ActorOperationIntervalFailure.WriterBusy;
                        return false;
                    }
                    return TryInitializeContentOnlyCore(this, selectionLease,
                        CaptureWriterIdentity(), out state, out failure);
                }
            }
        }

        private static bool TryInitializeContentOnlyCore(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease, object originalWriter,
            out ActorOperationIntervalState state, out ActorOperationIntervalFailure failure)
        {
            state = null;
            failure = ActorOperationIntervalFailure.InitializationRequired;
            if (session == null || originalWriter == null || selectionLease == null ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !CheckWriterSelectionDuringMutation(session, selectionLease, out failure) ||
                !TryReadBoundLifecycle(session, selectionLease,
                    out ActorOperationIntervalLifecycleRecord lifecycle,
                    out byte[] lifecycleBytes, out ActorOperationIntervalEnrollmentSeed seed,
                    out byte[] selectionBytes, out failure)) return false;

            if (lifecycle.State == ActorOperationIntervalLifecycleState.Initialized)
            {
                if (!TryCompleteInitializationMarker(session, selectionLease, originalWriter,
                        lifecycle, seed, selectionBytes, out failure) ||
                    !TryOpenFinishedCore(session, selectionLease, originalWriter,
                        false, false, out state, out failure))
                {
                    state = null;
                    return false;
                }
                return true;
            }
            if (lifecycle.State != ActorOperationIntervalLifecycleState.Reserved &&
                lifecycle.State != ActorOperationIntervalLifecycleState.BirthPending)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }

            if (!ActorOperationIntervalLifecycleCodec.TryEncodeSeed(seed,
                    out byte[] sourceSeedBytes) ||
                ActorOperationIntervalLifecycleStore.EncodeUsedRecord(seed,
                    lifecycle.SelectionGeneration, selectionBytes,
                    lifecycle.GetSourceSeedDigest(), out _) is not byte[] usedRecordBytes ||
                !TryReaffirmExistingInitializationRecord(session, selectionLease,
                    originalWriter,
                    ActorOperationIntervalLifecycleStore.SeedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId), sourceSeedBytes,
                    session.StoreRoot, ActorOperationIntervalLifecycleCodec.MaximumSeedBytes,
                    out failure) ||
                !TryReaffirmExistingInitializationRecord(session, selectionLease,
                    originalWriter,
                    ActorOperationIntervalLifecycleStore.UsedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId), usedRecordBytes,
                    session.StoreRoot, ActorOperationIntervalLifecycleStore.MaximumUsedBytes,
                    out failure)) return false;

            if (!selectionLease.TryOpenCurrentSnapshotForInitializedInterval(
                    out CheckpointCommittedSnapshot snapshot) || snapshot == null)
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            ActorOperationIntervalBirth birth;
            byte[] birthBytes, claimBytes, initialAnchorBytes, intentBytes, pendingBytes;
            Guid attemptId;
            using (snapshot)
            {
                // Fresh enrollment base is a content-only bootstrap precursor.
                // Refuse before opening any character/native metadata.
                if (snapshot.Manifest.IsFreshEnrollmentBase)
                {
                    failure = ActorOperationIntervalFailure.InitializationRequired;
                    return false;
                }
                if (!TryValidateSeedSourceForCurrentHead(seed, snapshot,
                        session.StoreRoot, session.Files))
                {
                    failure = ActorOperationIntervalFailure.InitializationRequired;
                    return false;
                }
                if (!TryDeriveActiveDescriptors(snapshot.Manifest,
                        out ActorOperationIntervalCharacterDescriptor[] descriptors,
                        out ulong[] actors))
                {
                    failure = ActorOperationIntervalFailure.InvalidBirth;
                    return false;
                }
                if (!CheckWriterSelectionDuringMutation(session, selectionLease, out failure) ||
                    !snapshot.Reference.Equals(selectionLease.CurrentHead))
                {
                    failure = ActorOperationIntervalFailure.SelectionChanged;
                    return false;
                }

                if (!ActorOperationIntervalLifecycleStore.TryReadInitializationIntent(session.Files, session.StoreRoot,
                        session.CampaignId, lifecycle.LifecycleId, out intentBytes,
                        out bool intentPresent))
                {
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                    return false;
                }
                if (intentPresent)
                {
                    if (!TryDecodeAndValidateInitializationIntent(intentBytes,
                            lifecycle, seed, selectionLease, selectionBytes, descriptors,
                            actors, out birth, out birthBytes, out claimBytes,
                            out initialAnchorBytes, out pendingBytes, out attemptId,
                            out Guid reservationOperationId, out Guid reservationStageId) ||
                        lifecycle.State == ActorOperationIntervalLifecycleState.Reserved &&
                            HasAnyInitializationCanonicalEvidence(session, selectionLease,
                                birth, out failure))
                    {
                        if (failure == ActorOperationIntervalFailure.None)
                            failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    if (!TryReaffirmExistingInitializationRecord(session, selectionLease,
                            originalWriter,
                            ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                                session.StoreRoot, session.CampaignId, lifecycle.LifecycleId),
                            intentBytes, session.StoreRoot,
                            ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes,
                            out failure)) return false;
                    if (!TryReserveInitializationPublication(session, selectionLease,
                            birth, reservationOperationId, reservationStageId, out failure)) return false;
                    if (lifecycle.State == ActorOperationIntervalLifecycleState.Reserved)
                    {
                        if (!CheckWriterSelectionDuringMutation(session, selectionLease,
                            out failure) ||
                            !ActorOperationIntervalLifecycleStore.TryWriteInitializedTransition(
                                session, selectionLease, originalWriter,
                                ActorOperationIntervalLifecycleStore.LifecyclePath(
                                    session.CatalogRoot, session.CampaignId),
                                lifecycleBytes, pendingBytes) ||
                            !CheckWriterSelectionDuringMutation(session, selectionLease,
                                out failure))
                        {
                            if (failure == ActorOperationIntervalFailure.None)
                                failure = ActorOperationIntervalFailure.StorageFailure;
                            return false;
                        }
                        if (!ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(pendingBytes,
                                out lifecycle))
                        {
                            failure = ActorOperationIntervalFailure.CorruptRecord;
                            return false;
                        }
                        lifecycleBytes = pendingBytes;
                    }
                }
                else
                {
                    if (lifecycle.State != ActorOperationIntervalLifecycleState.Reserved ||
                        !TryCreateInitializationIntent(session, selectionLease, lifecycle,
                            seed, selectionBytes, descriptors, actors,
                            out birth, out birthBytes, out claimBytes, out initialAnchorBytes,
                            out intentBytes, out pendingBytes, out attemptId,
                        out Guid reservationOperationId, out Guid reservationStageId))
                    {
                        failure = lifecycle.State == ActorOperationIntervalLifecycleState.Reserved
                            ? ActorOperationIntervalFailure.RecoveryRequired
                            : ActorOperationIntervalFailure.CorruptRecord;
                        return false;
                    }
                    if (HasAnyInitializationCanonicalEvidence(session, selectionLease,
                            birth, out failure))
                    {
                        if (failure == ActorOperationIntervalFailure.None)
                            failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    // No intent is installed yet, so nothing was built on an earlier
                    // attempt's temporary intent, complete or cut short. Its bytes
                    // differ from this attempt's, so move it aside before writing.
                    QuarantineTornPendingSiblings(session.Files, session.StoreRoot,
                        ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                            session.StoreRoot, session.CampaignId, lifecycle.LifecycleId),
                        intentBytes,
                        ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes,
                        abandonedAttempt: true);
                    if (!TryWriteInitializationIntent(session, selectionLease,
                            lifecycle.LifecycleId, intentBytes, out failure))
                    {
                        return false;
                    }
                    if (!TryReserveInitializationPublication(session, selectionLease,
                            birth, reservationOperationId, reservationStageId, out failure))
                    {
                        return false;
                    }
                    if (!CheckWriterSelectionDuringMutation(session, selectionLease,
                            out failure) ||
                        !ActorOperationIntervalLifecycleStore.TryWriteInitializedTransition(
                            session, selectionLease, originalWriter,
                            ActorOperationIntervalLifecycleStore.LifecyclePath(
                                session.CatalogRoot, session.CampaignId),
                            lifecycleBytes, pendingBytes) ||
                        !CheckWriterSelectionDuringMutation(session, selectionLease,
                            out failure))
                    {
                        if (failure == ActorOperationIntervalFailure.None)
                            failure = ActorOperationIntervalFailure.RecoveryRequired;
                        return false;
                    }
                    if (!ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(pendingBytes,
                            out lifecycle))
                    {
                        failure = ActorOperationIntervalFailure.CorruptRecord;
                        return false;
                    }
                    lifecycleBytes = pendingBytes;
                }
            }

            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, birth.IntervalId, birth.BaseHead);
            if (!TryEnsureInitializationDirectories(session, selectionLease, paths,
                    out failure)) return false;
            if (!TryWriteInitializationRecord(session, selectionLease, paths.Birth,
                    birthBytes, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBirthBytes, out failure)) return false;
            if (!TryWriteInitializationRecord(session, selectionLease, paths.BaseClaim,
                    claimBytes, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBaseClaimBytes, out failure)) return false;
            if (!TryWriteInitializationRecord(session, selectionLease, paths.CatalogAnchor,
                    initialAnchorBytes, session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes, out failure)) return false;

            if (!TryLoadAnchoredCore(session, selectionLease, true, true, false,
                    out ActorOperationIntervalState initialState, out byte[] reopenedAnchorBytes,
                    out List<byte[]> anchorHistory, out _, out failure) ||
                initialState == null || initialState.Snapshot.Sequence != 1 ||
                initialState.Snapshot.Journal.Count != 0 ||
                !ActorOperationIntervalCodec.BytesEqual(
                    ActorOperationIntervalBirth.Digest(initialState.Birth),
                    ActorOperationIntervalBirth.Digest(birth)) ||
                !ActorOperationIntervalCodec.BytesEqual(reopenedAnchorBytes,
                    initialAnchorBytes) || anchorHistory == null || anchorHistory.Count != 1 ||
                !ActorOperationIntervalCodec.BytesEqual(anchorHistory[0], initialAnchorBytes))
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!TryFinishBirthPending(session, selectionLease, originalWriter,
                    lifecycle, seed, selectionBytes, birth, birthBytes, claimBytes,
                    initialAnchorBytes, intentBytes, pendingBytes, out failure))
                return false;
            if (!TryOpenFinishedCore(session, selectionLease, originalWriter,
                    false, false, out state, out failure))
            { state = null; return false; }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryReadBoundLifecycle(WriterSession session,
            ActiveCampaignSelectionMutationLease selectionLease,
            out ActorOperationIntervalLifecycleRecord lifecycle, out byte[] lifecycleBytes,
            out ActorOperationIntervalEnrollmentSeed seed, out byte[] selectionBytes,
            out ActorOperationIntervalFailure failure)
        {
            lifecycle = null; lifecycleBytes = null; seed = null; selectionBytes = null;
            failure = ActorOperationIntervalFailure.InitializationRequired;
            if (session == null || selectionLease == null ||
                selectionLease.CampaignId != session.CampaignId ||
                selectionLease.StoreId != session.StoreId ||
                !string.Equals(Path.GetFullPath(selectionLease.CatalogRoot),
                    Path.GetFullPath(session.CatalogRoot), StringComparison.Ordinal) ||
                !selectionLease.TryGetCapturedSelectionRecordBytes(out selectionBytes) ||
                !ActiveCampaignSelectionCodec.TryDecode(selectionBytes,
                    out ActiveCampaignSelectionRecord selection) ||
                selection.FormatVersion != ActiveCampaignSelectionCodec.ActivationFormatVersion ||
                selection.InitializationLifecycleId == Guid.Empty ||
                !ActorOperationIntervalLifecycleStore.TryReadLifecycle(session.Files,
                    session.CatalogRoot, session.CampaignId, out lifecycle,
                    out lifecycleBytes, out bool present) || !present || lifecycle == null ||
                lifecycle.LifecycleId != selection.InitializationLifecycleId ||
                lifecycle.CampaignId != selection.CampaignId || lifecycle.StoreId != selection.StoreId ||
                lifecycle.SelectionGeneration != selection.Generation ||
                lifecycle.AnchorKind != selection.AnchorKind ||
                !lifecycle.SelectionAnchor.Equals(selection.AnchorReference) ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetAnchorDigest(),
                    selection.GetEvidenceDigest()) ||
                lifecycle.SourceSeedId != selection.InitializationLifecycleId ||
                !ActorOperationIntervalLifecycleStore.TryReadSeed(session.Files,
                    session.StoreRoot, session.CampaignId, lifecycle.SourceSeedId,
                    lifecycle.GetSourceSeedDigest(), out seed) ||
                seed.StoreId != selection.StoreId || seed.CampaignId != selection.CampaignId ||
                seed.AnchorKind != selection.AnchorKind ||
                seed.SourceKind != (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit
                    ? ActorOperationIntervalEnrollmentSourceKind.LocalCommit
                    : ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall) ||
                !ActorOperationIntervalLifecycleStore.TryReadUsedRecord(session.Files,
                    session.StoreRoot, session.CampaignId, lifecycle.SourceSeedId,
                    selectionBytes))
            {
                lifecycle = null; lifecycleBytes = null; seed = null; selectionBytes = null;
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryDeriveActiveDescriptors(CheckpointManifest manifest,
            out ActorOperationIntervalCharacterDescriptor[] descriptors, out ulong[] actors)
        {
            descriptors = null; actors = null;
            if (manifest == null || manifest.IsFreshEnrollmentBase ||
                manifest.ActivePlayerCount < 1 ||
                manifest.ActivePlayerCount > ActorOperationIntervalBirth.AbsoluteMaximumParticipantCount)
                return false;
            var ownedDescriptors = new ActorOperationIntervalCharacterDescriptor[manifest.ActivePlayerCount];
            var ownedActors = new ulong[manifest.ActivePlayerCount];
            ulong prior = 0;
            for (int i = 0; i < ownedActors.Length; i++)
            {
                ulong actor = manifest.GetActivePlayer(i);
                if (actor == 0 || actor <= prior ||
                    !manifest.TryGetCharacter(actor, out CheckpointCharacterReference character) ||
                    !ActorOperationIntervalCharacterDescriptor.TryFromCheckpointCharacter(
                        character, out ownedDescriptors[i])) return false;
                ownedActors[i] = actor;
                prior = actor;
            }
            descriptors = ownedDescriptors; actors = ownedActors;
            return true;
        }

        private static bool TryValidateSeedSourceForCurrentHead(
            ActorOperationIntervalEnrollmentSeed seed, CheckpointCommittedSnapshot snapshot,
            string storeRoot, ICheckpointPublicationFiles files)
        {
            return ActorOperationIntervalLifecycleStore.TryValidateSeedSourceForCurrentHead(
                seed, snapshot, storeRoot, files);
        }

        private static bool TryCreateInitializationIntent(WriterSession session,
            ActiveCampaignSelectionMutationLease lease,
            ActorOperationIntervalLifecycleRecord reserved,
            ActorOperationIntervalEnrollmentSeed seed, byte[] selectionBytes,
            IReadOnlyList<ActorOperationIntervalCharacterDescriptor> descriptors,
            IReadOnlyList<ulong> actors,
            out ActorOperationIntervalBirth birth, out byte[] birthBytes,
            out byte[] claimBytes, out byte[] initialAnchorBytes, out byte[] intentBytes,
            out byte[] pendingBytes, out Guid attemptId,
            out Guid reservationOperationId, out Guid reservationStageId)
        {
            birth = null; birthBytes = claimBytes = initialAnchorBytes = intentBytes = pendingBytes = null;
            attemptId = reservationOperationId = reservationStageId = Guid.Empty;
            byte[] selectionAnchorDigest = lease == null ? null :
                ActorOperationIntervalCodec.DigestSelectionBinding(lease.CampaignId,
                    lease.StoreId, lease.SelectionGeneration, lease.SelectionAnchor,
                    lease.AnchorKind);
            if (session == null || lease == null || reserved == null || seed == null ||
                reserved.State != ActorOperationIntervalLifecycleState.Reserved ||
                descriptors == null || actors == null || selectionAnchorDigest == null) return false;

            Guid intervalId = Guid.NewGuid();
            Guid catalogAnchorId = Guid.NewGuid();
            reservationOperationId = Guid.NewGuid();
            reservationStageId = Guid.NewGuid();
            attemptId = Guid.NewGuid();
            if (!ActorOperationIntervalBirth.TryCreate(intervalId, catalogAnchorId,
                    lease.StoreId, lease.CampaignId, lease.CurrentHead,
                    lease.SelectionGeneration, lease.SelectionAnchor, lease.AnchorKind,
                    selectionAnchorDigest, descriptors, actors, 128, 1024 * 1024, 16,
                    reservationOperationId, reservationStageId, Guid.Empty, null,
                    out birth)) return false;
            if (!ActorOperationIntervalCodec.TryEncodeBirth(birth, out birthBytes)) return false;
            if (!ActorOperationIntervalCodec.TryEncodeBaseClaim(birth, out claimBytes)) return false;
            if (!ActorOperationIntervalSnapshot.TryCreate(intervalId, Guid.Empty, 1,
                    ActorOperationIntervalBirth.Digest(birth), new byte[32],
                    ActorOperationJournal.CreateEmpty(),
                    Array.Empty<ActorOperationIntervalChildBudget>(),
                    out ActorOperationIntervalSnapshot initialSnapshot)) return false;
            if (!ActorOperationIntervalCatalogAnchor.TryCreate(birth, initialSnapshot,
                    Guid.Empty, out ActorOperationIntervalCatalogAnchor initialAnchor)) return false;
            if (
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(initialAnchor,
                    out initialAnchorBytes)) return false;

            byte[] attemptDigest = ActorOperationIntervalLifecycleCodec.ComputeInitializationAttemptDigest(
                reserved.LifecycleId, attemptId, reserved.GetSourceSeedDigest(), selectionBytes,
                lease.CurrentHead, intervalId, catalogAnchorId, reservationOperationId,
                reservationStageId, birthBytes, claimBytes, initialAnchorBytes);
            if (attemptDigest == null ||
                !ActorOperationIntervalLifecycleRecord.TryCreateBirthPending(reserved,
                    attemptId, attemptDigest,
                    out ActorOperationIntervalLifecycleRecord pending) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(pending,
                    out pendingBytes)) return false;
            intentBytes = ActorOperationIntervalLifecycleCodec.EncodeInitializationIntent(
                reserved.LifecycleId, attemptId, reserved.GetSourceSeedDigest(),
                selectionBytes, lease.CurrentHead, intervalId, catalogAnchorId,
                reservationOperationId, reservationStageId, birthBytes, claimBytes,
                initialAnchorBytes, pendingBytes);
            return intentBytes != null;
        }

        private static bool TryDecodeAndValidateInitializationIntent(byte[] intentBytes,
            ActorOperationIntervalLifecycleRecord lifecycle,
            ActorOperationIntervalEnrollmentSeed seed,
            ActiveCampaignSelectionMutationLease lease, byte[] selectionBytes,
            IReadOnlyList<ActorOperationIntervalCharacterDescriptor> descriptors,
            IReadOnlyList<ulong> actors,
            out ActorOperationIntervalBirth birth, out byte[] birthBytes,
            out byte[] claimBytes, out byte[] initialAnchorBytes, out byte[] pendingBytes,
            out Guid attemptId, out Guid reservationOperationId,
            out Guid reservationStageId)
        {
            birth = null; birthBytes = claimBytes = initialAnchorBytes = pendingBytes = null;
            attemptId = reservationOperationId = reservationStageId = Guid.Empty;
            if (!ActorOperationIntervalLifecycleCodec.TryExtractInitializationIntent(intentBytes,
                    out Guid lifecycleId, out attemptId, out byte[] seedDigest,
                    out byte[] exactSelection, out CampaignRevisionReference baseHead,
                    out Guid intervalId, out Guid catalogAnchorId,
                    out reservationOperationId, out reservationStageId,
                    out birthBytes, out claimBytes, out initialAnchorBytes, out pendingBytes) ||
                lifecycleId != lifecycle.LifecycleId || !baseHead.Equals(lease.CurrentHead) ||
                intervalId == Guid.Empty || catalogAnchorId == Guid.Empty ||
                reservationOperationId == Guid.Empty || reservationStageId == Guid.Empty ||
                !ActorOperationIntervalCodec.BytesEqual(seedDigest, lifecycle.GetSourceSeedDigest()) ||
                !ActorOperationIntervalCodec.BytesEqual(exactSelection, selectionBytes) ||
                !ActorOperationIntervalCodec.TryDecodeBirth(birthBytes, out birth) ||
                birth.IntervalId != intervalId || birth.CatalogAnchorId != catalogAnchorId ||
                birth.PublicationOperationId != reservationOperationId ||
                birth.PublicationStageId != reservationStageId ||
                !birth.BaseHead.Equals(baseHead) || birth.CampaignId != lease.CampaignId ||
                birth.StoreId != lease.StoreId || birth.SelectionGeneration != lease.SelectionGeneration ||
                birth.SelectionAnchorKind != lease.AnchorKind ||
                !birth.SelectionAnchor.Equals(lease.SelectionAnchor) ||
                !ActorOperationIntervalCodec.BytesEqual(birth.GetSelectionAnchorDigest(),
                    ActorOperationIntervalCodec.DigestSelectionBinding(lease.CampaignId,
                        lease.StoreId, lease.SelectionGeneration, lease.SelectionAnchor,
                        lease.AnchorKind)) ||
                birth.HasPreviousRetirement ||
                !ActorOperationIntervalCodec.TryDecodeBaseClaim(claimBytes,
                    out Guid claimCampaign, out Guid claimStore,
                    out CampaignRevisionReference claimHead, out Guid claimInterval,
                    out byte[] claimBirthDigest) || claimCampaign != birth.CampaignId ||
                claimStore != birth.StoreId || !claimHead.Equals(birth.BaseHead) ||
                claimInterval != birth.IntervalId ||
                !ActorOperationIntervalCodec.BytesEqual(claimBirthDigest,
                    ActorOperationIntervalBirth.Digest(birth)) ||
                !ActorOperationIntervalSnapshot.TryCreate(birth.IntervalId, Guid.Empty, 1,
                    ActorOperationIntervalBirth.Digest(birth), new byte[32],
                    ActorOperationJournal.CreateEmpty(),
                    Array.Empty<ActorOperationIntervalChildBudget>(),
                    out ActorOperationIntervalSnapshot snapshot) ||
                !ActorOperationIntervalCatalogAnchor.TryCreate(birth, snapshot,
                    Guid.Empty, out ActorOperationIntervalCatalogAnchor anchor) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(anchor,
                    out byte[] expectedAnchorBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(expectedAnchorBytes,
                    initialAnchorBytes) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(pendingBytes,
                    out ActorOperationIntervalLifecycleRecord pending) ||
                pending.LifecycleId != lifecycle.LifecycleId ||
                pending.State != ActorOperationIntervalLifecycleState.BirthPending ||
                pending.InitializationAttemptId != attemptId ||
                lifecycle.State == ActorOperationIntervalLifecycleState.Reserved &&
                    (!ActorOperationIntervalLifecycleRecord.TryCreateBirthPending(lifecycle,
                        attemptId, pending.GetInitializationAttemptDigest(),
                        out ActorOperationIntervalLifecycleRecord expectedPending) ||
                     !pending.ExactlyEquals(expectedPending)) ||
                !ActorOperationIntervalCodec.BytesEqual(
                    ActorOperationIntervalLifecycleCodec.ComputeInitializationAttemptDigest(
                        lifecycle.LifecycleId, attemptId, lifecycle.GetSourceSeedDigest(),
                        selectionBytes, baseHead, intervalId, catalogAnchorId,
                        reservationOperationId, reservationStageId, birthBytes,
                        claimBytes, initialAnchorBytes),
                    pending.GetInitializationAttemptDigest()) ||
                lifecycle.State == ActorOperationIntervalLifecycleState.BirthPending &&
                    !lifecycle.ExactlyEquals(pending) ||
                !IntentDescriptorsEqual(birth, descriptors, actors))
            {
                birth = null; birthBytes = claimBytes = initialAnchorBytes = pendingBytes = null;
                return false;
            }
            byte[] canonical = ActorOperationIntervalLifecycleCodec.EncodeInitializationIntent(
                lifecycleId, attemptId, seedDigest, exactSelection, baseHead,
                intervalId, catalogAnchorId, reservationOperationId,
                reservationStageId, birthBytes, claimBytes, initialAnchorBytes,
                pendingBytes);
            if (canonical == null ||
                !ActorOperationIntervalCodec.BytesEqual(intentBytes, canonical))
            {
                birth = null; birthBytes = claimBytes = initialAnchorBytes = pendingBytes = null;
                return false;
            }
            return seed != null && seed.SeedId == lifecycle.SourceSeedId;
        }

        private static bool IntentDescriptorsEqual(ActorOperationIntervalBirth birth,
            IReadOnlyList<ActorOperationIntervalCharacterDescriptor> descriptors,
            IReadOnlyList<ulong> actors)
        {
            if (birth == null || descriptors == null || actors == null ||
                birth.CharacterCount != descriptors.Count || birth.EligibleActorCount != actors.Count)
                return false;
            for (int i = 0; i < descriptors.Count; i++)
                if (birth.GetEligibleActor(i) != actors[i] ||
                    !birth.GetCharacter(i).ExactlyEquals(descriptors[i])) return false;
            return true;
        }

        private static bool TryReserveInitializationPublication(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, ActorOperationIntervalBirth birth,
            Guid operationId, Guid stageId, out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || lease == null || birth == null ||
                operationId != birth.PublicationOperationId || stageId != birth.PublicationStageId ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            if (!CheckpointPublicationReservationStore.TryReserveBeforeCaptureUnderLease(
                    session.StoreRoot, session.CampaignId, operationId, stageId,
                    CampaignLineageKind.Continue, birth.BaseHead, null,
                    session.Files, out CheckpointPublicationReservation reservation,
                    out CheckpointPublicationFailure reserveFailure) || reservation == null ||
                reservation.OperationId != operationId || reservation.StageId != stageId ||
                reservation.LineageKind != CampaignLineageKind.Continue ||
                reservation.SelectedParent == null || !reservation.SelectedParent.Equals(birth.BaseHead) ||
                reservation.ObservedSourceHead != null ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure))
            {
                failure = reserveFailure == CheckpointPublicationFailure.StorageFailure
                    ? ActorOperationIntervalFailure.StorageFailure
                    : ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool HasAnyInitializationCanonicalEvidence(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, ActorOperationIntervalBirth birth,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || lease == null || birth == null ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return true;
            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, birth.IntervalId, birth.BaseHead);
            if (EntityExists(session.Files, paths.Birth) ||
                EntityExists(session.Files, paths.BaseClaim) ||
                EntityExists(session.Files, paths.CatalogAnchor) ||
                EntityExists(session.Files, paths.CampaignDirectory) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return true;
            failure = ActorOperationIntervalFailure.None;
            return false;
        }

        private static bool TryWriteInitializationIntent(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, Guid lifecycleId,
            byte[] intentBytes, out ActorOperationIntervalFailure failure)
            => TryWriteInitializationRecord(session, lease,
                ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                    session.StoreRoot, session.CampaignId, lifecycleId),
                intentBytes, session.StoreRoot,
                ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes,
                out failure);

        private static bool TryEnsureInitializationDirectories(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, Paths paths,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.StorageFailure;
            string[] durableDirectories =
            {
                paths.CatalogDirectory,
                paths.BirthsDirectory,
                paths.BaseClaimsDirectory
            };
            for (int i = 0; i < durableDirectories.Length; i++)
            {
                if (!CheckWriterSelectionDuringMutation(session, lease, out failure) ||
                    !ActorOperationIntervalLifecycleStore.EnsureDurableDirectory(
                        session.Files, durableDirectories[i]) ||
                    !IsSafeDirectory(durableDirectories[i]) ||
                    !CheckWriterSelectionDuringMutation(session, lease, out failure))
                {
                    if (failure == ActorOperationIntervalFailure.None)
                        failure = ActorOperationIntervalFailure.StorageFailure;
                    return false;
                }
            }
            return EnsureMutationDirectories(session, paths, lease, out failure);
        }

        private static bool TryWriteInitializationRecord(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, string path, byte[] bytes,
            string trustedRoot, int maximumBytes, out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.StorageFailure;
            if (session == null || lease == null || string.IsNullOrEmpty(path) ||
                bytes == null || bytes.Length == 0 || bytes.Length > maximumBytes ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            bool filePresent = EntityExists(session.Files, path);
            if (filePresent && session.Files.DirectoryExists(path)) return false;
            return TryReaffirmRecord(path, bytes, maximumBytes, trustedRoot,
                session, lease, out failure, requireCanonical: filePresent,
                initializationNamespace: true);
        }

        /// <summary>
        /// A crash while a record's temporary was being written leaves a sibling
        /// <c>"&lt;record&gt;.pending-&lt;guid&gt;"</c> holding only the first part of the
        /// bytes, none of them, or zeros where the data was lost. A record name
        /// appears only by renaming a flushed, verified temporary, so such a sibling
        /// can never become the record and nothing committed depends on it, yet the
        /// strict pending check would refuse every later start because its bytes do
        /// not equal the expected record. This moves aside (with a reason, never
        /// deleting) exactly those siblings; a sibling that holds the exact record,
        /// or anything else, is left for the existing check. When
        /// <paramref name="abandonedAttempt"/> is set the record has no canonical
        /// name yet and its bytes differ on every attempt (the birth intent), so
        /// every sibling is the leftover of an attempt nothing built on. The caller
        /// holds the writer and selection leases. Returns how many were moved.
        /// </summary>
        internal static int QuarantineTornPendingSiblings(ICheckpointPublicationFiles files,
            string quarantineRoot, string path, byte[] expectedBytes, int maximumBytes,
            bool abandonedAttempt)
        {
            int moved = 0;
            try
            {
                if (files == null || string.IsNullOrEmpty(quarantineRoot) ||
                    string.IsNullOrEmpty(path) || expectedBytes == null ||
                    expectedBytes.Length == 0) return 0;
                string directory = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(directory) || !files.DirectoryExists(directory)) return 0;
                string exactPrefix = Path.GetFileName(path) + ".pending-";
                string[] entries = files.ListFiles(directory);
                if (entries == null) return 0;
                for (int i = 0; i < entries.Length; i++)
                {
                    string name = Path.GetFileName(entries[i]);
                    if (!name.StartsWith(exactPrefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name.Substring(exactPrefix.Length), "N", out _))
                        continue;
                    string pendingPath = Path.Combine(directory, name);
                    if (!files.FileExists(pendingPath) || files.DirectoryExists(pendingPath))
                        continue;
                    if (!abandonedAttempt)
                    {
                        if (!ActorOperationIntervalLifecycleStore.ReadExact(files, pendingPath,
                                expectedBytes.Length, out byte[] bytes) ||
                            !IsTornCopyOf(bytes, expectedBytes)) continue;
                    }
                    if (CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files,
                            quarantineRoot, pendingPath,
                            abandonedAttempt ? "abandoned-interval-intent" : "torn-interval-pending",
                            "actor-operation interval")) moved++;
                }
            }
            catch (Exception)
            {
                // A failed move leaves the sibling where it was; the strict check refuses.
            }
            return moved;
        }

        // A strict prefix of the record (a write cut short, possibly empty) or a
        // same-size or shorter file of zeros (the size survived, the data did not).
        // Every record starts with a non-zero frame magic, so zeros are never a record.
        private static bool IsTornCopyOf(byte[] candidate, byte[] expected)
        {
            if (candidate == null || expected == null || candidate.Length > expected.Length)
                return false;
            bool prefix = candidate.Length < expected.Length;
            bool zeros = true;
            for (int i = 0; i < candidate.Length; i++)
            {
                if (candidate[i] != expected[i]) prefix = false;
                if (candidate[i] != 0) zeros = false;
                if (!prefix && !zeros) return false;
            }
            return prefix || zeros;
        }

        private static bool TryReaffirmExistingInitializationRecord(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            string path, byte[] bytes, string trustedRoot, int maximumBytes,
            out ActorOperationIntervalFailure failure,
            bool initializationNamespace = true)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || lease == null || originalWriter == null ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !TryReaffirmRecord(path, bytes, maximumBytes, trustedRoot,
                    session, lease, out failure, requireCanonical: true,
                    initializationNamespace: initializationNamespace) ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !lease.IsLeaseCustodyCurrent())
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryFinishBirthPending(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            ActorOperationIntervalLifecycleRecord pending,
            ActorOperationIntervalEnrollmentSeed seed, byte[] selectionBytes,
            ActorOperationIntervalBirth birth, byte[] birthBytes, byte[] claimBytes,
            byte[] initialAnchorBytes, byte[] intentBytes, byte[] pendingBytes,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (pending == null || pending.State != ActorOperationIntervalLifecycleState.BirthPending ||
                seed == null || birth == null || intentBytes == null || pendingBytes == null ||
                !TryBuildInitializationIntentFromPending(pending, seed, selectionBytes,
                    birth, birthBytes, claimBytes, initialAnchorBytes, out byte[] expectedIntent,
                    out byte[] exactPendingBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(intentBytes, expectedIntent) ||
                !ActorOperationIntervalCodec.BytesEqual(pendingBytes, exactPendingBytes) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            byte[] completionBytes = ActorOperationIntervalLifecycleCodec.EncodeInitializationCompletion(
                pending.LifecycleId, pending.InitializationAttemptId,
                ActorOperationIntervalLifecycleCodec.Hash(intentBytes),
                ActorOperationIntervalBirth.Digest(birth),
                ActorOperationIntervalLifecycleCodec.Hash(claimBytes),
                ActorOperationIntervalLifecycleCodec.Hash(initialAnchorBytes),
                ActorOperationIntervalLifecycleCodec.Hash(pendingBytes));
            if (completionBytes == null ||
                !ActorOperationIntervalLifecycleRecord.TryCreateInitialized(pending,
                    birth.IntervalId, ActorOperationIntervalBirth.Digest(birth),
                    ActorOperationIntervalLifecycleCodec.Hash(initialAnchorBytes),
                    ActorOperationIntervalLifecycleCodec.Hash(completionBytes),
                    out ActorOperationIntervalLifecycleRecord initialized) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(initialized,
                    out byte[] initializedBytes) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            string lifecyclePath = ActorOperationIntervalLifecycleStore.LifecyclePath(
                session.CatalogRoot, session.CampaignId);
            if (!ActorOperationIntervalLifecycleStore.TryWriteInitializedTransition(
                    session, lease, originalWriter, lifecyclePath, pendingBytes,
                    initializedBytes) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure) ||
                !TryWriteInitializationRecord(session, lease,
                    ActorOperationIntervalLifecycleStore.InitializationCompletionPath(
                        session.StoreRoot, session.CampaignId, pending.LifecycleId),
                    completionBytes, session.StoreRoot,
                    ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes,
                    out failure) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure) ||
                !session.OwnsWriterIdentityForBoundary(originalWriter))
            {
                if (failure == ActorOperationIntervalFailure.None)
                    failure = ActorOperationIntervalFailure.StorageFailure;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryBuildInitializationIntentFromPending(
            ActorOperationIntervalLifecycleRecord pending,
            ActorOperationIntervalEnrollmentSeed seed, byte[] selectionBytes,
            ActorOperationIntervalBirth birth, byte[] birthBytes, byte[] claimBytes,
            byte[] initialAnchorBytes, out byte[] intentBytes, out byte[] pendingBytes)
        {
            intentBytes = pendingBytes = null;
            if (pending == null || seed == null || birth == null || selectionBytes == null ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(pending,
                    out pendingBytes)) return false;
            byte[] computed = ActorOperationIntervalLifecycleCodec.ComputeInitializationAttemptDigest(
                pending.LifecycleId, pending.InitializationAttemptId,
                pending.GetSourceSeedDigest(), selectionBytes, birth.BaseHead,
                birth.IntervalId, birth.CatalogAnchorId, birth.PublicationOperationId,
                birth.PublicationStageId, birthBytes, claimBytes, initialAnchorBytes);
            if (!ActorOperationIntervalCodec.BytesEqual(computed,
                    pending.GetInitializationAttemptDigest())) return false;
            intentBytes = ActorOperationIntervalLifecycleCodec.EncodeInitializationIntent(
                pending.LifecycleId, pending.InitializationAttemptId,
                pending.GetSourceSeedDigest(), selectionBytes, birth.BaseHead,
                birth.IntervalId, birth.CatalogAnchorId, birth.PublicationOperationId,
                birth.PublicationStageId, birthBytes, claimBytes, initialAnchorBytes,
                pendingBytes);
            return intentBytes != null;
        }

        private static bool TryCompleteInitializationMarker(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            ActorOperationIntervalLifecycleRecord lifecycle,
            ActorOperationIntervalEnrollmentSeed seed, byte[] selectionBytes,
            out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (lifecycle == null || lifecycle.State != ActorOperationIntervalLifecycleState.Initialized ||
                !TryLoadAnchoredCore(session, lease, true, true, false,
                    out ActorOperationIntervalState state, out _,
                    out List<byte[]> anchorHistory, out _, out failure) || state == null ||
                !ActorOperationIntervalCodec.TryEncodeBirth(state.Birth, out byte[] birthBytes) ||
                !ActorOperationIntervalCodec.TryEncodeBaseClaim(state.Birth, out byte[] claimBytes) ||
                anchorHistory == null || anchorHistory.Count < 1) return false;
            byte[] initialAnchorBytes = anchorHistory[0];
            if (!ActorOperationIntervalCodec.BytesEqual(lifecycle.GetBirthDigest(),
                    ActorOperationIntervalBirth.Digest(state.Birth)) ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetInitialAnchorDigest(),
                    ActorOperationIntervalLifecycleCodec.Hash(initialAnchorBytes)) ||
                !ActorOperationIntervalCodec.TryEncodeCatalogAnchor(state.Anchor,
                    out byte[] currentAnchorBytes) ||
                !TryBuildPendingFromInitialized(lifecycle, seed, out byte[] pendingBytes) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(pendingBytes,
                    out ActorOperationIntervalLifecycleRecord pending) ||
                !TryBuildInitializationIntentFromPending(pending, seed, selectionBytes,
                    state.Birth, birthBytes, claimBytes, initialAnchorBytes,
                    out byte[] intentBytes, out byte[] exactPendingBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(pendingBytes, exactPendingBytes))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!ActorOperationIntervalLifecycleStore.TryReadInitializationIntent(session.Files, session.StoreRoot,
                    session.CampaignId, lifecycle.LifecycleId,
                    out byte[] persistedIntent, out bool intentPresent) || !intentPresent ||
                !ActorOperationIntervalCodec.BytesEqual(persistedIntent, intentBytes))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(lifecycle,
                    out byte[] initializedBytes) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeSeed(seed,
                    out byte[] seedBytes)) return false;
            byte[] usedBytes = ActorOperationIntervalLifecycleStore.EncodeUsedRecord(seed,
                lifecycle.SelectionGeneration, selectionBytes,
                lifecycle.GetSourceSeedDigest(), out _);
            Paths paths = CreatePaths(session.CatalogRoot, session.StoreRoot,
                session.CampaignId, state.Birth.IntervalId, state.Birth.BaseHead);
            if (usedBytes == null ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    ActorOperationIntervalLifecycleStore.LifecyclePath(
                        session.CatalogRoot, session.CampaignId), initializedBytes,
                    session.CatalogRoot,
                    ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes, out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    ActorOperationIntervalLifecycleStore.SeedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId), seedBytes, session.StoreRoot,
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes, out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    ActorOperationIntervalLifecycleStore.UsedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId), usedBytes, session.StoreRoot,
                    ActorOperationIntervalLifecycleStore.MaximumUsedBytes, out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                        session.StoreRoot, session.CampaignId, lifecycle.LifecycleId),
                    intentBytes, session.StoreRoot,
                    ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes,
                    out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    paths.Birth, birthBytes, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBirthBytes, out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    paths.BaseClaim, claimBytes, session.StoreRoot,
                    ActorOperationIntervalCodec.MaximumBaseClaimBytes, out failure) ||
                !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                    paths.CatalogAnchor, currentAnchorBytes, session.CatalogRoot,
                    ActorOperationIntervalCodec.MaximumCatalogAnchorBytes, out failure,
                    initializationNamespace: false))
                return false;
            byte[] completionBytes = ActorOperationIntervalLifecycleCodec.EncodeInitializationCompletion(
                lifecycle.LifecycleId, lifecycle.InitializationAttemptId,
                ActorOperationIntervalLifecycleCodec.Hash(intentBytes),
                ActorOperationIntervalBirth.Digest(state.Birth),
                ActorOperationIntervalLifecycleCodec.Hash(claimBytes),
                ActorOperationIntervalLifecycleCodec.Hash(initialAnchorBytes),
                ActorOperationIntervalLifecycleCodec.Hash(pendingBytes));
            if (completionBytes == null ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetCompletionDigest(),
                    ActorOperationIntervalLifecycleCodec.Hash(completionBytes)) ||
                !CheckWriterSelectionDuringMutation(session, lease, out failure)) return false;
            if (!ActorOperationIntervalLifecycleStore.TryReadCompletion(session.Files,
                    session.StoreRoot, session.CampaignId, lifecycle.LifecycleId,
                    out byte[] actualCompletion, out bool completionPresent)) return false;
            if (!completionPresent)
            {
                // Only the terminal completion is recreated. Birth, claim and
                // initial anchor must already reopen in the exact interval above.
                if (!TryWriteInitializationRecord(session, lease,
                        ActorOperationIntervalLifecycleStore.InitializationCompletionPath(
                            session.StoreRoot, session.CampaignId, lifecycle.LifecycleId),
                        completionBytes, session.StoreRoot,
                        ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes,
                        out failure)) return false;
            }
            else if (!ActorOperationIntervalCodec.BytesEqual(actualCompletion,
                         completionBytes) ||
                     !TryReaffirmExistingInitializationRecord(session, lease, originalWriter,
                         ActorOperationIntervalLifecycleStore.InitializationCompletionPath(
                             session.StoreRoot, session.CampaignId, lifecycle.LifecycleId),
                         completionBytes, session.StoreRoot,
                         ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes,
                         out failure))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            if (!CheckWriterSelectionDuringMutation(session, lease, out failure) ||
                !session.OwnsWriterIdentityForBoundary(originalWriter)) return false;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryBuildPendingFromInitialized(
            ActorOperationIntervalLifecycleRecord initialized,
            ActorOperationIntervalEnrollmentSeed seed, out byte[] pendingBytes)
        {
            pendingBytes = null;
            if (initialized == null || seed == null ||
                !ActorOperationIntervalLifecycleRecord.TryCreateReserved(seed,
                    initialized.SelectionGeneration, initialized.SelectionAnchor,
                    initialized.AnchorKind, initialized.GetAnchorDigest(),
                    out ActorOperationIntervalLifecycleRecord reserved) ||
                !ActorOperationIntervalLifecycleRecord.TryCreateBirthPending(reserved,
                    initialized.InitializationAttemptId,
                    initialized.GetInitializationAttemptDigest(),
                    out ActorOperationIntervalLifecycleRecord pending) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(pending,
                    out pendingBytes)) return false;
            return true;
        }

        private static bool TryFinishInitializedGate(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, ActorOperationIntervalState state,
            IReadOnlyList<byte[]> anchorHistoryBytes,
            out ActorOperationIntervalLifecycleRecord lifecycle,
            out ActorOperationIntervalFailure failure)
        {
            lifecycle = null;
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (state == null || anchorHistoryBytes == null || anchorHistoryBytes.Count < 1 ||
                !TryReadBoundLifecycle(session, lease, out lifecycle,
                    out byte[] lifecycleBytes, out ActorOperationIntervalEnrollmentSeed seed,
                    out byte[] selectionBytes, out failure) ||
                lifecycle.State != ActorOperationIntervalLifecycleState.Initialized ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetBirthDigest(),
                    ActorOperationIntervalBirth.Digest(state.Birth)) ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetInitialAnchorDigest(),
                    ActorOperationIntervalLifecycleCodec.Hash(anchorHistoryBytes[0])) ||
                !TryBuildPendingFromInitialized(lifecycle, seed, out byte[] pendingBytes) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(pendingBytes,
                    out ActorOperationIntervalLifecycleRecord pending) ||
                !ActorOperationIntervalCodec.TryEncodeBirth(state.Birth, out byte[] birthBytes) ||
                !ActorOperationIntervalCodec.TryEncodeBaseClaim(state.Birth, out byte[] claimBytes) ||
                !TryBuildInitializationIntentFromPending(pending, seed, selectionBytes,
                    state.Birth, birthBytes, claimBytes, anchorHistoryBytes[0],
                    out byte[] intentBytes, out byte[] exactPendingBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(pendingBytes, exactPendingBytes) ||
                !ActorOperationIntervalLifecycleStore.TryReadInitializationIntent(session.Files, session.StoreRoot,
                    session.CampaignId, lifecycle.LifecycleId,
                    out byte[] actualIntent, out bool intentPresent) || !intentPresent ||
                !ActorOperationIntervalCodec.BytesEqual(actualIntent, intentBytes) ||
                !TryReadCompletion(session.Files, session.StoreRoot, session.CampaignId,
                    lifecycle, intentBytes, birthBytes, claimBytes, anchorHistoryBytes[0],
                    pendingBytes, out byte[] completionBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(lifecycle.GetCompletionDigest(),
                    ActorOperationIntervalLifecycleCodec.Hash(completionBytes)))
            {
                failure = ActorOperationIntervalFailure.RecoveryRequired;
                return false;
            }
            failure = ActorOperationIntervalFailure.None;
            return true;
        }

        private static bool TryReadCompletion(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId,
            ActorOperationIntervalLifecycleRecord lifecycle, byte[] intentBytes,
            byte[] birthBytes, byte[] claimBytes, byte[] anchorBytes, byte[] pendingBytes,
            out byte[] completionBytes)
        {
            completionBytes = ActorOperationIntervalLifecycleCodec.EncodeInitializationCompletion(
                lifecycle.LifecycleId, lifecycle.InitializationAttemptId,
                ActorOperationIntervalLifecycleCodec.Hash(intentBytes),
                lifecycle.GetBirthDigest(),
                ActorOperationIntervalLifecycleCodec.Hash(claimBytes),
                ActorOperationIntervalLifecycleCodec.Hash(anchorBytes),
                ActorOperationIntervalLifecycleCodec.Hash(pendingBytes));
            if (completionBytes == null ||
                !ActorOperationIntervalLifecycleStore.TryReadCompletion(files, storeRoot,
                    campaignId, lifecycle.LifecycleId, out byte[] stored, out bool present) ||
                !present || !ActorOperationIntervalCodec.BytesEqual(stored, completionBytes))
            { completionBytes = null; return false; }
            return true;
        }

        private static bool TryAddInitializationPhysicalEvidence(WriterSession session,
            ActiveCampaignSelectionMutationLease lease, ActorOperationIntervalState state,
            IntervalPhysicalEvidence evidence, out ActorOperationIntervalFailure failure)
        {
            failure = ActorOperationIntervalFailure.RecoveryRequired;
            if (session == null || lease == null || state == null || evidence == null ||
                !TryReadBoundLifecycle(session, lease,
                    out ActorOperationIntervalLifecycleRecord lifecycle,
                    out byte[] lifecycleBytes, out ActorOperationIntervalEnrollmentSeed seed,
                    out _, out failure) ||
                !TryFinishInitializedGate(session, lease, state,
                    state.AnchorHistoryBytes, out lifecycle, out failure) ||
                lifecycle.State != ActorOperationIntervalLifecycleState.Initialized ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeSeed(seed,
                    out byte[] seedBytes) ||
                !ActorOperationIntervalLifecycleStore.ReadExact(session.Files,
                    ActorOperationIntervalLifecycleStore.SeedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId),
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes,
                    out byte[] actualSeedBytes) ||
                !ActorOperationIntervalCodec.BytesEqual(actualSeedBytes, seedBytes) ||
                !ActorOperationIntervalLifecycleStore.ReadExact(session.Files,
                    ActorOperationIntervalLifecycleStore.UsedPath(session.StoreRoot,
                        session.CampaignId, seed.SeedId),
                    ActorOperationIntervalLifecycleStore.MaximumUsedBytes,
                    out byte[] usedBytes) ||
                !ActorOperationIntervalLifecycleStore.TryReadInitializationIntent(
                    session.Files, session.StoreRoot, session.CampaignId,
                    lifecycle.LifecycleId, out byte[] intentBytes, out bool intentPresent) ||
                !intentPresent ||
                !ActorOperationIntervalLifecycleStore.TryReadCompletion(session.Files,
                    session.StoreRoot, session.CampaignId, lifecycle.LifecycleId,
                    out byte[] completionBytes, out bool completionPresent) || !completionPresent)
                return false;

            string lifecyclePath = ActorOperationIntervalLifecycleStore.LifecyclePath(
                session.CatalogRoot, session.CampaignId);
            string seedPath = ActorOperationIntervalLifecycleStore.SeedPath(
                session.StoreRoot, session.CampaignId, seed.SeedId);
            string usedPath = ActorOperationIntervalLifecycleStore.UsedPath(
                session.StoreRoot, session.CampaignId, seed.SeedId);
            string intentPath = ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                session.StoreRoot, session.CampaignId, lifecycle.LifecycleId);
            string completionPath = ActorOperationIntervalLifecycleStore.InitializationCompletionPath(
                session.StoreRoot, session.CampaignId, lifecycle.LifecycleId);
            evidence.InitializationPendingNamespaces.Add(
                Tuple.Create(lifecyclePath, session.CatalogRoot));
            evidence.InitializationPendingNamespaces.Add(Tuple.Create(seedPath, session.StoreRoot));
            evidence.InitializationPendingNamespaces.Add(Tuple.Create(usedPath, session.StoreRoot));
            evidence.InitializationPendingNamespaces.Add(Tuple.Create(intentPath, session.StoreRoot));
            evidence.InitializationPendingNamespaces.Add(
                Tuple.Create(completionPath, session.StoreRoot));
            if (!AddPhysicalRecord(evidence.Records, lifecyclePath, lifecycleBytes,
                    ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes) ||
                !AddPhysicalRecord(evidence.Records,
                    seedPath, seedBytes,
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes) ||
                !AddPhysicalRecord(evidence.Records,
                    usedPath, usedBytes,
                    ActorOperationIntervalLifecycleStore.MaximumUsedBytes) ||
                !AddPhysicalRecord(evidence.Records, intentPath, intentBytes,
                    ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes) ||
                !AddPhysicalRecord(evidence.Records, completionPath, completionBytes,
                    ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes))
                return false;
            failure = ActorOperationIntervalFailure.None;
            return true;
        }
    }
}
