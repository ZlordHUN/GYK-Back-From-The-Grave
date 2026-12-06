using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        internal sealed partial class Attempt
        {
            partial void BeforeNativeCreationForH1(ref bool mayContinue) =>
                mayContinue = TryReserveNativeBootstrapH1BeforeCreation();

            partial void DisposeNativeBootstrapH1AttemptResources() =>
                DisposeNativeBootstrapH1Resources();

            partial void ValidateNativeFreshInventoryForH1(
                InventoryInitScope scope, GameSave save,
                object previousInventory, bool originalRan, Item candidate,
                ref bool accepted)
            {
                if (!IsNativeBootstrapH1Attempt) return;
                accepted = CompleteNativeBootstrapH1InventoryFrame(scope, save,
                    previousInventory, originalRan, candidate,
                    nativeShapes?.GameSaveInventory);
                if (!accepted)
                    Fail("the exact H1 inventory frame did not complete its ordered owned writes before the raw snapshot");
            }

            private Guid nativeH1StoreId;
            private Guid nativeH1CampaignId;
            private Guid nativeH1BootstrapId;
            private Guid nativeH1OperationId;
            private Guid nativeH1StageId;
            private ulong[] nativeH1Roster;
            private NativeBootstrapH1Namespace nativeH1Namespace;
            private CheckpointPublicationReservation nativeH1Reservation;
            private NativeBootstrapH1PublicationReceipt nativeH1Receipt;
            private int nativeH1PublicationStarted;

            private readonly struct NativeBootstrapH1StorageIdentitySnapshot
            {
                private readonly NativeBootstrapH1PayloadAdmissionReceipt admission;
                private readonly NativePayloadCapture capture;
                private readonly NativeSerializerInitialGameSaveProfile rootProfile;
                private readonly NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt
                    privateProbeReceipt;
                private readonly NativeSaveBinaryPreflight.Profile scannerProfile;
                private readonly NativePayloadOwner payloadOwner;
                private readonly NativeBootstrapH1Namespace ownedNamespace;
                private readonly CheckpointPublicationReservation reservation;
                private readonly ulong[] acceptedRoster;
                private readonly IReadOnlyList<ulong> loadRoster;
                private readonly NativeBootstrapInitialNativeInfoCapture metadata;
                private readonly NativeBootstrapInitialGameSaveBinary initialFrame;
                private readonly SaveSlotData slot;
                private readonly string slotName;
                private readonly GameSave save;
                private readonly Item inventory;
                private readonly ActorOperationSessionBinding session;
                private readonly WorldEntryLoadAttempt loadAttempt;
                private readonly ulong lobbyId;
                private readonly ulong sessionEpoch;
                private readonly ulong worldGenerationId;
                private readonly ulong loadId;
                private readonly ulong hostSteamId;
                private readonly Guid campaignId;
                private readonly Guid operationId;
                private readonly Guid stageId;

                internal NativeBootstrapH1PayloadAdmissionReceipt Admission =>
                    admission;
                internal NativeSerializerInitialGameSaveProfile Profile =>
                    rootProfile;

                internal NativeBootstrapH1StorageIdentitySnapshot(
                    Attempt attempt, NativePayloadOwner exactOwner)
                {
                    admission = attempt.nativeH1PayloadAdmission;
                    capture = attempt.NativePayloadCaptureSnapshot;
                    rootProfile = capture?.RootProfile;
                    privateProbeReceipt = capture?.H1PrivateProbeReceipt;
                    scannerProfile = privateProbeReceipt?.ScannerProfileIdentity;
                    payloadOwner = exactOwner;
                    ownedNamespace = attempt.nativeH1Namespace;
                    reservation = attempt.nativeH1Reservation;
                    acceptedRoster = attempt.nativeH1Roster;
                    loadRoster = attempt.loadAttempt?.Roster;
                    metadata = capture?.Metadata;
                    initialFrame = capture?.InitialFrame;
                    slot = metadata?.Slot;
                    slotName = metadata?.SlotName;
                    save = attempt.newSave;
                    inventory = attempt.freshInventory;
                    session = attempt.session;
                    loadAttempt = attempt.loadAttempt;
                    lobbyId = attempt.lobbyId;
                    sessionEpoch = session?.Epoch ?? 0UL;
                    worldGenerationId = attempt.worldGenerationId;
                    loadId = loadAttempt?.LoadId ?? 0UL;
                    hostSteamId = session?.HostSteamId ?? 0UL;
                    campaignId = attempt.nativeH1CampaignId;
                    operationId = attempt.nativeH1OperationId;
                    stageId = attempt.nativeH1StageId;
                }

                internal bool IsCurrentIdentity(Attempt attempt)
                {
                    if (attempt == null || payloadOwner == null || admission == null ||
                        capture == null || rootProfile == null ||
                        privateProbeReceipt == null || scannerProfile == null ||
                        ownedNamespace == null || reservation == null ||
                        acceptedRoster == null || acceptedRoster.Length == 0 ||
                        loadRoster == null || metadata == null || initialFrame == null ||
                        slot == null || string.IsNullOrEmpty(slotName) || save == null ||
                        inventory == null || session == null || loadAttempt == null ||
                        !ReferenceEquals(attempt.nativePayloadOwner, payloadOwner) ||
                        !ReferenceEquals(attempt.nativeH1PayloadAdmission, admission) ||
                        !ReferenceEquals(attempt.NativePayloadCaptureSnapshot, capture) ||
                        !ReferenceEquals(attempt.nativeH1Namespace, ownedNamespace) ||
                        !ReferenceEquals(attempt.nativeH1Reservation, reservation) ||
                        !ReferenceEquals(attempt.nativeH1Roster, acceptedRoster) ||
                        !ReferenceEquals(attempt.session, session) ||
                        !ReferenceEquals(attempt.loadAttempt, loadAttempt) ||
                        !ReferenceEquals(loadAttempt.Roster, loadRoster) ||
                        !ReferenceEquals(capture.Metadata, metadata) ||
                        !ReferenceEquals(capture.InitialFrame, initialFrame) ||
                        !ReferenceEquals(metadata.Slot, slot) ||
                        !ReferenceEquals(metadata.Save, save) ||
                        !ReferenceEquals(slot.linked_save, save) ||
                        !ReferenceEquals(attempt.newSave, save) ||
                        !ReferenceEquals(attempt.freshInventory, inventory) ||
                        !string.Equals(metadata.SlotName, slotName,
                            StringComparison.Ordinal) ||
                        !string.Equals(slotName,
                            payloadOwner.NativePayloadGeneratedFilename,
                            StringComparison.Ordinal) ||
                        !payloadOwner.IsH1StorageReady ||
                        attempt.lobbyId != lobbyId || session.Epoch != sessionEpoch ||
                        attempt.worldGenerationId != worldGenerationId ||
                        attempt.nativeH1CampaignId != campaignId ||
                        attempt.nativeH1OperationId != operationId ||
                        attempt.nativeH1StageId != stageId ||
                        loadAttempt.LoadId != loadId ||
                        session.HostSteamId != hostSteamId ||
                        ownedNamespace.CampaignId != campaignId ||
                        ownedNamespace.OperationId != operationId ||
                        ownedNamespace.StageId != stageId ||
                        reservation.CampaignId != campaignId ||
                        reservation.OperationId != operationId ||
                        reservation.StageId != stageId ||
                        ownedNamespace.LobbyId != lobbyId ||
                        ownedNamespace.SessionEpoch != sessionEpoch ||
                        ownedNamespace.WorldGenerationId != worldGenerationId ||
                        ownedNamespace.LoadId != loadId ||
                        ownedNamespace.HostSteamId != hostSteamId ||
                        !ownedNamespace.MatchesRoster(acceptedRoster, hostSteamId) ||
                        loadRoster.Count != acceptedRoster.Length ||
                        !ReferenceEquals(NativeCampaignBootstrapCoordinator
                            .CurrentSnapshot(), attempt) ||
                        !attempt.IsNativeBootstrapH1RootCaptureIdentityCurrent(
                            admission, capture, rootProfile, privateProbeReceipt,
                            scannerProfile) ||
                        !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        !attempt.IsNativePayloadOwnerPassiveIdentityForH1StorageSnapshotCurrent(
#else
                        !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(
#endif
                            payloadOwner, save, inventory,
                            requireEncoderEvidence: false))
                        return false;

                    for (int index = 0; index < acceptedRoster.Length; index++)
                        if (loadRoster[index] != acceptedRoster[index]) return false;

                    // The passive fence above is now a pure read of pinned
                    // managed identities and raw native singleton roots. It
                    // cannot reenter and restore a stale value, so one final
                    // owner/profile comparison is sufficient here.
                    return true;
                }

                internal bool IsCurrentFull(Attempt attempt)
                {
                    return IsCurrentIdentity(attempt) &&
                        rootProfile.IsCurrentH1PrivateProbe(
                            admission.SerializerClosure) &&
                        IsCurrentIdentity(attempt);
                }

                internal NativePayloadCapture Capture => capture;
                internal GameSave Save => save;
                internal Item Inventory => inventory;
            }

            /// <summary>
            /// One private byte-storage interval for one already-admitted H1
            /// Attempt. It holds defensive input copies and the original
            /// identity tuple; it is neither native execution permission nor
            /// a reusable currentness/cache token. The committed snapshot may
            /// retain its callback, but ExitStorage is irreversible and makes
            /// every later stream operation run the full original-tuple fence.
            /// </summary>
            private sealed class NativeBootstrapH1CapturedStorageProof
            {
                private const int Created = 0;
                private const int StorageActive = 1;
                private const int StorageExited = 2;

                private readonly Attempt attempt;
                private readonly NativePayloadOwner payloadOwner;
                private readonly NativeBootstrapH1StorageIdentitySnapshot identity;
                private readonly NativeBootstrapH1FreshProfileAdmission profileAdmission;
                private readonly NativeBootstrapProfileBodyContent profileContent;
                private readonly byte[] exactInitialFrame;
                private readonly byte[] exactNativeInfo;
                private readonly byte[] exactProfileCapsule;
                private readonly ushort infoFormatVersion;
                private readonly string slotName;
                private readonly ulong hostSteamId;
                private readonly ulong[] acceptedRoster;
                private int state;
                private int storageThreadId;

                private NativeBootstrapH1CapturedStorageProof(Attempt exactAttempt,
                    NativePayloadOwner exactPayloadOwner,
                    NativeBootstrapH1StorageIdentitySnapshot exactIdentity,
                    NativeBootstrapH1FreshProfileAdmission exactProfileAdmission,
                    NativeBootstrapProfileBodyContent exactProfileContent,
                    byte[] initialFrame, byte[] nativeInfo, byte[] profileCapsule,
                    ushort exactInfoFormatVersion, string exactSlotName,
                    ulong exactHostSteamId, ulong[] exactAcceptedRoster)
                {
                    attempt = exactAttempt;
                    payloadOwner = exactPayloadOwner;
                    identity = exactIdentity;
                    profileAdmission = exactProfileAdmission;
                    profileContent = exactProfileContent;
                    exactInitialFrame = (byte[])initialFrame.Clone();
                    exactNativeInfo = (byte[])nativeInfo.Clone();
                    exactProfileCapsule = (byte[])profileCapsule.Clone();
                    infoFormatVersion = exactInfoFormatVersion;
                    slotName = exactSlotName;
                    hostSteamId = exactHostSteamId;
                    acceptedRoster = (ulong[])exactAcceptedRoster.Clone();
                }

                internal static bool TryCreate(Attempt exactAttempt,
                    NativePayloadOwner exactPayloadOwner,
                    NativeBootstrapH1FreshProfileAdmission exactProfileAdmission,
                    out NativeBootstrapH1CapturedStorageProof proof)
                {
                    proof = null;
                    try
                    {
                        if (exactAttempt == null || exactPayloadOwner == null ||
                            exactProfileAdmission == null ||
                            !exactProfileAdmission.IsBoundTo(exactAttempt,
                                exactPayloadOwner) ||
                            exactAttempt.nativeH1PayloadAdmission == null ||
                            !ReferenceEquals(exactProfileAdmission.ExactContent,
                                exactAttempt.FreshBootstrapProfileContent) ||
                            exactAttempt.nativeH1Roster == null ||
                            exactAttempt.nativeH1Roster.Length == 0)
                            return false;

                        var exactIdentity = new NativeBootstrapH1StorageIdentitySnapshot(
                            exactAttempt, exactPayloadOwner);
                        if (!exactIdentity.IsCurrentFull(exactAttempt)) return false;
                        NativePayloadCapture capture = exactIdentity.Capture;
                        NativeBootstrapInitialNativeInfoCapture metadata = capture?.Metadata;
                        NativeBootstrapInitialGameSaveBinary frame = capture?.InitialFrame;
                        byte[] frameBytes = frame?.CopyBytes();
                        byte[] infoBytes = metadata?.CopyInfoBytes();
                        byte[] capsuleBytes = exactProfileAdmission.CopyCapsule();
                        NativeBootstrapProfileBodyContent exactContent =
                            exactProfileAdmission.ExactContent;
                        if (capture == null || metadata == null || frame == null ||
                            frameBytes == null || frameBytes.Length == 0 ||
                            frameBytes.Length != frame.Length || infoBytes == null ||
                            infoBytes.Length == 0 || capsuleBytes == null ||
                            capsuleBytes.Length == 0 || exactContent == null ||
                            !metadata.MatchesExactInfo(infoBytes) ||
                            !exactProfileAdmission.MatchesExactCapsule(capsuleBytes) ||
                            exactProfileAdmission.OwnerSteamId == 0UL ||
                            exactProfileAdmission.OwnerSteamId !=
                                exactAttempt.session.HostSteamId ||
                            exactAttempt.nativeH1Roster.Length < 1 ||
                            exactAttempt.nativeH1Roster.Length >
                                WorldEntryLoadAttempt.MaxRosterCount ||
                            !exactIdentity.IsCurrentIdentity(exactAttempt))
                            return false;

                        proof = new NativeBootstrapH1CapturedStorageProof(
                            exactAttempt, exactPayloadOwner, exactIdentity,
                            exactProfileAdmission, exactContent, frameBytes, infoBytes,
                            capsuleBytes, metadata.InfoFormatVersion, metadata.SlotName,
                            exactAttempt.session.HostSteamId,
                            exactAttempt.nativeH1Roster);
                        return true;
                    }
                    catch (Exception)
                    {
                        proof = null;
                        return false;
                    }
                }

                internal bool EnterStorage()
                {
                    storageThreadId = Thread.CurrentThread.ManagedThreadId;
                    if (Interlocked.CompareExchange(ref state, StorageActive,
                            Created) == Created)
                        return true;
                    storageThreadId = 0;
                    return false;
                }

                internal void ExitStorage()
                {
                    // No reset/re-entry path exists. This delegate may be
                    // retained by reopened snapshot streams, so a successful
                    // publication permanently switches them back to full
                    // original-tuple currentness.
                    Interlocked.Exchange(ref state, StorageExited);
                }

                internal byte[] CopyInitialFrame() =>
                    (byte[])exactInitialFrame.Clone();
                internal byte[] CopyNativeInfo() =>
                    (byte[])exactNativeInfo.Clone();
                internal string SlotName => slotName;
                internal ushort InfoFormatVersion => infoFormatVersion;
                internal ulong HostSteamId => hostSteamId;
                internal NativeBootstrapH1FreshProfileAdmission ProfileAdmission =>
                    profileAdmission;
                internal IReadOnlyList<ulong> CopyAcceptedRoster() =>
                    Array.AsReadOnly((ulong[])acceptedRoster.Clone());

                internal bool IsCurrentForStorage()
                {
                    int capturedState = Volatile.Read(ref state);
                    if ((capturedState != StorageActive &&
                            capturedState != StorageExited) ||
                        Thread.CurrentThread.ManagedThreadId !=
                            Volatile.Read(ref storageThreadId) ||
                        !IsExactProofBinding())
                        return false;

                    bool current = capturedState == StorageActive
                        ? IsActiveStorageCurrent()
                        : IsExitedStorageCurrent();
                    return current && Volatile.Read(ref state) == capturedState &&
                        IsExactProofBinding();
                }

                private bool IsExactProofBinding() =>
                    attempt != null && payloadOwner != null &&
                    profileAdmission != null && profileContent != null &&
                    profileAdmission.IsBoundTo(attempt, payloadOwner) &&
                    profileAdmission.MatchesExactCapsule(exactProfileCapsule) &&
                    identity.Admission != null &&
                    ReferenceEquals(attempt.nativePayloadOwner, payloadOwner) &&
                    ReferenceEquals(attempt.nativeH1PayloadAdmission,
                        identity.Admission) &&
                    ReferenceEquals(attempt.NativePayloadCaptureSnapshot,
                        identity.Capture) &&
                    ReferenceEquals(profileAdmission.ExactContent, profileContent) &&
                    ReferenceEquals(attempt.FreshBootstrapProfileContent,
                        profileContent) &&
                    profileAdmission.OwnerSteamId == hostSteamId &&
                    infoFormatVersion == NativeBootstrapNativeInfoFormat2.InfoFormatVersion &&
                    !string.IsNullOrWhiteSpace(slotName) &&
                    exactInitialFrame != null && exactInitialFrame.Length > 0 &&
                    exactNativeInfo != null && exactNativeInfo.Length > 0 &&
                    exactProfileCapsule != null && exactProfileCapsule.Length > 0 &&
                    acceptedRoster != null && acceptedRoster.Length > 0 &&
                    acceptedRoster.Length <= WorldEntryLoadAttempt.MaxRosterCount;

                private bool IsActiveStorageCurrent()
                {
                    return identity.IsCurrentIdentity(attempt) &&
                        attempt.IsNativePayloadOwnerActiveCurrent(payloadOwner,
                            identity.Save, identity.Inventory,
                            requireEncoderEvidence: false, verifyPatchGraph: false) &&
                        identity.IsCurrentIdentity(attempt);
                }

                private bool IsExitedStorageCurrent()
                {
                    // Escaped committed snapshot streams compare against the
                    // original tuple on both sides of the existing full
                    // owner/storage callback. A newly substituted but
                    // internally valid Attempt/profile can never be adopted.
                    return identity.IsCurrentFull(attempt) &&
                        attempt.IsNativePayloadOwnerActiveCurrent(payloadOwner,
                            identity.Save, identity.Inventory,
                            requireEncoderEvidence: false, verifyPatchGraph: false) &&
                        identity.IsCurrentFull(attempt);
                }
            }

            internal CampaignRevisionReference NativeBootstrapH1Reference =>
                nativeH1Receipt?.Reference;
            internal NativeBootstrapH1PublicationReceipt NativeBootstrapH1Receipt =>
                nativeH1Receipt;

            /// <summary>
            /// Reserves all five independent IDs and the campaign's account-local
            /// store before the native save, profile, or map producer can run.
            /// Claims and reservations are intentionally never deleted on refusal.
            /// </summary>
            internal bool TryReserveNativeBootstrapH1BeforeCreation()
            {
                if (nativeH1Namespace != null || nativeH1Reservation != null ||
                    nativeH1PayloadAdmission == null || nativeH1FreshSource == null ||
                    !IsNativeBootstrapH1IngressCurrent() || loadAttempt?.Roster == null ||
                    session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL ||
                    session.LocalActorSteamId != session.HostSteamId)
                    return false;

                try
                {
                    int count = loadAttempt.Roster.Count;
                    if (count < 1 || count > WorldEntryLoadAttempt.MaxRosterCount)
                        return false;
                    var roster = new ulong[count];
                    for (int i = 0; i < count; i++) roster[i] = loadAttempt.Roster[i];
                    nativeH1Roster = roster;
                    nativeH1StoreId = Guid.NewGuid();
                    nativeH1CampaignId = Guid.NewGuid();
                    nativeH1BootstrapId = Guid.NewGuid();
                    nativeH1OperationId = Guid.NewGuid();
                    nativeH1StageId = Guid.NewGuid();
                    if (!DistinctNativeH1Ids() || !IsNativeBootstrapH1IngressCurrent())
                        return false;

                    ICheckpointPublicationFiles defaultFiles =
                        CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                    var fencedFiles = new NativeBootstrapH1FencedFiles(defaultFiles,
                        IsNativeBootstrapH1IngressCurrent);
                    using (CheckpointPublicationLease.EnterNativeBootstrapFence(
                               IsNativeBootstrapH1IngressCurrent))
                    {
                        if (!NativeBootstrapH1Namespace.TryReserve(saveFolder,
                                nativeH1StoreId, nativeH1CampaignId,
                                nativeH1BootstrapId, nativeH1OperationId,
                                nativeH1StageId, lobbyId, session.Epoch,
                                worldGenerationId, loadAttempt.LoadId,
                                session.HostSteamId, nativeH1Roster, fencedFiles,
                                IsNativeBootstrapH1IngressCurrent,
                                out NativeBootstrapH1Namespace reserved) ||
                            reserved == null || !IsNativeBootstrapH1IngressCurrent())
                            return false;

                        // Retain this immediately: if the following publication
                        // reservation fails, the durable namespace is spent and
                        // must not be cleaned up or silently reused.
                        nativeH1Namespace = reserved;
                        if (!CheckpointPublicationStore.TryReserveBeforeCapture(
                                reserved.StoreRoot, reserved.CampaignId,
                                reserved.OperationId, reserved.StageId,
                                CampaignLineageKind.NewCampaign, null, null,
                                fencedFiles,
                                out CheckpointPublicationReservation reservation,
                                out CheckpointPublicationFailure failure) ||
                            reservation == null ||
                            reservation.CampaignId != reserved.CampaignId ||
                            reservation.OperationId != reserved.OperationId ||
                            reservation.StageId != reserved.StageId ||
                            reservation.LineageKind != CampaignLineageKind.NewCampaign ||
                            !reserved.IsExactClaim(fencedFiles) ||
                            !IsNativeBootstrapH1IngressCurrent())
                        {
                            GC.KeepAlive(failure);
                            return false;
                        }
                        nativeH1Reservation = reservation;
                    }
                    return IsNativeBootstrapH1IngressCurrent() &&
                        nativeH1Namespace.IsExactClaim(fencedFiles);
                }
                catch (Exception) { return false; }
            }

            internal bool IsNativeBootstrapH1Current(NativePayloadOwner owner)
            {
                try
                {
                    if (owner == null || !ReferenceEquals(nativePayloadOwner, owner) ||
                        nativeH1Namespace == null || nativeH1Reservation == null ||
                        nativeH1Roster == null ||
                        !ReferenceEquals(NativePayloadCaptureSnapshot?.Metadata,
                            NativePayloadMetadata) ||
                        NativePayloadCaptureSnapshot?.InitialFrame == null ||
                        NativePayloadCaptureSnapshot.Metadata.SlotName == null ||
                        !ReferenceEquals(NativePayloadCaptureSnapshot.Metadata.Save, newSave) ||
                        !ReferenceEquals(NativePayloadCaptureSnapshot.Metadata.Slot.linked_save,
                            newSave) ||
                        !string.Equals(NativePayloadCaptureSnapshot.Metadata.SlotName,
                            owner.NativePayloadGeneratedFilename, StringComparison.Ordinal) ||
                        !IsNativeInitialRootProfileCurrent(
                            NativePayloadCaptureSnapshot.RootProfile) ||
                        !ReferenceEquals(
                            NativePayloadCaptureSnapshot.H1PrivateProbeReceipt,
                            NativePayloadCaptureSnapshot.RootProfile.H1PrivateProbeReceipt) ||
                        !IsNativeBootstrapH1RootCaptureCurrent() ||
                        !nativeH1Namespace.MatchesRoster(nativeH1Roster,
                            session.HostSteamId) ||
                        nativeH1Namespace.CampaignId != nativeH1CampaignId ||
                        nativeH1Namespace.OperationId != nativeH1OperationId ||
                        nativeH1Namespace.StageId != nativeH1StageId ||
                        nativeH1Reservation.CampaignId != nativeH1CampaignId ||
                        nativeH1Reservation.OperationId != nativeH1OperationId ||
                        nativeH1Reservation.StageId != nativeH1StageId ||
                        !owner.IsH1StorageReady ||
                        !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                        !IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _) ||
                        !IsNativeBootstrapH1OwnerActiveCurrent(owner, newSave,
                            freshInventory))
                        return false;

                    // This attempt's accepted roster is immutable. Also ensure
                    // the durable claim's session/host tuple is exactly the one
                    // still installed on the live boundary.
                    if (nativeH1Namespace.LobbyId != lobbyId ||
                        nativeH1Namespace.SessionEpoch != session.Epoch ||
                        nativeH1Namespace.WorldGenerationId != worldGenerationId ||
                        nativeH1Namespace.LoadId != loadAttempt.LoadId ||
                        nativeH1Namespace.HostSteamId != session.HostSteamId ||
                        loadAttempt.Roster.Count != nativeH1Roster.Length)
                        return false;
                    for (int i = 0; i < nativeH1Roster.Length; i++)
                        if (loadAttempt.Roster[i] != nativeH1Roster[i]) return false;
                    return IsNativeBootstrapH1StorageIdentityCurrent(owner);
                }
                catch (Exception) { return false; }
            }

            internal bool IsNativeBootstrapH1OwnerActiveForStorageCallback(
                NativePayloadOwner owner) =>
                IsNativeBootstrapH1StorageIdentityCurrent(owner) &&
                IsNativePayloadOwnerActiveCurrent(owner, newSave, freshInventory,
                    requireEncoderEvidence: false, verifyPatchGraph: false) &&
                IsNativeBootstrapH1StorageIdentityCurrent(owner);

            /// <summary>
            /// Callback-free H1 identity for the operation-owned storage phase.
            /// Full graph/capture proof is done at the post-unwind transition;
            /// every storage callback still checks the active Steam actor, live
            /// cohort, account folder, target, and exact Attempt identity.
            /// </summary>
            internal bool IsNativeBootstrapH1StorageIdentityCurrent(
                NativePayloadOwner owner)
            {
                try
                {
                    var identity = new NativeBootstrapH1StorageIdentitySnapshot(
                        this, owner);
                    return identity.IsCurrentFull(this);
                }
                catch (Exception) { return false; }
            }

            internal bool TryPublishNativeBootstrapH1(NativePayloadOwner owner)
            {
                if (Interlocked.CompareExchange(ref nativeH1PublicationStarted, 1, 0) != 0 ||
                    !IsNativeBootstrapH1Current(owner) ||
                    NativeBootstrapH1Receipt != null)
                    return Fail("the exact initial H1 publication was missing its pre-capture reservation or ran more than once");

                NativeBootstrapH1FreshProfileAdmission profile = null;
                NativeBootstrapH1CapturedStorageProof storageProof = null;
                string refusal = string.Empty;
                NativeBootstrapH1Publication.StageForTest("fresh profile admission");
                if (profiles == null ||
                    !IsNativeBootstrapH1ClaimCurrent(owner))
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the exact pre-quest format-18 profile did not satisfy fresh H1 admission"
                        : refusal);
                NativeBootstrapH1Publication.StageForTest(
                    "invoke fresh profile admission");
                if (!profiles.TryAdmitNativeBootstrapH1Profile(this, owner,
                        out profile, out refusal) || profile == null ||
                    !IsNativeBootstrapH1ClaimCurrent(owner) ||
                    !IsNativeBootstrapH1Current(owner))
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the exact pre-quest format-18 profile did not satisfy fresh H1 admission"
                        : refusal);

                NativePayloadCapture capture = NativePayloadCaptureSnapshot;
                if (capture == null || !ReferenceEquals(capture.Metadata,
                        NativePayloadMetadata) || capture.InitialFrame == null ||
                    !IsNativeInitialRootProfileCurrent(capture.RootProfile) ||
                    !ReferenceEquals(capture.H1PrivateProbeReceipt,
                        capture.RootProfile.H1PrivateProbeReceipt) ||
                    !IsNativeBootstrapH1ClaimCurrent(owner) ||
                    !IsNativeBootstrapH1Current(owner))
                    return Fail("the exact native frame, frozen slot descriptor, or serializer receipt changed before H1");

                ICheckpointPublicationFiles defaultFiles =
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                NativeBootstrapH1Publication.StageForTest("fresh profile admitted");
                if (!NativeBootstrapH1CapturedStorageProof.TryCreate(this, owner,
                        profile, out storageProof) || storageProof == null ||
                    !storageProof.EnterStorage())
                    return Fail("the admitted H1 byte-storage proof could not bind its exact frame, metadata, capsule, owner, and original storage tuple");

                // WP-11 S2: the H1 manifest carries the root-member digests of its exact frame.
                if (!NativeRootDigestProduction.TryReadRootDigestSet(storageProof.CopyInitialFrame(),
                        out CheckpointRootDigestSet rootDigests, out string digestRefusal))
                {
                    storageProof.ExitStorage();
                    return Fail("the H1 frame's root-member digests were refused: " + digestRefusal);
                }

                NativeBootstrapH1PublicationReceipt receipt = null;
                bool published;
                try
                {
                    published = NativeBootstrapH1Publication.TryPublish(
                        nativeH1Namespace, nativeH1Reservation,
                        storageProof.CopyInitialFrame(),
                        storageProof.InfoFormatVersion,
                        storageProof.CopyNativeInfo(), storageProof.SlotName,
                        storageProof.ProfileAdmission, this, owner,
                        storageProof.CopyAcceptedRoster(),
                        storageProof.HostSteamId, defaultFiles,
                        storageProof.IsCurrentForStorage,
                        storageProof.IsCurrentForStorage, rootDigests, out receipt, out refusal);
                }
                finally
                {
                    // The proof is scoped only to this one synchronous
                    // TryPublish interval. The returned snapshot may retain
                    // its callback, but it is now irrevocably full-fenced.
                    storageProof.ExitStorage();
                }

                if (!published || receipt == null)
                {
                    receipt?.Dispose();
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the exact fresh H1 transaction could not be published and reopened"
                        : refusal);
                }

                if (Interlocked.CompareExchange(ref nativeH1Receipt, receipt, null) != null)
                {
                    receipt.Dispose();
                    return Fail("the exact native bootstrap H1 receipt was installed more than once");
                }

                // Failure/retirement may reenter from the final storage
                // callback before the returned receipt can be attached. Keep
                // its immutable reference/anchor evidence but close its live
                // snapshot immediately if this Attempt already retired.
                if (Volatile.Read(ref retired) != 0)
                    receipt.Dispose();

                // Preserve exact durable evidence even if ownership is revoked
                // immediately after reopen. It is never gameplay authority, and
                // the retired Attempt cannot be revived from this receipt.
                if (!IsNativeBootstrapH1Current(owner) ||
                    !IsNativeBootstrapH1ClaimCurrent(owner))
                    return Fail("the native H1 owner changed after exact publication and reopen");

                // Intentionally retain the receipt and native success callback.
                // H1 is not H2, gameplay admission, a native slot write, or a
                // local active-world selection.
                GC.KeepAlive(originalLoaded);
                GC.KeepAlive(effectiveLoaded);
                GC.KeepAlive(menu);
                return true;
            }

            private bool IsNativeBootstrapH1ClaimCurrent(NativePayloadOwner owner)
            {
                try
                {
                    NativeBootstrapH1Namespace exactNamespace = nativeH1Namespace;
                    if (exactNamespace == null ||
                        !IsNativeBootstrapH1OwnerActiveForStorageCallback(owner))
                        return false;
                    var fencedFiles = new NativeBootstrapH1FencedFiles(
                        CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                        () => IsNativeBootstrapH1OwnerActiveForStorageCallback(owner));
                    return exactNamespace.IsExactClaim(fencedFiles) &&
                        IsNativeBootstrapH1OwnerActiveForStorageCallback(owner);
                }
                catch (Exception) { return false; }
            }

            private bool IsNativeBootstrapH1IngressCurrent()
            {
                try
                {
                    if (!IsCurrentBeforeAssignment ||
                        !IsNativeBoundaryPassiveCurrent ||
                        !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                        return false;
                    return nativeH1PayloadAdmission == null ||
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out _);
                }
                catch (Exception) { return false; }
            }

            internal bool TryInitializeNativeBootstrapH1PayloadAdmission(
                out string error)
            {
                error = "the exact H1 payload admission could not be established";
                if (nativeH1PayloadAdmission != null || nativeH1FreshSource != null)
                {
                    if (nativeH1PayloadAdmission != null &&
                        nativeH1FreshSource != null &&
                        IsNativeBootstrapH1PayloadAdmissionCurrent(
                            nativeH1PayloadAdmission, out error) &&
                        nativeH1FreshSource.IsStillCurrent())
                    {
                        error = string.Empty;
                        return true;
                    }
                    if (string.IsNullOrEmpty(error))
                        error = "the one exact H1 admission changed and cannot be silently re-resolved";
                    return false;
                }
                if (!IsCapturedIngressOwnerCurrent ||
                    session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL ||
                    session.LocalActorSteamId != session.HostSteamId ||
                    string.IsNullOrWhiteSpace(saveFolder) || origin == null ||
                    !origin.IsBoundTo(game, world, worldRoot) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                {
                    error = "the captured host Attempt, save folder, or origin changed before H1 graph admission";
                    return false;
                }

                NativeFreshPersonalStateSource freshSource = null;
                try
                {
                    if (!TryResolveNativePayloadH1Shapes(
                            out NativeCampaignBootstrapIngress.NativePayloadShapes
                                h1Shapes, out long generation,
                            out object snapshotIdentity, out error) ||
                        h1Shapes?.H1ConstructionBacking == null ||
                        !NativeBootstrapH1SerializerClosureAdmission.TryAdmit(
                            h1Shapes.H1ConstructionBacking,
                            out NativeBootstrapH1SerializerClosureReceipt closure,
                            out error) ||
                        !NativeCampaignBootstrapPatches
                            .TryPinInstalledNativeBootstrapH1PatchGraph(closure,
                                out string fingerprint, out string ownerId,
                                out error) ||
                        !NativeCampaignBootstrapPatches
                            .TryCreateNativeBootstrapH1ConstructionAdmission(
                                h1Shapes.H1ConstructionBacking, closure,
                                fingerprint, ownerId,
                                out NativeBootstrapH1ConstructionAdmissionReceipt
                                    construction, out error) ||
                        !NativeFreshPersonalStateProducer.TryCreate(
                            out freshSource, out error) || freshSource == null)
                        return false;

                    var payloadAdmission =
                        new NativeBootstrapH1PayloadAdmissionReceipt(h1Shapes,
                            generation, snapshotIdentity,
                            h1Shapes.H1ConstructionBacking, construction,
                            closure, fingerprint, ownerId);
                    if (!IsCapturedIngressOwnerCurrent ||
                        !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                        !IsNativeBootstrapH1PayloadAdmissionCurrent(
                            payloadAdmission, out error) ||
                        !freshSource.IsStillCurrent())
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "the exact host Attempt or owned H1 source changed during admission";
                        return false;
                    }

                    nativeH1FreshSource = freshSource;
                    freshSource = null;
                    nativeH1PayloadAdmission = payloadAdmission;
                    error = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    error = "H1 payload admission failed safely: " +
                        exception.GetType().Name;
                    return false;
                }
                finally { freshSource?.Dispose(); }
            }

            internal bool TryGetNativeBootstrapH1PayloadShapes(
                out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
                out long generation, out string error)
            {
                shapes = null;
                generation = 0L;
                error = string.Empty;
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
                if (admission == null ||
                    !IsNativeBootstrapH1PayloadAdmissionCurrent(admission,
                        out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the exact Attempt-bound H1 payload shape is unavailable";
                    return false;
                }
                shapes = admission.Shapes;
                generation = admission.ShapeCacheGeneration;
                error = string.Empty;
                return true;
            }

            internal bool IsNativeBootstrapH1BackingContentCurrent(
                NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                    exactEncodeEvidence, long exactGeneration, out string error)
            {
                error = "the owner-local H1 backing evidence or cache generation changed";
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
                if (admission == null || exactEncodeEvidence == null ||
                    !ReferenceEquals(admission.EncodeShapeEvidence,
                        exactEncodeEvidence) ||
                    admission.ShapeCacheGeneration != exactGeneration ||
                    !ReferenceEquals(admission.Shapes?.H1ConstructionBacking,
                        admission.ConstructionBacking) ||
                    !IsNativeBootstrapH1PayloadAdmissionCurrent(admission,
                        out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the owner-local H1 backing evidence or cache generation changed";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            private bool DistinctNativeH1Ids()
            {
                var ids = new HashSet<Guid>
                {
                    nativeH1StoreId, nativeH1CampaignId, nativeH1BootstrapId,
                    nativeH1OperationId, nativeH1StageId
                };
                return ids.Count == 5 && !ids.Contains(Guid.Empty);
            }
        }
    }
}
