using System;
using System.Collections.Generic;
using System.Threading;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        /// <summary>
        /// The entry owner is minted only from the actual receiver row after
        /// SelectedHead was authenticated against its installed passive receipt.
        /// It is not the transfer row itself: after native world promotion the
        /// row may retire while this exact original H and active world survive.
        /// </summary>
        private sealed partial class ReceivedCheckpointEntryOwner
        {
            private readonly PendingCheckpointTransferRequest row;
            private readonly AuthenticatedCheckpointSelectionAgreement agreement;
            private readonly ReceivedSaveRequestContext request;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly ActorOperationSessionBinding session;
            private readonly SteamP2PManager transport;
            private readonly ReliableTransport reliable;
            private readonly object hostNonceLifetime;
            private readonly AuthenticatedOfferAdmission offer;
            private readonly ReceivedCheckpointIdentitySupport support;
            private readonly CheckpointTransferReservation reservation;
            private readonly CheckpointReplicaInstallReceipt passiveReceipt;
            private readonly ulong localNonce;
            private readonly ulong hostNonce;
            private readonly CSteamID transportLobby;
            private readonly object localNonceLifetime;
            private readonly int requestGeneration;
            private readonly string nativeSaveFolder;
            private CheckpointTransferWorker.ReceivedEntrySnapshotHandle entrySnapshot;
            private NativeWorldSnapshotRetention promotedSnapshotRetention;
            private CheckpointTransferWorkTicket pendingEntryReadTicket;
            private CheckpointTransferWorker.Completion retainedNativeData;
            private CheckpointTransferWorker.Completion retainedTypedComponent;
            private GameSave nativeDecodedSave;
            private object nativeDecodedMap;
            private ReceivedSaveDlcAdmission nativeDlcAdmission;
            private byte[] nativeDataDigest;
            private int nativeDataLength;
            private int nativeWorldSeed;
            private ReceivedTypedCheckpointAdmission typedAdmission;
            private CheckpointTransferWorker.Completion completedTypedAdmissionCompletion;
            private int nextEntryComponent;
            private int snapshotDisposalQueued;
            private int phase;
            private int retired;

            private ReceivedCheckpointEntryOwner(PendingCheckpointTransferRequest ownedRow,
                AuthenticatedCheckpointSelectionAgreement ownedAgreement)
            {
                row = ownedRow;
                agreement = ownedAgreement;
                request = ownedRow.Request;
                attempt = ownedRow.Attempt;
                session = ownedRow.Session;
                transport = ownedRow.Transport;
                reliable = ownedRow.Reliable;
                hostNonceLifetime = ownedRow.HostNonceLifetime;
                offer = ownedRow.Admission;
                support = ownedRow.Support;
                reservation = ownedRow.Reservation;
                passiveReceipt = ownedRow.PassiveInstallReceipt;
                localNonce = ownedRow.LocalNonce;
                hostNonce = ownedRow.HostNonce;
                if (reliable.TryCaptureLocalNonceLifetime(out CSteamID capturedLobby,
                        out ulong capturedLocalNonce, out object capturedLocalLifetime) &&
                    capturedLocalNonce == localNonce)
                {
                    transportLobby = capturedLobby;
                    localNonceLifetime = capturedLocalLifetime;
                }
                else
                {
                    transportLobby = CSteamID.Nil;
                    localNonceLifetime = null;
                }
                requestGeneration = ownedRow.RequestGeneration;
                nativeSaveFolder = ownedRow.NativeSaveFolder;
                phase = ReceivedEntryPhaseAgreementAccepted;
            }

            internal CampaignRevisionReference OriginalReference => support?.Reference;
            internal Guid OriginalStoreId => reservation?.StoreId ?? Guid.Empty;
            internal CheckpointReplicaInstallReceipt PassiveReceipt => passiveReceipt;
            internal object AgreementIdentity => agreement;
            internal ReceivedCheckpointIdentitySupport Support => support;
            internal WorldEntryLoadAttempt Attempt => attempt;
            internal ActorOperationSessionBinding Session => session;
            internal ulong ActorSteamId => request?.Actor.m_SteamID ?? 0UL;
            internal string NativeSaveFolder => nativeSaveFolder;
            internal CheckpointManifest EntryManifest => entrySnapshot?.Manifest;
            internal CampaignRevisionReference EntryReference => entrySnapshot?.Reference;
            internal CheckpointManifest EntryParentManifest => entrySnapshot?.ParentManifest;
            internal byte[] PendingNativeData => retainedNativeData?.EntryComponentBytes;
            internal int PendingTypedComponentIndex =>
                retainedTypedComponent?.EntryComponentIndex ?? -1;
            internal byte[] PendingTypedComponent =>
                retainedTypedComponent?.EntryComponentBytes;
            internal TypedCheckpointCustody AdmittedTypedCustody =>
                typedAdmission?.Custody;
            internal bool HasNativeDecodedSave => nativeDecodedSave != null;
            internal int NextTypedAdmissionComponent =>
                typedAdmission?.NextComponentIndex ?? -1;
            internal ulong RetainedCapsuleFrameBytes =>
                typedAdmission?.RetainedCapsuleFrameBytes ?? 0UL;
            internal TypedCheckpointAdmissionFailure LastTypedFailure { get; set; }
            internal bool IsRetainingNativeCompletion(
                CheckpointTransferWorker.Completion completion) =>
                ReferenceEquals(retainedNativeData, completion);
            internal bool IsPendingSourceTicket(CheckpointTransferWorkTicket ticket) =>
                ticket != null && ReferenceEquals(pendingEntryReadTicket, ticket);
            internal bool IsExactSelectionMaterializationTicket(
                ReceivedTypedEntryPreparation preparation,
                CheckpointTransferWorker.Completion result) =>
                preparation != null && result != null &&
                ReferenceEquals(row?.EntryPreparation, preparation) &&
                ReferenceEquals(row?.EntryMaterializationTicket, result.EntryReadTicket) &&
                row.SelectionMaterializationQueued &&
                preparation.IsOwnedBy(this) &&
                IsPassiveTransferPreparationCurrent();

            internal bool TryGetSelectionMaterializationRow(
                ReceivedTypedEntryPreparation preparation,
                CheckpointTransferWorker.Completion result, out object exactRow)
            {
                exactRow = null;
                if (!IsExactSelectionMaterializationTicket(preparation, result)) return false;
                exactRow = row;
                return ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.EntryPreparation, preparation);
            }

            internal bool IsSelectionMaterializationSourceCurrent(
                ReceivedTypedEntryPreparation preparation) =>
                preparation != null && preparation.IsOwnedBy(this) &&
                ReferenceEquals(row?.EntryPreparation, preparation) &&
                IsPassiveTransferPreparationCurrent();

            /// <summary>
            /// Main-thread authority fence before durable selection work or a
            /// native handoff. The callback-capable attempt/actor/lobby checks
            /// run first; the passive close then proves those callbacks did not
            /// replace this exact row or any captured identity.
            /// </summary>
            internal bool IsMainThreadPreparationCurrent(
                ReceivedTypedEntryPreparation preparation)
            {
                if (preparation == null || !preparation.IsOwnedBy(this) ||
                    !ReferenceEquals(row?.EntryPreparation, preparation) ||
                    !IsTransferPreparationCurrent()) return false;
                return IsPassiveTransferPreparationCurrent() &&
                    ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row?.EntryPreparation, preparation);
            }

            internal bool IsExactMaterializationPassiveCurrent(
                ReceivedTypedEntryMaterialization materialization,
                ReceivedTypedEntryPreparation preparation,
                CheckpointTransferWorker.Completion completion,
                CheckpointTransferWorkTicket ticket,
                ActiveCampaignSelectionRecord selection,
                CheckpointNativeMaterializationReadReceipt materializedReceipt)
            {
                PendingCheckpointTransferRequest exactRow = row;
                return materialization != null && preparation != null &&
                    preparation.IsOwnedBy(this) && completion != null && ticket != null &&
                    materializedReceipt != null && selection != null &&
                    preparation.IsOriginalTypedCompletion(completedTypedAdmissionCompletion) &&
                    materialization.IsFromCompletion(completion) &&
                    completion.Kind == CheckpointTransferWorkKind.MaterializeReceivedEntry &&
                    ReferenceEquals(completion.EntryReadTicket, ticket) &&
                    ReferenceEquals(exactRow?.EntryPreparation, preparation) &&
                    ReferenceEquals(exactRow?.EntryMaterialization, materialization) &&
                    ReferenceEquals(exactRow?.EntryMaterializationTicket, ticket) &&
                    !exactRow.Retired &&
                    ReferenceEquals(pendingCheckpointTransferRequest, exactRow) &&
                    exactRow.SelectionBaselineReady && !exactRow.SelectionMaterializationQueued &&
                    exactRow.SelectionBaselinePresent == (exactRow.SelectionBaseline != null) &&
                    materializedReceipt.CampaignId == exactRow.CampaignId &&
                    materializedReceipt.SelectionGeneration == selection.Generation &&
                    materializedReceipt.StoreId == selection.StoreId &&
                    selection.CampaignId == exactRow.CampaignId &&
                    selection.StoreId == exactRow.Reservation?.StoreId &&
                    selection.AnchorReference.Equals(preparation.Reference) &&
                    completion.SelectionTransitionProof != null &&
                    completion.SelectionTransitionProof.MatchesCapturedAttempt(
                        exactRow.SelectionBaseline, exactRow.SelectionBaselineHead,
                        exactRow.ExpectedSelectionGeneration,
                        exactRow.ExpectedSelectionStoreId, passiveReceipt, selection) &&
                    ReferenceEquals(completion.SelectionPassiveReceipt, passiveReceipt) &&
                    completion.SelectionBaselinePresent == exactRow.SelectionBaselinePresent &&
                    ((exactRow.SelectionBaseline == null && completion.SelectionBaseline == null) ||
                     (exactRow.SelectionBaseline != null &&
                      exactRow.SelectionBaseline.ExactlyEquals(completion.SelectionBaseline))) &&
                    ((exactRow.SelectionBaselineHead == null &&
                      completion.SelectionBaselineHead == null) ||
                     (exactRow.SelectionBaselineHead != null &&
                      exactRow.SelectionBaselineHead.Equals(completion.SelectionBaselineHead))) &&
                    materializedReceipt.SourceReference.Equals(preparation.Reference) &&
                    string.Equals(materializedReceipt.FolderPath,
                        materializedReceipt.Record?.FolderPath, StringComparison.Ordinal) &&
                    string.Equals(materializedReceipt.Basename,
                        materializedReceipt.Record?.Basename, StringComparison.Ordinal) &&
                    IsPassiveTransferPreparationCurrent() &&
                    ReferenceEquals(exactRow.EntryMaterialization, materialization);
            }

            internal bool IsExactMaterializationCompletionCurrent(
                ReceivedTypedEntryPreparation preparation,
                CheckpointTransferWorker.Completion completion)
            {
                return preparation != null && completion != null &&
                    preparation.IsOwnedBy(this) &&
                    completion.Kind == CheckpointTransferWorkKind.MaterializeReceivedEntry &&
                    completion.Failure == CheckpointTransferWorkFailure.None &&
                    completion.FinalMaterializationFencePassed &&
                    completion.MaterializedSelection != null &&
                    completion.MaterializationReceipt != null &&
                    ReferenceEquals(completion.OwnerTicket, preparation) &&
                    IsExactSelectionMaterializationTicket(preparation, completion) &&
                    completion.MaterializedSelection.CampaignId == row.CampaignId &&
                    completion.MaterializedSelection.StoreId == reservation?.StoreId &&
                    completion.SelectionTransitionProof != null &&
                    completion.SelectionTransitionProof.MatchesCapturedAttempt(
                        row.SelectionBaseline, row.SelectionBaselineHead,
                        row.ExpectedSelectionGeneration, row.ExpectedSelectionStoreId,
                        passiveReceipt, completion.MaterializedSelection) &&
                    ReferenceEquals(completion.SelectionPassiveReceipt, passiveReceipt) &&
                    completion.ExpectedSelectionGeneration ==
                        row.ExpectedSelectionGeneration &&
                    completion.ExpectedSelectionStoreId == row.ExpectedSelectionStoreId &&
                    ((row.SelectionBaseline == null && completion.SelectionBaseline == null) ||
                     (row.SelectionBaseline != null &&
                      row.SelectionBaseline.ExactlyEquals(completion.SelectionBaseline))) &&
                    completion.SelectionBaselinePresent == row.SelectionBaselinePresent &&
                    ((row.SelectionBaselineHead == null && completion.SelectionBaselineHead == null) ||
                     (row.SelectionBaselineHead != null &&
                      row.SelectionBaselineHead.Equals(completion.SelectionBaselineHead))) &&
                    completion.MaterializedSelection.AnchorReference.Equals(preparation.Reference) &&
                    completion.MaterializationReceipt.CampaignId ==
                        completion.MaterializedSelection.CampaignId &&
                    completion.MaterializationReceipt.StoreId ==
                        completion.MaterializedSelection.StoreId &&
                    completion.MaterializationReceipt.SelectionGeneration ==
                        completion.MaterializedSelection.Generation &&
                    completion.MaterializationReceipt.SourceReference.Equals(preparation.Reference);
            }

            internal bool TryAdoptMaterialization(
                ReceivedTypedEntryPreparation preparation,
                CheckpointTransferWorker.Completion completion,
                ReceivedTypedEntryMaterialization created)
            {
                if (created == null || !IsExactMaterializationCompletionCurrent(
                        preparation, completion)) return false;
                PendingCheckpointTransferRequest exactRow = row;
                exactRow.EntryMaterialization = created;
                exactRow.SelectionMaterializationQueued = false;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseSelectionMaterialized);
                if (created.IsPassiveCurrent()) return true;
                if (ReferenceEquals(exactRow.EntryMaterialization, created))
                    exactRow.EntryMaterialization = null;
                exactRow.SelectionMaterializationQueued = true;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseWholeTypedAdmitted);
                return false;
            }

            internal bool TryQueueSelectionMaterialization(
                ReceivedTypedEntryPreparation preparation)
            {
                PendingCheckpointTransferRequest exactRow = row;
                if (preparation == null || exactRow == null ||
                    !preparation.IsOwnedBy(this) ||
                    !ReferenceEquals(exactRow.EntryPreparation, preparation) ||
                    exactRow.EntryMaterialization != null ||
                    exactRow.EntryMaterializationTicket != null ||
                    !exactRow.SelectionBaselineReady ||
                    !preparation.IsMainThreadCurrent() ||
                    !IsPassiveTransferPreparationCurrent() ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, exactRow) ||
                    !ReferenceEquals(row, exactRow) ||
                    !ReferenceEquals(exactRow.EntryPreparation, preparation)) return false;

                var ticket = new CheckpointTransferWorkTicket();
                exactRow.EntryMaterializationTicket = ticket;
                exactRow.SelectionMaterializationQueued = true;
                bool queued = CheckpointTransferWorker.TryQueueReceivedEntryMaterialization(
                    preparation, nativeSaveFolder, exactRow.CampaignId,
                    exactRow.SelectionBaseline, exactRow.SelectionBaselineHead,
                    exactRow.ExpectedSelectionGeneration, exactRow.ExpectedSelectionStoreId,
                    passiveReceipt, support.Reference,
                    preparation.NativeMetadataEvidence,
                    CheckpointNativeMaterializationKind.Continue,
                    reservation.Files, ticket);
                if (!queued && ReferenceEquals(exactRow.EntryMaterializationTicket, ticket))
                {
                    exactRow.EntryMaterializationTicket = null;
                    exactRow.SelectionMaterializationQueued = false;
                }
                return queued;
            }

            internal static bool TryCreateFromCurrentRow(
                PendingCheckpointTransferRequest candidate,
                AuthenticatedCheckpointSelectionAgreement expectedAgreement,
                out ReceivedCheckpointEntryOwner owner)
            {
                owner = null;
                if (candidate == null || expectedAgreement == null ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, candidate) ||
                    candidate.Retired || !candidate.PassiveInstalled ||
                    !candidate.EndReceived || candidate.SelectionAgreement == null ||
                    !ReferenceEquals(candidate.SelectionAgreement, expectedAgreement) ||
                    candidate.Admission == null || candidate.Support == null ||
                    candidate.Reservation == null || candidate.PassiveInstallReceipt == null ||
                    !candidate.Support.IsBoundTo(candidate.Admission) ||
                    !IsExactPassiveInstallReceipt(candidate,
                        candidate.PassiveInstallReceipt) ||
                    !candidate.IsCurrent() || !expectedAgreement.IsPassiveCurrent())
                    return false;

                ReceivedCheckpointEntryOwner existing = candidate.EntryOwner;
                if (existing != null)
                {
                    if (!existing.IsTransferPreparationCurrent() ||
                        !ReferenceEquals(existing.agreement, expectedAgreement)) return false;
                    owner = existing;
                    return true;
                }

                var created = new ReceivedCheckpointEntryOwner(candidate, expectedAgreement);
                // The active row must be rechecked after the Steam/selection
                // predicates above, immediately before installing this identity.
                if (!created.IsTransferPreparationCurrent(allowUninstalledOwner: true) ||
                    candidate.EntryOwner != null ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, candidate))
                    return false;
                candidate.EntryOwner = created;
                if (!created.IsTransferPreparationCurrent() ||
                    !ReferenceEquals(candidate.EntryOwner, created))
                {
                    if (ReferenceEquals(candidate.EntryOwner, created))
                        candidate.EntryOwner = null;
                    created.RetireExact();
                    return false;
                }
                owner = created;
                return true;
            }

            /// <summary>Callback-capable validation while the wire row owns preparation.</summary>
            internal bool IsTransferPreparationCurrent(bool allowUninstalledOwner = false)
            {
                if (Volatile.Read(ref retired) != 0 || row == null || agreement == null ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    !(ReferenceEquals(row.EntryOwner, this) ||
                        (allowUninstalledOwner && row.EntryOwner == null)) || row.Retired ||
                    !ReferenceEquals(row.SelectionAgreement, agreement) ||
                    !ReferenceEquals(row.Request, request) ||
                    !ReferenceEquals(row.Attempt, attempt) ||
                    !ReferenceEquals(row.Session, session) ||
                    !ReferenceEquals(row.Transport, transport) ||
                    !ReferenceEquals(row.Reliable, reliable) ||
                    !ReferenceEquals(row.HostNonceLifetime, hostNonceLifetime) ||
                    !ReferenceEquals(row.Admission, offer) ||
                    !ReferenceEquals(row.Support, support) ||
                    !ReferenceEquals(row.Reservation, reservation) ||
                    !ReferenceEquals(row.PassiveInstallReceipt, passiveReceipt) ||
                    row.RequestGeneration != requestGeneration ||
                    row.LocalNonce != localNonce || row.HostNonce != hostNonce ||
                    localNonceLifetime == null || transportLobby != request.LobbyId ||
                    !reliable.IsLocalNonceLifetimeCurrent(transportLobby,
                        localNonce, localNonceLifetime) ||
                    !reliable.IsRemoteNonceLifetimeCurrent(request.Host,
                        hostNonce, hostNonceLifetime) ||
                    !ReferenceEquals(row.NativeSaveFolder, nativeSaveFolder) ||
                    request == null || attempt == null || session == null ||
                    transport == null || reliable == null || offer == null || support == null ||
                    reservation == null || passiveReceipt == null ||
                    !support.IsBoundTo(offer) || !IsExactPassiveInstallReceipt(row, passiveReceipt) ||
                    !agreement.IsPassiveCurrent() || !row.IsCurrent()) return false;

                return Volatile.Read(ref retired) == 0 &&
                    ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    (ReferenceEquals(row.EntryOwner, this) ||
                        (allowUninstalledOwner && row.EntryOwner == null)) &&
                    ReferenceEquals(row.SelectionAgreement, agreement) &&
                    ReferenceEquals(row.PassiveInstallReceipt, passiveReceipt);
            }

            internal bool IsExactCurrentTransferRow => row != null &&
                ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                ReferenceEquals(row.EntryOwner, this) &&
                ReferenceEquals(row.SelectionAgreement, agreement);

            /// <summary>
            /// Callback-free close for completion adoption. This never proves
            /// external bytes remain unchanged; the worker's exact snapshot and
            /// receipt verification establish the content boundary.
            /// </summary>
            internal bool IsPassiveTransferPreparationCurrent()
            {
                return Volatile.Read(ref retired) == 0 && row != null &&
                    ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.EntryOwner, this) && !row.Retired &&
                    ReferenceEquals(row.SelectionAgreement, agreement) &&
                    row.PassiveInstalled && row.EndReceived &&
                    ReferenceEquals(row.Request, request) &&
                    ReferenceEquals(row.Attempt, attempt) &&
                    ReferenceEquals(row.Session, session) &&
                    ReferenceEquals(row.Transport, transport) &&
                    ReferenceEquals(row.Reliable, reliable) &&
                    ReferenceEquals(row.HostNonceLifetime, hostNonceLifetime) &&
                    ReferenceEquals(row.Admission, offer) &&
                    ReferenceEquals(row.Support, support) &&
                    ReferenceEquals(row.Reservation, reservation) &&
                    ReferenceEquals(row.PassiveInstallReceipt, passiveReceipt) &&
                    row.RequestGeneration == requestGeneration &&
                    row.LocalNonce == localNonce && row.HostNonce == hostNonce &&
                    localNonceLifetime != null && transportLobby == request.LobbyId &&
                    string.Equals(row.NativeSaveFolder, nativeSaveFolder,
                        StringComparison.Ordinal) &&
                    support != null && support.IsBoundTo(offer) &&
                    IsExactPassiveInstallReceipt(row, passiveReceipt) &&
                    ReferenceEquals(transport, SteamP2PManager.Instance) &&
                    ReferenceEquals(transport.Reliable, reliable) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(receivedSaveRequestContext, request) &&
                    receivedSaveLoadGeneration == requestGeneration &&
                    ReferenceEquals(request.Attempt, attempt) &&
                    ReferenceEquals(request.Session, session) &&
                    request.Generation == requestGeneration &&
                    attempt.MatchesSession(session) &&
                    request.Actor.m_SteamID == session.LocalActorSteamId &&
                    request.Host.m_SteamID == session.HostSteamId &&
                    reliable.LocalNonce == localNonce && localNonce != 0 &&
                    reliable.IsLocalNonceLifetimeCurrent(transportLobby,
                        localNonce, localNonceLifetime) &&
                    reliable.IsRemoteNonceLifetimeCurrent(request.Host,
                        hostNonce, hostNonceLifetime) &&
                    hostNonce != 0 && attempt.WorldGenerationId != 0 && attempt.LoadId != 0;
            }

            internal bool IsExactReceivedTypedSourceForCustody(
                CheckpointManifest expectedManifest,
                CampaignRevisionReference expectedReference,
                GameSave expectedSave, object expectedMap,
                byte[] expectedNativeDataDigest)
            {
                return expectedManifest != null && expectedReference != null &&
                    expectedSave != null && expectedMap != null &&
                    nativeDataDigest != null && expectedNativeDataDigest != null &&
                    nativeDataLength > 0 && nativeDataLength ==
                        (int)expectedManifest.NativeData.ByteLength &&
                    ReferenceEquals(entrySnapshot?.Manifest, expectedManifest) &&
                    ReferenceEquals(entrySnapshot?.Reference, expectedReference) &&
                    ReferenceEquals(nativeDecodedSave, expectedSave) &&
                    ReferenceEquals(nativeDecodedMap, expectedMap) &&
                    ReferenceEquals(expectedSave.map, expectedMap) &&
                    TypedCheckpointReader.BytesEqual(nativeDataDigest,
                        expectedNativeDataDigest) &&
                    (promotedSnapshotRetention != null
                        ? promotedSnapshotRetention.IsPassiveCurrent()
                        : IsPassiveTransferPreparationCurrent());
            }

            /// <summary>
            /// Called only by the native-entry partial after it has accepted
            /// the exact received materialization and observed the promoted
            /// world roots. This retains the original admitted snapshot across
            /// transfer-row retirement; it does not reread or select a head.
            /// </summary>
            internal bool TryRetainPromotedSnapshot(
                ReceivedTypedEntryMaterialization exactMaterialization,
                out NativeWorldSnapshotRetention retention)
            {
                retention = null;
                if (exactMaterialization == null || entrySnapshot == null ||
                    !entrySnapshot.IsOpen || !exactMaterialization.IsPassiveCurrent() ||
                    !exactMaterialization.IsOwnedBy(this) ||
                    !ReferenceEquals(exactMaterialization.Preparation?.Custody,
                        typedAdmission?.Custody) ||
                    !ReferenceEquals(exactMaterialization.DecodedSave, nativeDecodedSave) ||
                    !ReferenceEquals(exactMaterialization.DecodedMap, nativeDecodedMap) ||
                    !ReferenceEquals(entrySnapshot.Manifest,
                        exactMaterialization.Preparation.Manifest) ||
                    !ReferenceEquals(entrySnapshot.Reference,
                        exactMaterialization.Preparation.Reference) ||
                    Volatile.Read(ref phase) < ReceivedEntryPhaseSelectionMaterialized ||
                    Volatile.Read(ref phase) >= ReceivedEntryPhaseRetired ||
                    !IsPassiveTransferPreparationCurrent()) return false;

                if (promotedSnapshotRetention != null)
                {
                    if (!promotedSnapshotRetention.IsExact(this, exactMaterialization,
                            entrySnapshot)) return false;
                    retention = promotedSnapshotRetention;
                    return retention.IsPassiveCurrent();
                }

                var created = new NativeWorldSnapshotRetention(
                    this, exactMaterialization, entrySnapshot);
                if (!IsPassiveTransferPreparationCurrent() || entrySnapshot == null ||
                    !entrySnapshot.IsOpen || promotedSnapshotRetention != null) return false;
                promotedSnapshotRetention = created;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseWorldPromoted);
                if (!created.IsPassiveCurrent())
                {
                    if (ReferenceEquals(promotedSnapshotRetention, created))
                    {
                        promotedSnapshotRetention = null;
                        Interlocked.Exchange(ref phase, ReceivedEntryPhaseSelectionMaterialized);
                    }
                    return false;
                }
                retention = created;
                return true;
            }

            internal bool IsExactPromotedSnapshotCurrent(
                NativeWorldSnapshotRetention exactRetention)
            {
                return exactRetention != null &&
                    ReferenceEquals(promotedSnapshotRetention, exactRetention) &&
                    exactRetention.IsExact(this,
                        exactRetention.MaterializationIdentity, entrySnapshot) &&
                    entrySnapshot != null && entrySnapshot.IsOpen &&
                    Volatile.Read(ref phase) == ReceivedEntryPhaseWorldPromoted;
            }

            internal bool TryRetirePromotedSnapshot(
                NativeWorldSnapshotRetention exactRetention)
            {
                if (exactRetention == null) return false;
                if (exactRetention.IsRetired) return true;
                if (!ReferenceEquals(promotedSnapshotRetention, exactRetention) ||
                    !IsExactPromotedSnapshotCurrent(exactRetention)) return false;

                // The cleanup slot was reserved when this exact snapshot was
                // opened. Disposal is queued to the worker before ownership is
                // dropped, including during shutdown.
                if (!TryQueueSnapshotRetirement()) return false;
                promotedSnapshotRetention = null;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseRetired);
                exactRetention.MarkRetired();
                RetireExact();
                return true;
            }

            internal bool TryGetPinnedEntrySource(
                out CheckpointManifest manifest,
                out CampaignRevisionReference reference,
                out CheckpointManifest parentManifest)
            {
                manifest = null;
                reference = null;
                parentManifest = null;
                if (entrySnapshot == null || !entrySnapshot.IsOpen ||
                    !IsTransferPreparationCurrent()) return false;
                CheckpointManifest capturedManifest = entrySnapshot.Manifest;
                CampaignRevisionReference capturedReference = entrySnapshot.Reference;
                CheckpointManifest capturedParent = entrySnapshot.ParentManifest;
                if (capturedManifest == null || capturedReference == null ||
                    !capturedReference.Equals(support.Reference) ||
                    !IsPassiveTransferPreparationCurrent()) return false;
                manifest = capturedManifest;
                reference = capturedReference;
                parentManifest = capturedParent;
                return IsPassiveTransferPreparationCurrent() &&
                    ReferenceEquals(entrySnapshot?.Manifest, capturedManifest) &&
                    ReferenceEquals(entrySnapshot?.Reference, capturedReference) &&
                    ReferenceEquals(entrySnapshot?.ParentManifest, capturedParent);
            }

            internal bool TryAdvance(int expectedPhase, int nextPhase)
            {
                if (nextPhase <= expectedPhase || Volatile.Read(ref retired) != 0 ||
                    !IsPassiveTransferPreparationCurrent()) return false;
                if (Interlocked.CompareExchange(ref phase, nextPhase, expectedPhase) !=
                    expectedPhase) return false;
                return IsPassiveTransferPreparationCurrent() &&
                    Volatile.Read(ref phase) == nextPhase;
            }

            /// <summary>
            /// Starts or advances the one-at-a-time worker source read. This
            /// method is called from the actual accepted SelectedHead path and
            /// the regular main-thread pump; it performs no filesystem access.
            /// </summary>
            internal bool TryQueueNextSourceWork()
            {
                if (!IsTransferPreparationCurrent()) return false;
                if (pendingEntryReadTicket != null) return true;
                if (entrySnapshot == null)
                {
                    if (Volatile.Read(ref phase) != ReceivedEntryPhaseAgreementAccepted)
                        return false;
                    var ticket = new CheckpointTransferWorkTicket();
                    pendingEntryReadTicket = ticket;
                    bool queued = CheckpointTransferWorker.TryQueueReceivedEntrySnapshotOpen(
                        this, nativeSaveFolder, reservation.StoreId, support.Reference,
                        passiveReceipt, support, reservation.Files, ticket);
                    if (!queued && ReferenceEquals(pendingEntryReadTicket, ticket))
                        pendingEntryReadTicket = null;
                    return queued;
                }

                // NativeData is the first bounded component. Its exact buffer
                // stays charged until the one native decode consumes it; no
                // component read is started concurrently with it.
                if (nextEntryComponent == 0 && retainedNativeData == null)
                {
                    var ticket = new CheckpointTransferWorkTicket();
                    pendingEntryReadTicket = ticket;
                    bool queued = CheckpointTransferWorker.TryQueueReceivedEntryComponentRead(
                        this, ticket, entrySnapshot, nextEntryComponent);
                    if (!queued && ReferenceEquals(pendingEntryReadTicket, ticket))
                        pendingEntryReadTicket = null;
                    return queued;
                }
                if (nextEntryComponent > 0 && entrySnapshot.Manifest != null &&
                    nextEntryComponent < entrySnapshot.Manifest.ComponentCount &&
                    retainedTypedComponent == null)
                {
                    var ticket = new CheckpointTransferWorkTicket();
                    pendingEntryReadTicket = ticket;
                    bool queued = CheckpointTransferWorker.TryQueueReceivedEntryComponentRead(
                        this, ticket, entrySnapshot, nextEntryComponent);
                    if (!queued && ReferenceEquals(pendingEntryReadTicket, ticket))
                        pendingEntryReadTicket = null;
                    return queued;
                }
                return true;
            }

            internal bool TryAcceptSourceCompletion(
                CheckpointTransferWorker.Completion result)
            {
                if (result == null || !ReferenceEquals(result.OwnerTicket, this) ||
                    !ReferenceEquals(result.EntryReadTicket, pendingEntryReadTicket) ||
                    pendingEntryReadTicket == null || !IsTransferPreparationCurrent())
                    return false;

                if (result.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot)
                {
                    pendingEntryReadTicket = null;
                    if (result.Failure != CheckpointTransferWorkFailure.None ||
                        result.EntrySnapshot == null || entrySnapshot != null ||
                        result.EntrySnapshot.Reference == null ||
                        !result.EntrySnapshot.Reference.Equals(support.Reference) ||
                        result.EntrySnapshot.ContainerLength != support.ContainerLength)
                        return false;
                    entrySnapshot = result.EntrySnapshot;
                    Interlocked.Exchange(ref phase, ReceivedEntryPhaseSnapshotOpened);
                    return true;
                }

                if (result.Kind == CheckpointTransferWorkKind.ReadReceivedEntryComponent)
                {
                    pendingEntryReadTicket = null;
                    if (result.Failure != CheckpointTransferWorkFailure.None ||
                        result.EntryComponentIndex != nextEntryComponent ||
                        result.EntryComponentBytes == null ||
                        (ulong)result.EntryComponentBytes.LongLength !=
                            entrySnapshot.Manifest.GetComponent(nextEntryComponent).Blob.ByteLength)
                        return false;
                    if (nextEntryComponent == 0)
                    {
                        if (retainedNativeData != null) return false;
                        retainedNativeData = result;
                    }
                    else
                    {
                        if (retainedTypedComponent != null) return false;
                        retainedTypedComponent = result;
                    }
                    return true;
                }
                return false;
            }

            internal bool TryGetPendingNativeInput(out byte[] bytes,
                out CheckpointTransferWorker.Completion accountingOwner)
            {
                bytes = null;
                accountingOwner = null;
                CheckpointTransferWorker.Completion exactCompletion = retainedNativeData;
                if (!IsTransferPreparationCurrent() || exactCompletion == null ||
                    entrySnapshot == null || !entrySnapshot.IsOpen ||
                    !exactCompletion.TryBeginEntryBufferUse(out bytes)) return false;
                if (!IsTransferPreparationCurrent() || !entrySnapshot.IsOpen)
                {
                    exactCompletion.EndEntryBufferUse();
                    bytes = null;
                    return false;
                }
                accountingOwner = exactCompletion;
                return true;
            }

            internal bool TryAdmitNativeComponent(
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.Superseded;
                if (typedAdmission != null || !TryGetPendingNativeInput(
                        out byte[] pinnedNativeData,
                        out CheckpointTransferWorker.Completion exactNativeCompletion) ||
                    exactNativeCompletion == null)
                {
                    return false;
                }

                bool admitted;
                try
                {
                    admitted = TryAdmitNativeInputCore(pinnedNativeData,
                        exactNativeCompletion, out failure);
                }
                finally
                {
                    // A reentrant callback may retire this exact row while the
                    // decoder is on the stack. The completion defers releasing
                    // its accounted bytes until this use pin is closed.
                    exactNativeCompletion.EndEntryBufferUse();
                }
                if (admitted) ReleasePendingNativeInput(exactNativeCompletion);
                return admitted;
            }

            private bool TryAdmitNativeInputCore(byte[] pinnedNativeData,
                CheckpointTransferWorker.Completion exactNativeCompletion,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.MissingSource;
                if (typedAdmission != null || pinnedNativeData == null ||
                    exactNativeCompletion == null || entrySnapshot == null ||
                    !entrySnapshot.IsOpen || !IsTransferPreparationCurrent())
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                if (!TryDecodeAndPreflightNative(pinnedNativeData,
                        out GameSave exactDecodedSave, out object exactDecodedMap,
                        out ReceivedSaveDlcAdmission exactDlcAdmission, out failure))
                    return false;

                byte[] digest = TypedCheckpointReader.Hash(pinnedNativeData);
                if (digest == null || digest.Length != 32 ||
                    !IsPassiveTransferPreparationCurrent() ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    entrySnapshot?.Manifest == null ||
                    entrySnapshot.Reference == null ||
                    !entrySnapshot.Reference.Equals(support.Reference) ||
                    !ReferenceEquals(exactDecodedSave.map, exactDecodedMap))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                nativeDecodedSave = exactDecodedSave;
                nativeDecodedMap = exactDecodedMap;
                nativeDataDigest = digest;
                nativeDataLength = pinnedNativeData.Length;
                nativeDlcAdmission = exactDlcAdmission;
                nativeWorldSeed = exactDecodedSave.dungeon_seed;

                if (!IsPassiveTransferPreparationCurrent() ||
                    !ReferenceEquals(nativeDecodedSave, exactDecodedSave) ||
                    !ReferenceEquals(nativeDecodedMap, exactDecodedMap) ||
                    !nativeDlcAdmission.IsUnchanged(exactDecodedSave) ||
                    !IsTransferPreparationCurrent())
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                if (!ReceivedTypedCheckpointAdmission.TryCreate(this,
                        exactDecodedSave, exactDecodedMap, pinnedNativeData,
                        out ReceivedTypedCheckpointAdmission created, out failure))
                    return false;

                // Re-close the real row and exact native objects after all
                // preflight/graph callbacks before retaining the parser state.
                if (!IsPassiveTransferPreparationCurrent() ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    !ReferenceEquals(entrySnapshot?.Manifest, created.Manifest) ||
                    !ReferenceEquals(entrySnapshot?.Reference, created.Reference) ||
                    !ReferenceEquals(exactDecodedSave.map, exactDecodedMap) ||
                    !nativeDlcAdmission.IsUnchanged(exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                typedAdmission = created;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseNativeAdmitted);
                failure = TypedCheckpointAdmissionFailure.None;
                return true;
            }

            private bool TryDecodeAndPreflightNative(byte[] exactNativeData,
                out GameSave decodedSave, out object decodedMap,
                out ReceivedSaveDlcAdmission dlcAdmission,
                out TypedCheckpointAdmissionFailure failure)
            {
                decodedSave = null;
                decodedMap = null;
                dlcAdmission = null;
                failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                CheckpointManifest manifest = entrySnapshot?.Manifest;
                if (exactNativeData == null || exactNativeData.Length == 0 ||
                    manifest?.NativeData == null ||
                    manifest.NativeData.FormatVersion != 1 ||
                    (ulong)exactNativeData.LongLength !=
                        manifest.NativeData.ByteLength ||
                    !TypedCheckpointReader.BytesEqual(
                        TypedCheckpointReader.Hash(exactNativeData),
                        manifest.NativeData.GetHash()) ||
                    !IsTransferPreparationCurrent()) return false;

                NativeSaveDecodePermit permit = null;
                try
                {
                    NativeSaveBinaryPreflight.Profile profile = null;
                    string preflightError = null;
                    if (!NativeSaveDecodePermit.TryBegin(exactNativeData,
                            () => IsTransferPreparationCurrent(),
                            () =>
                            {
                                if (!IsTransferPreparationCurrent() ||
                                    !ReferenceEquals(entrySnapshot?.Manifest, manifest) ||
                                    !NativeSaveIngressProfile.TryGetBinaryProfile(
                                        out profile, out preflightError))
                                    return false;

                                if (manifest.HasRootMemberDigests)
                                {
                                    return NativeSaveBinaryPreflight.TryReadRootMemberDigests(
                                            exactNativeData, profile,
                                            out IReadOnlyList<KeyValuePair<string, byte[]>>
                                                rootMembers, out preflightError) &&
                                        CheckpointRootDigestSet.TryMatchRecomputed(
                                            manifest.RootMemberDigests, rootMembers,
                                            out preflightError);
                                }

                                // Versions without a root-member set retain
                                // their original strict-frame validation path.
                                return NativeSaveBinaryPreflight.TryValidate(
                                    exactNativeData, profile, out preflightError);
                            },
                            out permit, out _) || permit == null)
                        return false;

                    GameSave decoded = GameSave.FromBinary(exactNativeData);
                    if (decoded == null || !permit.TryComplete(decoded, out _) ||
                        !CampaignSaveManifestPatches.CanUseSave(decoded) ||
                        !IsTransferPreparationCurrent()) return false;

                    object capturedMap = decoded.map;
                    if (capturedMap == null || !IsPassiveTransferPreparationCurrent() ||
                        !ReferenceEquals(decoded.map, capturedMap)) return false;
                    decodedSave = decoded;
                    decodedMap = capturedMap;
                }
                catch (Exception)
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }
                finally
                {
                    // Close the one-use allowance before native DLC queries.
                    permit?.Dispose();
                }

                if (!ReceivedSaveDlcAdmission.TryCapture(decodedSave, out dlcAdmission) ||
                    dlcAdmission == null || !IsTransferPreparationCurrent() ||
                    !ReferenceEquals(decodedSave.map, decodedMap))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }

                for (int i = 0; i < dlcAdmission.RequirementCount; i++)
                {
                    if (!IsTransferPreparationCurrent() ||
                        !IsPassiveTransferPreparationCurrent() ||
                        !dlcAdmission.IsUnchanged(decodedSave) ||
                        !ReferenceEquals(decodedSave.map, decodedMap))
                    {
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                    bool available;
                    try { available = DLCEngine.IsDLCAvailable(dlcAdmission.RequirementAt(i)); }
                    catch (Exception)
                    {
                        failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                        return false;
                    }
                    if (!IsTransferPreparationCurrent() ||
                        !IsPassiveTransferPreparationCurrent() ||
                        !dlcAdmission.IsUnchanged(decodedSave) ||
                        !ReferenceEquals(decodedSave.map, decodedMap))
                    {
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                    if (!available)
                    {
                        failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                        return false;
                    }
                }

                if (!IsPassiveTransferPreparationCurrent() ||
                    !dlcAdmission.IsUnchanged(decodedSave) ||
                    !ReferenceEquals(decodedSave.map, decodedMap))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }
                failure = TypedCheckpointAdmissionFailure.None;
                return true;
            }

            internal bool IsNativeAdmissionCurrentForTypedCustody(
                CheckpointManifest expectedManifest,
                CampaignRevisionReference expectedReference,
                GameSave expectedSave, object expectedMap,
                byte[] expectedNativeDataDigest)
            {
                return expectedManifest != null && expectedReference != null &&
                    expectedSave != null && expectedMap != null &&
                    expectedNativeDataDigest != null && expectedNativeDataDigest.Length == 32 &&
                    nativeDecodedSave != null && ReferenceEquals(nativeDecodedSave, expectedSave) &&
                    ReferenceEquals(nativeDecodedMap, expectedMap) &&
                    ReferenceEquals(expectedSave.map, expectedMap) &&
                    ReferenceEquals(entrySnapshot?.Manifest, expectedManifest) &&
                    ReferenceEquals(entrySnapshot?.Reference, expectedReference) &&
                    nativeDataLength == (int)expectedManifest.NativeData.ByteLength &&
                    TypedCheckpointReader.BytesEqual(nativeDataDigest,
                        expectedNativeDataDigest) && nativeDlcAdmission != null &&
                    nativeDlcAdmission.IsUnchanged(expectedSave) &&
                    IsPassiveTransferPreparationCurrent();
            }

            internal bool TryGetTypedNativeHandoffCustody(
                out TypedCheckpointCustody custody)
            {
                custody = null;
                if (Volatile.Read(ref phase) != ReceivedEntryPhaseWholeTypedAdmitted ||
                    typedAdmission?.Custody == null ||
                    !ReferenceEquals(typedAdmission.Custody, AdmittedTypedCustody) ||
                    !IsPassiveTransferPreparationCurrent()) return false;
                custody = typedAdmission.Custody;
                return ReferenceEquals(custody.SelectedManifest, entrySnapshot?.Manifest) &&
                    ReferenceEquals(custody.SelectedReference, entrySnapshot?.Reference) &&
                    ReferenceEquals(custody.DecodedSave, nativeDecodedSave) &&
                    ReferenceEquals(custody.DecodedMap, nativeDecodedMap) &&
                    IsPassiveTransferPreparationCurrent();
            }

            internal bool IsTypedNativeHandoffCurrent(
                TypedCheckpointCustody expectedCustody,
                ReceivedTypedEntryPreparation expectedPreparation)
            {
                if (promotedSnapshotRetention != null)
                    return ReferenceEquals(typedAdmission?.Custody, expectedCustody) &&
                        promotedSnapshotRetention.IsForCustody(this, expectedCustody) &&
                        promotedSnapshotRetention.IsPassiveCurrent();
                int currentPhase = Volatile.Read(ref phase);
                bool typedAdmissionPhase =
                    currentPhase == ReceivedEntryPhaseWholeTypedAdmitted;
                bool exactMaterializedPhase = expectedPreparation != null &&
                    currentPhase == ReceivedEntryPhaseSelectionMaterialized &&
                    ReferenceEquals(row?.EntryPreparation, expectedPreparation) &&
                    ReferenceEquals(row?.EntryMaterialization?.Preparation,
                        expectedPreparation);
                return expectedCustody != null &&
                    (typedAdmissionPhase || exactMaterializedPhase) &&
                    ReferenceEquals(typedAdmission?.Custody, expectedCustody) &&
                    ReferenceEquals(expectedCustody.SelectedManifest, entrySnapshot?.Manifest) &&
                    ReferenceEquals(expectedCustody.SelectedReference, entrySnapshot?.Reference) &&
                    ReferenceEquals(expectedCustody.DecodedSave, nativeDecodedSave) &&
                    ReferenceEquals(expectedCustody.DecodedMap, nativeDecodedMap) &&
                    expectedCustody.IsSourceLifetimeCurrent() &&
                    IsPassiveTransferPreparationCurrent();
            }

            internal bool TryConsumePendingTypedAdmissionComponent(
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.MissingSource;
                if (typedAdmission == null || retainedTypedComponent == null ||
                    retainedTypedComponent.EntryComponentIndex !=
                        typedAdmission.NextComponentIndex ||
                    !TryGetPendingTypedComponent(typedAdmission.NextComponentIndex,
                        out byte[] bytes, out CheckpointTransferWorker.Completion completion))
                    return false;
                bool consumed = false;
                try
                {
                    if (!typedAdmission.TryConsumeComponent(
                            typedAdmission.NextComponentIndex, bytes, out failure))
                        return false;

                    if (typedAdmission.Custody != null)
                    {
                        if (Volatile.Read(ref phase) != ReceivedEntryPhaseWholeTypedAdmitted ||
                            completedTypedAdmissionCompletion != null ||
                            !IsPassiveTransferPreparationCurrent())
                        {
                            failure = TypedCheckpointAdmissionFailure.Superseded;
                            return false;
                        }
                        completedTypedAdmissionCompletion = completion;
                    }

                    consumed = true;
                }
                finally
                {
                    completion.EndEntryBufferUse();
                }

                if (!consumed) return false;
                // The frame parser has copied the one capsule that must remain
                // retained. Drop the raw worker buffer and its accounting pin
                // before queuing the next component.
                ReleasePendingTypedComponent(completion);
                return true;
            }

            internal bool TryGetAcceptedNativePreparationCompletion(
                CheckpointTransferWorker.Completion exactCompletion,
                ReceivedTypedEntryPreparation expectedPreparation,
                out TypedCheckpointCustody custody)
            {
                custody = null;
                if (exactCompletion == null ||
                    !ReferenceEquals(completedTypedAdmissionCompletion, exactCompletion) ||
                    typedAdmission?.Custody == null ||
                    !ReferenceEquals(typedAdmission.Custody, AdmittedTypedCustody) ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    !ReferenceEquals(row.EntryOwner, this) ||
                    (row.EntryPreparation != null &&
                        !ReferenceEquals(row.EntryPreparation, expectedPreparation)) ||
                    (expectedPreparation == null && row.EntryPreparation != null))
                    return false;

                int currentPhase = Volatile.Read(ref phase);
                bool typedAdmissionPhase =
                    currentPhase == ReceivedEntryPhaseWholeTypedAdmitted;
                bool exactMaterializedPhase = expectedPreparation != null &&
                    currentPhase == ReceivedEntryPhaseSelectionMaterialized &&
                    row.EntryMaterialization != null &&
                    ReferenceEquals(row.EntryMaterialization.Preparation,
                        expectedPreparation);
                if (!typedAdmissionPhase && !exactMaterializedPhase) return false;

                TypedCheckpointCustody captured = typedAdmission.Custody;
                if (!ReferenceEquals(captured.SelectedManifest, entrySnapshot?.Manifest) ||
                    !ReferenceEquals(captured.SelectedReference, entrySnapshot?.Reference) ||
                    !ReferenceEquals(captured.DecodedSave, nativeDecodedSave) ||
                    !ReferenceEquals(captured.DecodedMap, nativeDecodedMap)) return false;
                custody = captured;
                return IsPassiveTransferPreparationCurrent() &&
                    ReferenceEquals(completedTypedAdmissionCompletion, exactCompletion) &&
                    ReferenceEquals(typedAdmission?.Custody, custody);
            }

            internal bool TryPublishTypedCustody(
                ReceivedTypedCheckpointAdmission sourceAdmission,
                TypedCheckpointCustody custody)
            {
                if (sourceAdmission == null || custody == null ||
                    !ReferenceEquals(typedAdmission, sourceAdmission) ||
                    !ReferenceEquals(sourceAdmission.Custody, custody) ||
                    !ReferenceEquals(nativeDecodedSave, custody.DecodedSave) ||
                    !ReferenceEquals(nativeDecodedMap, custody.DecodedMap) ||
                    !IsPassiveTransferPreparationCurrent()) return false;
                Interlocked.Exchange(ref phase, ReceivedEntryPhaseWholeTypedAdmitted);
                return ReferenceEquals(typedAdmission, sourceAdmission) &&
                    ReferenceEquals(AdmittedTypedCustody, custody) &&
                    IsPassiveTransferPreparationCurrent();
            }

            internal void ReleasePendingNativeInput(
                CheckpointTransferWorker.Completion exactCompletion)
            {
                if (!ReferenceEquals(retainedNativeData, exactCompletion)) return;
                retainedNativeData = null;
                nextEntryComponent = 1;
                exactCompletion.ReleaseEntryBufferReservation();
                TryQueueNextSourceWork();
            }

            internal bool TryGetPendingTypedComponent(int expectedIndex, out byte[] bytes,
                out CheckpointTransferWorker.Completion accountingOwner)
            {
                bytes = null;
                accountingOwner = null;
                if (!IsTransferPreparationCurrent() || retainedTypedComponent == null ||
                    retainedTypedComponent.EntryComponentIndex != expectedIndex ||
                    nextEntryComponent != expectedIndex ||
                    entrySnapshot == null || !entrySnapshot.IsOpen) return false;
                CheckpointTransferWorker.Completion exactCompletion = retainedTypedComponent;
                if (!exactCompletion.TryBeginEntryBufferUse(out bytes)) return false;
                if (!IsTransferPreparationCurrent() || !entrySnapshot.IsOpen)
                {
                    exactCompletion.EndEntryBufferUse();
                    bytes = null;
                    return false;
                }
                accountingOwner = exactCompletion;
                return true;
            }

            internal void ReleasePendingTypedComponent(
                CheckpointTransferWorker.Completion exactCompletion)
            {
                if (!ReferenceEquals(retainedTypedComponent, exactCompletion) ||
                    exactCompletion.EntryComponentIndex != nextEntryComponent) return;
                retainedTypedComponent = null;
                nextEntryComponent++;
                exactCompletion.ReleaseEntryBufferReservation();
                TryQueueNextSourceWork();
            }

            internal bool TryQueueSnapshotRetirement()
            {
                if (entrySnapshot == null || Volatile.Read(ref snapshotDisposalQueued) != 0)
                    return true;
                if (!CheckpointTransferWorker.TryQueueReceivedEntrySnapshotDisposal(
                        this, entrySnapshot)) return false;
                Interlocked.Exchange(ref snapshotDisposalQueued, 1);
                entrySnapshot = null;
                return true;
            }

            internal void RetireExact()
            {
                if (Interlocked.Exchange(ref retired, 1) != 0) return;
                pendingEntryReadTicket?.Cancel();
                pendingEntryReadTicket = null;
                CheckpointTransferWorker.Completion nativeData = retainedNativeData;
                retainedNativeData = null;
                nativeData?.ReleaseEntryBufferReservation();
                CheckpointTransferWorker.Completion typedComponent = retainedTypedComponent;
                retainedTypedComponent = null;
                typedComponent?.ReleaseEntryBufferReservation();
                // A promoted world owns a separate exact retention handle. A
                // transfer-row reset may retire this row without disposing
                // that world’s original H snapshot.
                if (promotedSnapshotRetention == null)
                {
                    Interlocked.Exchange(ref phase, ReceivedEntryPhaseRetired);
                    TryQueueSnapshotRetirement();
                }
                if (row != null && ReferenceEquals(row.EntryOwner, this))
                    row.EntryOwner = null;
            }

            internal sealed class NativeWorldSnapshotRetention
            {
                private readonly ReceivedCheckpointEntryOwner owner;
                private readonly ReceivedTypedEntryMaterialization materialization;
                private readonly CheckpointTransferWorker.ReceivedEntrySnapshotHandle snapshot;
                private int retired;

                internal NativeWorldSnapshotRetention(
                    ReceivedCheckpointEntryOwner exactOwner,
                    ReceivedTypedEntryMaterialization exactMaterialization,
                    CheckpointTransferWorker.ReceivedEntrySnapshotHandle exactSnapshot)
                {
                    owner = exactOwner;
                    materialization = exactMaterialization;
                    snapshot = exactSnapshot;
                }

                internal ReceivedTypedEntryMaterialization MaterializationIdentity =>
                    materialization;
                internal bool IsRetired => Volatile.Read(ref retired) != 0;

                internal bool IsExact(object exactOwner, object exactMaterialization,
                    object exactSnapshot) =>
                    ReferenceEquals(owner, exactOwner) &&
                    ReferenceEquals(materialization, exactMaterialization) &&
                    ReferenceEquals(snapshot, exactSnapshot) &&
                    !IsRetired;

                internal bool IsForCustody(object exactOwner,
                    TypedCheckpointCustody exactCustody) =>
                    ReferenceEquals(owner, exactOwner) && exactCustody != null &&
                    ReferenceEquals(materialization?.Preparation?.Custody, exactCustody) &&
                    !IsRetired;

                internal bool IsPassiveCurrent() => !IsRetired && owner != null &&
                    owner.IsExactPromotedSnapshotCurrent(this) &&
                    owner.IsPromotedNativeWorldLifetimeCurrentPassive(this);

                internal bool TryRetireExact() => owner != null &&
                    owner.TryRetirePromotedSnapshot(this);

                internal void MarkRetired() => Interlocked.Exchange(ref retired, 1);
            }
        }

        private const int ReceivedEntryPhaseAgreementAccepted = 1;
        private const int ReceivedEntryPhaseSnapshotOpened = 2;
        private const int ReceivedEntryPhaseNativeAdmitted = 3;
        private const int ReceivedEntryPhaseWholeTypedAdmitted = 4;
        private const int ReceivedEntryPhaseSelectionMaterialized = 5;
        private const int ReceivedEntryPhaseBound = 6;
        private const int ReceivedEntryPhaseWorldPromoted = 7;
        private const int ReceivedEntryPhaseRetired = 8;

        /// <summary>
        /// Closed result from the actual final typed-component completion. It
        /// carries passive content and the private owner identity; it grants
        /// no selection, materialization, native handoff, or release authority.
        /// </summary>
        internal sealed class ReceivedTypedEntryPreparation
        {
            private readonly ReceivedCheckpointEntryOwner owner;
            private readonly CheckpointTransferWorker.Completion completion;
            private readonly TypedCheckpointCustody custody;

            private ReceivedTypedEntryPreparation(
                ReceivedCheckpointEntryOwner exactOwner,
                CheckpointTransferWorker.Completion exactCompletion,
                TypedCheckpointCustody exactCustody)
            {
                owner = exactOwner;
                completion = exactCompletion;
                custody = exactCustody;
            }

            internal TypedCheckpointCustody Custody => custody;
            internal object AgreementIdentity => owner?.AgreementIdentity;
            internal CheckpointReplicaInstallReceipt PassiveReceipt => owner?.PassiveReceipt;
            internal ReceivedCheckpointIdentitySupport Support => owner?.Support;
            internal Guid OriginalStoreId => owner?.OriginalStoreId ?? Guid.Empty;
            internal WorldEntryLoadAttempt Attempt => owner?.Attempt;
            internal ActorOperationSessionBinding Session => owner?.Session;
            internal ulong ActorSteamId => owner?.ActorSteamId ?? 0UL;
            internal string NativeSaveFolder => owner?.NativeSaveFolder;
            internal GameSave DecodedSave => custody?.DecodedSave;
            internal object DecodedMap => custody?.DecodedMap;
            internal CheckpointManifest Manifest => custody?.SelectedManifest;
            internal CampaignRevisionReference Reference => custody?.SelectedReference;
            internal CheckpointNativeMetadataEvidence NativeMetadataEvidence =>
                custody?.NativeMetadataEvidence;
            internal int NativeWorldSeed => custody?.NativeWorldSeed ?? 0;
            internal int NativeDataByteLength => custody?.NativeDataByteLength ?? 0;
            internal byte[] GetNativeDataDigest() => custody?.GetNativeDataDigest();
            internal bool IsOwnedBy(object exactOwner) =>
                exactOwner != null && ReferenceEquals(owner, exactOwner);

            internal bool IsOriginalTypedCompletion(
                CheckpointTransferWorker.Completion exactCompletion) =>
                exactCompletion != null && ReferenceEquals(completion, exactCompletion);

            internal bool IsPassiveSourceCurrent() => owner != null &&
                owner.IsSelectionMaterializationSourceCurrent(this);

            internal bool TryGetCurrentMaterializationRow(
                CheckpointTransferWorker.Completion exactCompletion,
                out object exactRow)
            {
                exactRow = null;
                return owner != null && owner.TryGetSelectionMaterializationRow(
                    this, exactCompletion, out exactRow);
            }

            internal bool TryCreateMaterialization(
                CheckpointTransferWorker.Completion exactCompletion,
                out ReceivedTypedEntryMaterialization materialization)
            {
                materialization = null;
                return owner != null && ReceivedTypedEntryMaterialization
                    .TryCreateFromWorkerCompletion(owner, this, exactCompletion,
                        out materialization);
            }

            /// <summary>Passive exact row/source fence before a native step.</summary>
            internal bool IsPreparationCurrent() =>
                owner != null && owner.TryGetAcceptedNativePreparationCompletion(
                    completion, this, out TypedCheckpointCustody currentCustody) &&
                ReferenceEquals(currentCustody, custody);

            /// <summary>
            /// Callback-capable currentness for main-thread mutation boundaries.
            /// IsPreparationCurrent remains a passive identity query and must
            /// not be used as actor/session authorization.
            /// </summary>
            internal bool IsMainThreadCurrent() => owner != null &&
                owner.IsMainThreadPreparationCurrent(this) &&
                IsPreparationCurrent();

            /// <summary>
            /// Retained original-H source lifetime. Until a later exact world
            /// promotion transfers custody, this remains row-bound.
            /// </summary>
            internal bool IsOriginalSourceLifetimeCurrent() =>
                owner != null && owner.IsTypedNativeHandoffCurrent(custody, this);

            internal static bool TryCreateFromAcceptedCompletion(
                object opaqueOwner,
                CheckpointTransferWorker.Completion exactCompletion,
                out ReceivedTypedEntryPreparation preparation)
            {
                preparation = null;
                if (!(opaqueOwner is ReceivedCheckpointEntryOwner owner) ||
                    !owner.TryGetAcceptedNativePreparationCompletion(exactCompletion, null,
                        out TypedCheckpointCustody exactCustody)) return false;
                var created = new ReceivedTypedEntryPreparation(owner,
                    exactCompletion, exactCustody);
                if (!created.IsPreparationCurrent()) return false;
                preparation = created;
                return true;
            }
        }

        /// <summary>
        /// Closed worker result that binds the exact typed preparation to the
        /// active-selection CAS and evidence-aware native materialization. It
        /// is minted only by the main completion consumer for the exact queued
        /// worker ticket after the worker released all leases.
        /// </summary>
        internal sealed partial class ReceivedTypedEntryMaterialization
        {
            private readonly ReceivedTypedEntryPreparation preparation;
            private readonly CheckpointTransferWorker.Completion completion;
            private readonly CheckpointTransferWorkTicket ticket;
            private readonly ActiveCampaignSelectionRecord selection;
            private readonly CheckpointNativeMaterializationReadReceipt materializedReceipt;
            private readonly ReceivedCheckpointEntryOwner owner;

            private ReceivedTypedEntryMaterialization(
                ReceivedCheckpointEntryOwner exactOwner,
                ReceivedTypedEntryPreparation exactPreparation,
                CheckpointTransferWorker.Completion exactCompletion,
                ActiveCampaignSelectionRecord exactSelection,
                CheckpointNativeMaterializationReadReceipt exactReceipt)
            {
                preparation = exactPreparation;
                completion = exactCompletion;
                ticket = exactCompletion.EntryReadTicket;
                selection = exactSelection;
                materializedReceipt = exactReceipt;
                owner = exactOwner;
            }

            internal ReceivedTypedEntryPreparation Preparation => preparation;
            internal CheckpointReplicaInstallReceipt PassiveReceipt =>
                preparation?.PassiveReceipt;
            internal ActiveCampaignSelectionRecord Selection => selection;
            internal CheckpointNativeMaterializationReadReceipt MaterializationReceipt =>
                materializedReceipt;
            internal CheckpointNativeMetadataEvidence NativeMetadataEvidence =>
                preparation?.NativeMetadataEvidence;
            internal string NativeSaveFolder => preparation?.NativeSaveFolder;
            internal GameSave DecodedSave => preparation?.DecodedSave;
            internal object DecodedMap => preparation?.DecodedMap;
            internal ulong ActorSteamId => preparation?.ActorSteamId ?? 0UL;
            internal WorldEntryLoadAttempt Attempt => preparation?.Attempt;
            internal ActorOperationSessionBinding Session => preparation?.Session;
            internal CampaignRevisionReference Reference => preparation?.Reference;
            internal Guid SelectedStoreId => selection?.StoreId ?? Guid.Empty;
            internal ulong SelectionGeneration => selection?.Generation ?? 0UL;
            internal string MaterializedFolderPath => materializedReceipt?.FolderPath;
            internal string MaterializedBasename => materializedReceipt?.Basename;
            internal byte[] GetNativeDataDigest() => preparation?.GetNativeDataDigest();

            /// <summary>Callback-capable row/attempt fence for starting native work.</summary>
            internal bool IsCurrent() => preparation != null &&
                preparation.IsMainThreadCurrent() && IsPassiveCurrent();

            /// <summary>
            /// Callback-free post-validation identity fence. The worker already
            /// performed and released the final storage lease; this does not
            /// reopen or revalidate external files.
            /// </summary>
            internal bool IsPassiveCurrent()
            {
                return owner != null && owner.IsExactMaterializationPassiveCurrent(
                    this, preparation, completion, ticket, selection, materializedReceipt);
            }

            internal bool IsOwnedBy(object exactOwner) =>
                exactOwner != null && ReferenceEquals(owner, exactOwner);

            internal bool IsFromCompletion(
                CheckpointTransferWorker.Completion exactCompletion) =>
                exactCompletion != null && ReferenceEquals(completion, exactCompletion);

            internal static bool TryCreateFromWorkerCompletion(
                object opaqueOwner,
                ReceivedTypedEntryPreparation exactPreparation,
                CheckpointTransferWorker.Completion exactCompletion,
                out ReceivedTypedEntryMaterialization materialization)
            {
                materialization = null;
                if (!(opaqueOwner is ReceivedCheckpointEntryOwner owner) ||
                    exactPreparation == null || exactCompletion == null ||
                    !owner.IsExactMaterializationCompletionCurrent(
                        exactPreparation, exactCompletion)) return false;
                var created = new ReceivedTypedEntryMaterialization(owner,
                    exactPreparation, exactCompletion,
                    exactCompletion.MaterializedSelection,
                    exactCompletion.MaterializationReceipt);
                if (!owner.TryAdoptMaterialization(exactPreparation,
                    exactCompletion, created)) return false;
                materialization = created;
                return true;
            }
        }

        private static bool TryCreateCurrentReceivedEntryOwner(
            object opaqueRow, object opaqueAgreement, out object opaqueOwner)
        {
            opaqueOwner = null;
            if (!(opaqueRow is PendingCheckpointTransferRequest row) ||
                !(opaqueAgreement is AuthenticatedCheckpointSelectionAgreement agreement) ||
                !ReceivedCheckpointEntryOwner.TryCreateFromCurrentRow(
                    row, agreement, out ReceivedCheckpointEntryOwner owner)) return false;
            opaqueOwner = owner;
            return true;
        }

        private static bool IsCurrentReceivedEntryOwner(
            object opaqueOwner, bool requireTransferRow)
        {
            if (!(opaqueOwner is ReceivedCheckpointEntryOwner owner)) return false;
            return requireTransferRow
                ? owner.IsTransferPreparationCurrent()
                : owner.IsPassiveTransferPreparationCurrent();
        }

        private static void HandleReceivedSelectionBaselineCompletion(
            CheckpointTransferWorker.Completion result)
        {
            PendingCheckpointTransferRequest row =
                result?.OwnerTicket as PendingCheckpointTransferRequest;
            CheckpointTransferWorkTicket ticket = result?.EntryReadTicket;
            if (row == null || ticket == null ||
                !ReferenceEquals(row.SelectionBaselineTicket, ticket)) return;

            bool current = false;
            try { current = row.IsCurrent(); }
            catch (Exception) { current = false; }
            bool passive = current && row.IsPassiveCurrent() &&
                ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                ReferenceEquals(row.SelectionBaselineTicket, ticket);
            if (!passive)
            {
                if (ReferenceEquals(row.SelectionBaselineTicket, ticket))
                    row.SelectionBaselineTicket = null;
                return;
            }

            bool valid = result.Failure == CheckpointTransferWorkFailure.None &&
                (result.SelectionBaselinePresent
                    ? result.SelectionBaseline != null &&
                        result.SelectionBaseline.CampaignId == row.CampaignId &&
                        result.SelectionBaseline.Generation != 0 &&
                        result.SelectionBaseline.StoreId != Guid.Empty &&
                        result.SelectionBaselineHead != null &&
                        result.SelectionBaselineHead.CampaignId == row.CampaignId &&
                        result.ExpectedSelectionGeneration ==
                            result.SelectionBaseline.Generation &&
                        result.ExpectedSelectionStoreId == result.SelectionBaseline.StoreId &&
                        ReferenceEquals(result.ExpectedSelectionHead,
                            result.SelectionBaselineHead) &&
                        result.SelectionFailure == ActiveCampaignSelectionFailure.None
                    : result.SelectionBaseline == null &&
                        result.SelectionBaselineHead == null &&
                        result.ExpectedSelectionGeneration == 0 &&
                        result.ExpectedSelectionStoreId == Guid.Empty &&
                        result.ExpectedSelectionHead == null &&
                        result.SelectionFailure == ActiveCampaignSelectionFailure.Missing);
            if (!valid)
            {
                row.SelectionBaselineTicket = null;
                RejectModernCheckpointTransfer(row,
                    "The active campaign selection could not be captured before checkpoint admission.");
                return;
            }

            row.SelectionBaseline = result.SelectionBaseline;
            row.SelectionBaselineHead = result.SelectionBaselineHead;
            row.ExpectedSelectionGeneration = result.ExpectedSelectionGeneration;
            row.ExpectedSelectionStoreId = result.ExpectedSelectionStoreId;
            row.SelectionBaselinePresent = result.SelectionBaselinePresent;
            row.SelectionBaselineReady = true;
            row.SelectionBaselineTicket = null;

            if (!row.IsPassiveCurrent() ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row)) return;
            if (row.EntryPreparation != null && row.EntryOwner != null &&
                !row.EntryOwner.TryQueueSelectionMaterialization(row.EntryPreparation))
                RejectModernCheckpointTransfer(row,
                    "The exact selected checkpoint could not enter worker materialization.");
        }

        private static void HandleReceivedEntryMaterializationCompletion(
            CheckpointTransferWorker.Completion result)
        {
            ReceivedTypedEntryPreparation preparation =
                result?.OwnerTicket as ReceivedTypedEntryPreparation;
            if (preparation == null ||
                result.Kind != CheckpointTransferWorkKind.MaterializeReceivedEntry ||
                !preparation.TryGetCurrentMaterializationRow(result, out object opaqueRow) ||
                !(opaqueRow is PendingCheckpointTransferRequest row) ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) || row.Retired ||
                !ReferenceEquals(row.EntryPreparation, preparation) ||
                !ReferenceEquals(row.EntryMaterializationTicket, result.EntryReadTicket) ||
                !row.SelectionMaterializationQueued ||
                !ReferenceEquals(preparation, result.OwnerTicket)) return;

            bool current = false;
            try { current = preparation.IsMainThreadCurrent(); }
            catch (Exception) { current = false; }
            if (!current || !preparation.IsPassiveSourceCurrent() ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !ReferenceEquals(row.EntryMaterializationTicket, result.EntryReadTicket))
            {
                if (ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.EntryPreparation, preparation) &&
                    !row.Retired && row.IsPassiveCurrent())
                    RejectModernCheckpointTransfer(row,
                        "The received checkpoint became stale before local activation.");
                return;
            }

            ReceivedTypedEntryMaterialization exactMaterialization = null;
            bool workPassed = result.Failure == CheckpointTransferWorkFailure.None &&
                result.FinalMaterializationFencePassed &&
                result.MaterializedSelection != null &&
                result.MaterializationReceipt != null;
            if (!workPassed || !preparation.TryCreateMaterialization(result,
                    out exactMaterialization))
            {
                // Name the refusing step: the selection switch, the native
                // write, or the main-thread adoption after both passed.
                RejectModernCheckpointTransfer(row,
                    "The received checkpoint was not durably selected and materialized (" +
                    (workPassed
                        ? "adoption refused"
                        : "work " + result.Failure + ", selection " + result.SelectionFailure +
                          ", native " + result.MaterializationFailure +
                          (result.MaterializedSelection != null ? ", selected" : "") +
                          (result.FinalMaterializationFencePassed ? ", fenced" : "")) + ").");
                return;
            }

            bool tokenCurrent = false;
            try { tokenCurrent = exactMaterialization.IsCurrent(); }
            catch (Exception) { tokenCurrent = false; }
            if (!tokenCurrent || !exactMaterialization.IsPassiveCurrent() ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !ReferenceEquals(row.EntryMaterialization, exactMaterialization)) return;

            try
            {
                BeginReceivedNativeEntry(exactMaterialization);
            }
            catch (Exception)
            {
                if (ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.EntryMaterialization, exactMaterialization) &&
                    exactMaterialization.IsPassiveCurrent())
                    RejectModernCheckpointTransfer(row,
                        "The received checkpoint native handoff failed.");
                return;
            }

            // Native entry callbacks can install a successor. Only observe the
            // old token here; never mutate its row after a callback boundary.
            exactMaterialization.IsPassiveCurrent();
        }

        private static partial void BeginReceivedNativeEntry(
            ReceivedTypedEntryMaterialization exactMaterialization);

        private static void HandleReceivedEntryWorkerCompletion(
            CheckpointTransferWorker.Completion result)
        {
            if (result.Kind == CheckpointTransferWorkKind.DisposeReceivedEntrySnapshot)
                return;

            ReceivedCheckpointEntryOwner owner =
                result.OwnerTicket as ReceivedCheckpointEntryOwner;
            bool exactPendingSourceTicket = owner != null &&
                owner.IsPendingSourceTicket(result.EntryReadTicket);
            bool adopted = false;
            bool exactSnapshotCleanupQueued = false;
            try
            {
                if (owner != null && owner.TryAcceptSourceCompletion(result))
                {
                    adopted = true;
                    if (result.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot)
                    {
                        owner.TryQueueNextSourceWork();
                    }
                    else if (result.Kind == CheckpointTransferWorkKind.ReadReceivedEntryComponent)
                    {
                        bool admitted;
                        if (result.EntryComponentIndex == 0)
                        {
                            admitted = owner.TryAdmitNativeComponent(
                                out TypedCheckpointAdmissionFailure failure);
                            owner.LastTypedFailure = failure;
                        }
                        else
                        {
                            admitted = owner.TryConsumePendingTypedAdmissionComponent(
                                out TypedCheckpointAdmissionFailure failure);
                            owner.LastTypedFailure = failure;
                        }

                        string bootstrapRefusal = null;
                        if (admitted && owner.AdmittedTypedCustody != null)
                        {
                            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
                            if (row == null || !ReferenceEquals(row.EntryOwner, owner) ||
                                row.EntryPreparation != null ||
                                !TryVerifyBootstrapEntrantH2(row,
                                    owner.AdmittedTypedCustody, out bootstrapRefusal) ||
                                !TryVerifyCampaignNewcomer(row,
                                    owner.AdmittedTypedCustody, out bootstrapRefusal) ||
                                !ReceivedTypedEntryPreparation.TryCreateFromAcceptedCompletion(
                                    owner, result,
                                    out ReceivedTypedEntryPreparation preparation) ||
                                !owner.IsPassiveTransferPreparationCurrent())
                            {
                                admitted = false;
                                owner.LastTypedFailure = TypedCheckpointAdmissionFailure.Superseded;
                            }
                            else
                            {
                                row.EntryPreparation = preparation;
                                if (!ReferenceEquals(row.EntryPreparation, preparation) ||
                                    !preparation.IsPreparationCurrent())
                                {
                                    if (ReferenceEquals(row.EntryPreparation, preparation))
                                        row.EntryPreparation = null;
                                    admitted = false;
                                    owner.LastTypedFailure = TypedCheckpointAdmissionFailure.Superseded;
                                }
                                else if (row.SelectionBaselineReady &&
                                    !owner.TryQueueSelectionMaterialization(preparation))
                                {
                                    admitted = false;
                                    owner.LastTypedFailure = TypedCheckpointAdmissionFailure.Superseded;
                                }
                            }
                        }

                        if (!admitted)
                        {
                            if (owner.IsExactCurrentTransferRow)
                            {
                                PendingCheckpointTransferRequest row =
                                    pendingCheckpointTransferRequest;
                                RejectModernCheckpointTransfer(row,
                                    string.IsNullOrEmpty(bootstrapRefusal)
                                        ? "The received checkpoint failed exact native or typed validation."
                                        : bootstrapRefusal);
                                if (ReferenceEquals(row?.EntryOwner, owner))
                                    owner.RetireExact();
                            }
                            else
                            {
                                owner.RetireExact();
                            }
                        }
                    }
                    return;
                }

                if (result.EntrySnapshot != null)
                {
                    exactSnapshotCleanupQueued =
                        CheckpointTransferWorker.TryQueueReceivedEntrySnapshotDisposal(
                            owner, result.EntrySnapshot);
                }

                if (owner != null)
                {
                    bool exactCurrentRow = owner.IsExactCurrentTransferRow;
                    if (exactCurrentRow && exactPendingSourceTicket)
                    {
                        PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
                        RejectModernCheckpointTransfer(row,
                            "The selected checkpoint could not be reopened from its exact passive receipt.");
                        if (ReferenceEquals(row.EntryOwner, owner)) owner.RetireExact();
                    }
                    else if (!exactCurrentRow) owner.RetireExact();
                }
            }
            finally
            {
                if (result.Kind == CheckpointTransferWorkKind.ReadReceivedEntryComponent &&
                    !adopted && (owner == null || !owner.IsRetainingNativeCompletion(result)))
                    result.ReleaseEntryBufferReservation();
                if (result.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot &&
                    !adopted && !exactSnapshotCleanupQueued)
                    result.ReleaseEntryCleanupSlot();
            }
        }

        private static void RetireReceivedEntryOwnerForRow(
            PendingCheckpointTransferRequest row)
        {
            if (row?.EntryOwner != null) row.EntryOwner.RetireExact();
        }

        internal static bool IsReceivedEntryOwnerCurrentForTypedCustody(
            object opaqueOwner, CheckpointManifest manifest,
            CampaignRevisionReference reference, GameSave exactDecodedSave,
            object exactDecodedMap, byte[] nativeDataDigest)
        {
            return opaqueOwner is ReceivedCheckpointEntryOwner owner &&
                owner.IsExactReceivedTypedSourceForCustody(manifest, reference,
                    exactDecodedSave, exactDecodedMap, nativeDataDigest);
        }

    }
}
