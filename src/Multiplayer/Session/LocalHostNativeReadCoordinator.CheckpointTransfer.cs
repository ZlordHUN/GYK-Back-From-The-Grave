using System;
using System.IO;
using System.Threading;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The released world of a session that started a new game, as the
    /// campaign source of a running join. Such a session has no typed world:
    /// its live world is the released H2 of one campaign, whose selected store
    /// keeps that head until a running-join newcomer's enrollment continues it.
    /// Only the native bootstrap coordinator mints one; it carries no install,
    /// save or gameplay capability.
    /// </summary>
    internal interface IReleasedWorldRunningJoinSource
    {
        Guid CampaignId { get; }
        /// <summary>Callback-capable: the released world is still the session's live world.</summary>
        bool IsCurrent();
        /// <summary>Identity-only close after callback-capable checks.</summary>
        bool IsPassiveCurrent();
        bool TryGetStorage(out string catalogRoot, out Guid campaignId,
            out Guid storeId, out ulong selectionGeneration);
        bool HasSameSource(IReleasedWorldRunningJoinSource other);
    }

    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// Storage-only values copied from the actual promoted native-read
        /// receipt. Its private constructor keeps arbitrary roots/campaign/store
        /// values from becoming an export request.
        /// </summary>
        internal sealed class CheckpointTransferStorageTarget
        {
            private CheckpointTransferStorageTarget(string catalogRoot,
                Guid campaignId, Guid storeId, ulong selectionGeneration,
                ICheckpointPublicationFiles files)
            {
                CatalogRoot = catalogRoot;
                CampaignId = campaignId;
                StoreId = storeId;
                SelectionGeneration = selectionGeneration;
                Files = files;
            }

            internal string CatalogRoot { get; }
            internal Guid CampaignId { get; }
            internal Guid StoreId { get; }
            internal ulong SelectionGeneration { get; }
            internal ICheckpointPublicationFiles Files { get; }

            internal static bool TryCreateFromPromotedReceipt(
                CheckpointNativeMaterializationReadReceipt receipt,
                out CheckpointTransferStorageTarget target)
            {
                target = null;
                if (receipt == null || receipt.CampaignId == Guid.Empty ||
                    receipt.StoreId == Guid.Empty || receipt.SelectionGeneration == 0 ||
                    string.IsNullOrEmpty(receipt.CatalogRoot) || receipt.Files == null)
                    return false;
                target = new CheckpointTransferStorageTarget(receipt.CatalogRoot,
                    receipt.CampaignId, receipt.StoreId,
                    receipt.SelectionGeneration, receipt.Files);
                return true;
            }

            /// <summary>
            /// The released native bootstrap campaign's exact selected store,
            /// read from the coordinator-minted admission rather than from any
            /// caller-supplied root. The worker reads it through the plain
            /// auxiliary files; no bootstrap storage fence runs off the main
            /// thread.
            /// </summary>
            internal static bool TryCreateFromNativeBootstrap(
                INativeBootstrapCheckpointTransferAdmission admission,
                out CheckpointTransferStorageTarget target)
            {
                target = null;
                if (admission == null || admission.H2Reference == null ||
                    !admission.TryGetReleasedStorage(out string catalogRoot,
                        out Guid campaignId, out Guid storeId,
                        out ulong selectionGeneration) ||
                    string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                    campaignId != admission.H2Reference.CampaignId ||
                    storeId == Guid.Empty || selectionGeneration == 0)
                    return false;
                target = new CheckpointTransferStorageTarget(catalogRoot, campaignId,
                    storeId, selectionGeneration,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                return true;
            }

            /// <summary>
            /// The selected store of a released new-game world's campaign, read
            /// from the coordinator-minted source like the bootstrap target
            /// above. The worker serves that store's current head.
            /// </summary>
            internal static bool TryCreateFromReleasedWorld(
                IReleasedWorldRunningJoinSource source,
                out CheckpointTransferStorageTarget target)
            {
                target = null;
                if (source == null ||
                    !source.TryGetStorage(out string catalogRoot, out Guid campaignId,
                        out Guid storeId, out ulong selectionGeneration) ||
                    string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                    campaignId != source.CampaignId || storeId == Guid.Empty ||
                    selectionGeneration == 0)
                    return false;
                target = new CheckpointTransferStorageTarget(catalogRoot, campaignId,
                    storeId, selectionGeneration,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                return true;
            }
        }

        /// <summary>
        /// Worker-owned exact immutable checkpoint bytes. The object is content
        /// custody only and never a selected-store mutation or gameplay token.
        /// </summary>
        internal sealed class PinnedCheckpointTransferSource : IDisposable
        {
            private sealed class SharedSource
            {
                internal readonly object Gate = new object();
                internal CheckpointCommittedSnapshot Snapshot;
                internal readonly CheckpointCampaignIdentitySupportStore.ExportedSupport Support;
                internal readonly byte[] WitnessBytes;
                internal int References = 1;

                internal SharedSource(CheckpointCommittedSnapshot snapshot,
                    CheckpointCampaignIdentitySupportStore.ExportedSupport support,
                    byte[] witnessBytes)
                {
                    Snapshot = snapshot;
                    Support = support;
                    WitnessBytes = (byte[])witnessBytes.Clone();
                }
            }

            private readonly SharedSource shared;
            private int ownerReleased;

            private PinnedCheckpointTransferSource(
                CheckpointCommittedSnapshot ownedSnapshot,
                CheckpointCampaignIdentitySupportStore.ExportedSupport ownedSupport,
                byte[] ownedWitnessBytes)
            {
                shared = new SharedSource(ownedSnapshot, ownedSupport,
                    ownedWitnessBytes);
            }

            internal CampaignRevisionReference Reference
            {
                get { lock (shared.Gate) return IsOwnerLive() ? shared.Snapshot?.Reference : null; }
            }

            /// <summary>
            /// The exact admitted manifest this pinned source was opened from. It
            /// is immutable content custody; the caller still owns every authority
            /// check. Null once the owner is released.
            /// </summary>
            internal CheckpointManifest Manifest
            {
                get { lock (shared.Gate) return IsOwnerLive() ? shared.Snapshot?.Manifest : null; }
            }

            internal long ContainerLength
            {
                get { lock (shared.Gate) return IsOwnerLive() ? shared.Snapshot?.ContainerLength ?? 0 : 0; }
            }

            internal byte[] GetWitnessBytes()
            {
                lock (shared.Gate)
                    return IsOwnerLive() ? (byte[])shared.WitnessBytes.Clone() : null;
            }

            internal byte[] GetIdentitySupportBytes()
            {
                lock (shared.Gate)
                    return IsOwnerLive() ? shared.Support.GetEncodedBytes() : null;
            }

            internal byte[] GetIdentitySupportDigest()
            {
                lock (shared.Gate)
                    return IsOwnerLive() ? shared.Support.GetDigest() : null;
            }

            internal Stream OpenContainerRead()
            {
                lock (shared.Gate)
                {
                    if (!IsOwnerLive() || shared.Snapshot == null)
                        throw new ObjectDisposedException(nameof(PinnedCheckpointTransferSource));
                    return shared.Snapshot.OpenContainerRead();
                }
            }

            /// <summary>
            /// Retains the exact immutable snapshot for one worker-owned peer
            /// cursor. The returned lease has independent, idempotent release;
            /// retiring one peer cannot dispose another peer's stream source.
            /// </summary>
            internal bool TryRetain(out PinnedCheckpointTransferSourceRetention retention)
            {
                retention = null;
                lock (shared.Gate)
                {
                    if (!IsOwnerLive() || shared.Snapshot == null ||
                        shared.References <= 0 || shared.References == int.MaxValue)
                        return false;
                    return PinnedCheckpointTransferSourceRetention.TryCreateAndRetain(
                        this, out retention);
                }
            }

            private bool IsOwnerLive() => Volatile.Read(ref ownerReleased) == 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref ownerReleased, 1) != 0) return;
                ReleaseSharedReference(shared);
            }

            private static void ReleaseSharedReference(SharedSource source)
            {
                CheckpointCommittedSnapshot dispose = null;
                lock (source.Gate)
                {
                    if (source.References <= 0) return;
                    source.References--;
                    if (source.References == 0)
                    {
                        dispose = source.Snapshot;
                        source.Snapshot = null;
                    }
                }
                dispose?.Dispose();
            }

            internal sealed class PinnedCheckpointTransferSourceRetention : IDisposable
            {
                private SharedSource shared;

                private PinnedCheckpointTransferSourceRetention(SharedSource shared) =>
                    this.shared = shared;

                internal static bool TryCreateAndRetain(
                    PinnedCheckpointTransferSource owner,
                    out PinnedCheckpointTransferSourceRetention retention)
                {
                    retention = null;
                    if (owner == null) return false;
                    lock (owner.shared.Gate)
                    {
                        if (!owner.IsOwnerLive() || owner.shared.Snapshot == null ||
                            owner.shared.References <= 0 ||
                            owner.shared.References == int.MaxValue) return false;
                        owner.shared.References++;
                        retention = new PinnedCheckpointTransferSourceRetention(
                            owner.shared);
                        return true;
                    }
                }

                internal Stream OpenContainerRead()
                {
                    SharedSource current = Volatile.Read(ref shared);
                    if (current == null) throw new ObjectDisposedException(
                        nameof(PinnedCheckpointTransferSourceRetention));
                    lock (current.Gate)
                    {
                        if (!ReferenceEquals(Volatile.Read(ref shared), current) ||
                            current.Snapshot == null)
                            throw new ObjectDisposedException(
                                nameof(PinnedCheckpointTransferSourceRetention));
                        return current.Snapshot.OpenContainerRead();
                    }
                }

                public void Dispose()
                {
                    SharedSource current = Interlocked.Exchange(ref shared, null);
                    if (current != null) ReleaseSharedReference(current);
                }
            }

            internal static bool TryCreateFromVerifiedSnapshot(
                CheckpointCommittedSnapshot snapshot,
                CheckpointCampaignIdentitySupportStore.ExportedSupport support,
                byte[] witnessBytes, out PinnedCheckpointTransferSource source)
            {
                source = null;
                if (snapshot == null || snapshot.Reference == null || support == null ||
                    support.Reference == null ||
                    !snapshot.Reference.Equals(support.Reference) ||
                    witnessBytes == null || witnessBytes.Length == 0 ||
                    !CheckpointTransitionWitnessCodec.TryDecode(witnessBytes,
                        out CheckpointTransitionWitness witness, out _) ||
                    witness == null || !snapshot.Reference.Equals(witness.ChildReference))
                    return false;
                source = new PinnedCheckpointTransferSource(snapshot, support,
                    witnessBytes);
                return true;
            }
        }

        /// <summary>
        /// Main-thread admission owner retained while storage work is pending.
        /// It binds the operation back to the exact accepted request, the actual
        /// private native startup enrollment, and the original promoted typed
        /// source. It does not follow a new pair attempt or moving durable head.
        /// </summary>
        internal sealed class CheckpointTransferSourceAdmission
        {
            private readonly SteamP2PManager.AcceptedCheckpointTransferRequest request;
            private readonly CheckpointTransferAttemptSourceAdmission attemptLifetime;
            private readonly GameLoadSync loadSync;
            private readonly JoinerProfileManager enrollmentOwner;
            private readonly object startupReceipt;
            private readonly object enrollment;
            private readonly PostDecodeSource source;
            private readonly ActiveTypedWorldCustody activeWorld;
            private readonly TypedCheckpointCustody admittedHead;
            private readonly WorldGenerationNativeRoots roots;
            private readonly ActorOperationSessionBinding session;
            private readonly SteamP2PManager transport;
            private readonly ulong actorSteamId;
            private readonly ulong generationId;
            private readonly CheckpointNativeMaterializationReadSource nativeReadSource;
            private readonly CheckpointNativeMaterializationReadReceipt nativeReadReceipt;
            private readonly INativeBootstrapCheckpointTransferAdmission nativeBootstrap;
            private readonly IReleasedWorldRunningJoinSource releasedWorld;

            private CheckpointTransferSourceAdmission(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                IReleasedWorldRunningJoinSource capturedReleasedWorld,
                CheckpointTransferAttemptSourceAdmission capturedAttemptLifetime)
            {
                request = acceptedRequest;
                loadSync = capturedLoadSync;
                releasedWorld = capturedReleasedWorld;
                attemptLifetime = capturedAttemptLifetime;
            }

            private CheckpointTransferSourceAdmission(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                INativeBootstrapCheckpointTransferAdmission capturedNativeBootstrap,
                CheckpointTransferAttemptSourceAdmission capturedAttemptLifetime)
            {
                request = acceptedRequest;
                loadSync = capturedLoadSync;
                nativeBootstrap = capturedNativeBootstrap;
                attemptLifetime = capturedAttemptLifetime;
            }

            private CheckpointTransferSourceAdmission(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                JoinerProfileManager capturedEnrollmentOwner,
                object capturedStartupReceipt, object capturedEnrollment,
                PostDecodeSource capturedSource,
                ActiveTypedWorldCustody capturedActiveWorld,
                TypedCheckpointCustody capturedHead,
                WorldGenerationNativeRoots capturedRoots,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager capturedTransport, ulong capturedActorSteamId,
                ulong capturedGenerationId,
                CheckpointNativeMaterializationReadSource capturedNativeReadSource,
                CheckpointNativeMaterializationReadReceipt capturedNativeReadReceipt,
                CheckpointTransferAttemptSourceAdmission capturedAttemptLifetime)
            {
                request = acceptedRequest;
                loadSync = capturedLoadSync;
                enrollmentOwner = capturedEnrollmentOwner;
                startupReceipt = capturedStartupReceipt;
                enrollment = capturedEnrollment;
                source = capturedSource;
                activeWorld = capturedActiveWorld;
                admittedHead = capturedHead;
                roots = capturedRoots;
                session = capturedSession;
                transport = capturedTransport;
                actorSteamId = capturedActorSteamId;
                generationId = capturedGenerationId;
                nativeReadSource = capturedNativeReadSource;
                nativeReadReceipt = capturedNativeReadReceipt;
                attemptLifetime = capturedAttemptLifetime;
            }

            internal SteamP2PManager.AcceptedCheckpointTransferRequest Request => request;
            internal CheckpointNativeMaterializationReadReceipt NativeReadReceipt => nativeReadReceipt;
            internal CheckpointTransferAttemptSourceAdmission AttemptLifetime => attemptLifetime;

            internal bool IsCurrent()
            {
                if (nativeBootstrap != null)
                {
                    if (request == null || !request.IsCurrent() ||
                        !nativeBootstrap.IsAttemptCurrent()) return false;
                    return IsPassiveCurrent();
                }
                if (releasedWorld != null)
                {
                    if (request == null || !request.IsCurrent() ||
                        !releasedWorld.IsCurrent()) return false;
                    return IsPassiveCurrent();
                }
                if (request == null || !request.IsCurrent() ||
                    !ActiveCampaignEnrollmentCoordinator.IsCurrent(enrollment,
                        enrollmentOwner, startupReceipt) ||
                    !IsActiveCampaignEnrollmentSourceCurrent(activeWorld,
                        source.Decoded, admittedHead, roots, session, transport,
                        actorSteamId, generationId)) return false;
                return IsPassiveCurrent();
            }

            /// <summary>
            /// Final callback-free closure; it retains the original enrollment
            /// and source after Continue while rejecting true actor/world/session
            /// retirement and any exact request-row successor.
            /// </summary>
            internal bool IsPassiveCurrent()
            {
                if (nativeBootstrap != null)
                    return request != null && request.IsPassiveCurrent() &&
                        ReferenceEquals(request.NativeBootstrapAdmission,
                            nativeBootstrap) &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        nativeBootstrap.IsAttemptPassiveCurrent();
                if (releasedWorld != null)
                    return request != null && request.IsPassiveCurrent() &&
                        request.IsRunningJoin && request.NativeBootstrapAdmission == null &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        releasedWorld.IsPassiveCurrent();
                return request != null && request.IsPassiveCurrent() &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                        enrollment, enrollmentOwner, startupReceipt,
                        allowCompletedReceipt: true) &&
                    ReferenceEquals(activePostDecodeSource, source) &&
                    ReferenceEquals(ActiveTypedWorld, activeWorld) &&
                    ReferenceEquals(source?.TypedCheckpoint, admittedHead) &&
                    ReferenceEquals(source?.ActiveTypedWorldCustody, activeWorld) &&
                    ReferenceEquals(source?.NativeReadSource, nativeReadSource) &&
                    ReferenceEquals(nativeReadSource?.Receipt, nativeReadReceipt) &&
                    ReferenceEquals(activeWorld?.Source, source) &&
                    ReferenceEquals(activeWorld?.Head, admittedHead) &&
                    ReferenceEquals(activeWorld?.Roots, roots) &&
                    ReferenceEquals(activeWorld?.Transport, transport) &&
                    ReferenceEquals(activeWorld?.Session, session) &&
                    activeWorld?.GenerationId == generationId &&
                    IsActiveCampaignEnrollmentSourcePassiveCurrent(activeWorld,
                        source?.Decoded, admittedHead, roots, session, transport,
                        actorSteamId, generationId);
            }

            internal static bool TryCreateFromCapturedEnrollment(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                JoinerProfileManager capturedEnrollmentOwner,
                object capturedStartupReceipt, object capturedEnrollment,
                object capturedSourceObject,
                object capturedActiveWorldObject,
                TypedCheckpointCustody capturedHead,
                WorldGenerationNativeRoots capturedRoots,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager capturedTransport, ulong capturedActorSteamId,
                ulong capturedGenerationId,
                CheckpointNativeMaterializationReadSource capturedNativeReadSource,
                CheckpointNativeMaterializationReadReceipt capturedNativeReadReceipt,
                out CheckpointTransferSourceAdmission admission,
                CampaignRevisionReference expectedContinuation = null)
            {
                admission = null;
                PostDecodeSource capturedSource = capturedSourceObject as PostDecodeSource;
                ActiveTypedWorldCustody capturedActiveWorld =
                    capturedActiveWorldObject as ActiveTypedWorldCustody;
                if (acceptedRequest == null || capturedLoadSync == null ||
                    capturedEnrollmentOwner == null || capturedStartupReceipt == null ||
                    capturedEnrollment == null || capturedSource == null ||
                    capturedActiveWorld == null || capturedHead == null ||
                    capturedRoots == null || capturedSession == null ||
                    capturedTransport == null || capturedActorSteamId == 0 ||
                    capturedGenerationId == 0 || capturedNativeReadSource == null ||
                    capturedNativeReadReceipt == null)
                    return false;

                ReliableTransport reliable = capturedTransport.Reliable;
                if (reliable == null ||
                    !reliable.TryCaptureLocalNonceLifetime(out CSteamID transportLobby,
                        out ulong localNonce, out object localNonceLifetime) ||
                    transportLobby.m_SteamID != acceptedRequest.Attempt.LobbyId ||
                    localNonce == 0 || localNonceLifetime == null)
                    return false;

                if (!CheckpointTransferAttemptSourceAdmission
                        .TryCreateFromAcceptedRequest(acceptedRequest,
                            capturedLoadSync, capturedEnrollmentOwner,
                            capturedStartupReceipt, capturedEnrollment,
                            capturedSource, capturedActiveWorld, capturedHead,
                            capturedRoots, capturedSession, capturedTransport,
                            capturedActorSteamId, capturedGenerationId,
                            capturedNativeReadSource, capturedNativeReadReceipt,
                            reliable, transportLobby, localNonce,
                            localNonceLifetime,
                            out CheckpointTransferAttemptSourceAdmission attemptLifetime,
                            expectedContinuation))
                    return false;
                var candidate = new CheckpointTransferSourceAdmission(acceptedRequest,
                    capturedLoadSync, capturedEnrollmentOwner,
                    capturedStartupReceipt, capturedEnrollment, capturedSource,
                    capturedActiveWorld, capturedHead, capturedRoots,
                    capturedSession, capturedTransport, capturedActorSteamId,
                    capturedGenerationId, capturedNativeReadSource,
                    capturedNativeReadReceipt, attemptLifetime);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }

            /// <summary>
            /// The released native bootstrap host has no typed own-install: its
            /// source is the exact published H2 of the request's admitted
            /// entrant enrollment and released world.
            /// </summary>
            internal static bool TryCreateForNativeBootstrap(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                out CheckpointTransferSourceAdmission admission)
            {
                admission = null;
                INativeBootstrapCheckpointTransferAdmission nativeBootstrap =
                    acceptedRequest?.NativeBootstrapAdmission;
                SteamP2PManager capturedTransport = acceptedRequest?.Owner;
                ReliableTransport reliable = capturedTransport?.Reliable;
                if (nativeBootstrap == null || capturedLoadSync == null ||
                    reliable == null ||
                    !reliable.TryCaptureLocalNonceLifetime(out CSteamID transportLobby,
                        out ulong localNonce, out object localNonceLifetime) ||
                    transportLobby.m_SteamID != acceptedRequest.Attempt.LobbyId ||
                    localNonce == 0 || localNonceLifetime == null ||
                    !CheckpointTransferAttemptSourceAdmission
                        .TryCreateForNativeBootstrap(acceptedRequest, capturedLoadSync,
                            reliable, transportLobby, localNonce, localNonceLifetime,
                            out CheckpointTransferAttemptSourceAdmission attemptLifetime))
                    return false;
                var candidate = new CheckpointTransferSourceAdmission(acceptedRequest,
                    capturedLoadSync, nativeBootstrap, attemptLifetime);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }

            /// <summary>
            /// A running joiner of a session that started a new game: there is
            /// no typed own-install, and the source is the released world's
            /// campaign, its current head or exactly a newcomer's committed
            /// continuation.
            /// </summary>
            internal static bool TryCreateForReleasedWorld(
                SteamP2PManager.AcceptedCheckpointTransferRequest acceptedRequest,
                GameLoadSync capturedLoadSync,
                IReleasedWorldRunningJoinSource capturedReleasedWorld,
                CampaignRevisionReference expectedContinuation,
                out CheckpointTransferSourceAdmission admission)
            {
                admission = null;
                SteamP2PManager capturedTransport = acceptedRequest?.Owner;
                ReliableTransport reliable = capturedTransport?.Reliable;
                if (capturedReleasedWorld == null || capturedLoadSync == null ||
                    reliable == null || acceptedRequest.Attempt == null ||
                    !acceptedRequest.IsRunningJoin ||
                    acceptedRequest.NativeBootstrapAdmission != null ||
                    !reliable.TryCaptureLocalNonceLifetime(out CSteamID transportLobby,
                        out ulong localNonce, out object localNonceLifetime) ||
                    transportLobby.m_SteamID != acceptedRequest.Attempt.LobbyId ||
                    localNonce == 0 || localNonceLifetime == null ||
                    !CheckpointTransferAttemptSourceAdmission
                        .TryCreateForReleasedWorld(acceptedRequest, capturedLoadSync,
                            capturedReleasedWorld, reliable, transportLobby, localNonce,
                            localNonceLifetime, expectedContinuation,
                            out CheckpointTransferAttemptSourceAdmission attemptLifetime))
                    return false;
                var candidate = new CheckpointTransferSourceAdmission(acceptedRequest,
                    capturedLoadSync, capturedReleasedWorld, attemptLifetime);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }
        }

        /// <summary>
        /// Attempt-wide source lifetime. It is minted only while a genuine
        /// per-peer accepted request is current, but retains no request, peer,
        /// remote nonce, or transfer identifier. Every recipient keeps its own
        /// AcceptedCheckpointTransferRequest alongside this shared lifetime.
        /// </summary>
        internal sealed class CheckpointTransferAttemptSourceAdmission
        {
            private readonly WorldEntryLoadAttempt attempt;
            private readonly ActorOperationSessionBinding session;
            private readonly SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                acceptedAttemptAdmission;
            private readonly GameLoadSync loadSync;
            private readonly JoinerProfileManager enrollmentOwner;
            private readonly object startupReceipt;
            private readonly object enrollment;
            private readonly PostDecodeSource source;
            private readonly ActiveTypedWorldCustody activeWorld;
            private readonly TypedCheckpointCustody admittedHead;
            private readonly WorldGenerationNativeRoots roots;
            private readonly SteamP2PManager transport;
            private readonly ReliableTransport reliable;
            private readonly CSteamID transportLobby;
            private readonly ulong localNonce;
            private readonly object localNonceLifetime;
            private readonly ulong actorSteamId;
            private readonly ulong generationId;
            private readonly CheckpointNativeMaterializationReadSource nativeReadSource;
            private readonly CheckpointNativeMaterializationReadReceipt nativeReadReceipt;
            private readonly INativeBootstrapCheckpointTransferAdmission nativeBootstrap;
            private readonly IReleasedWorldRunningJoinSource releasedWorld;
            private readonly CampaignRevisionReference expectedContinuation;

            private CheckpointTransferAttemptSourceAdmission(
                WorldEntryLoadAttempt capturedAttempt,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                    capturedAcceptedAttemptAdmission,
                GameLoadSync capturedLoadSync, SteamP2PManager capturedTransport,
                ReliableTransport capturedReliable, CSteamID capturedTransportLobby,
                ulong capturedLocalNonce, object capturedLocalNonceLifetime,
                IReleasedWorldRunningJoinSource capturedReleasedWorld,
                CampaignRevisionReference capturedExpectedContinuation)
            {
                attempt = capturedAttempt;
                session = capturedSession;
                acceptedAttemptAdmission = capturedAcceptedAttemptAdmission;
                loadSync = capturedLoadSync;
                transport = capturedTransport;
                reliable = capturedReliable;
                transportLobby = capturedTransportLobby;
                localNonce = capturedLocalNonce;
                localNonceLifetime = capturedLocalNonceLifetime;
                actorSteamId = capturedSession.LocalActorSteamId;
                generationId = capturedAttempt.WorldGenerationId;
                releasedWorld = capturedReleasedWorld;
                expectedContinuation = capturedExpectedContinuation;
            }

            private CheckpointTransferAttemptSourceAdmission(
                WorldEntryLoadAttempt capturedAttempt,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                    capturedAcceptedAttemptAdmission,
                GameLoadSync capturedLoadSync, SteamP2PManager capturedTransport,
                ReliableTransport capturedReliable, CSteamID capturedTransportLobby,
                ulong capturedLocalNonce, object capturedLocalNonceLifetime,
                INativeBootstrapCheckpointTransferAdmission capturedNativeBootstrap)
            {
                attempt = capturedAttempt;
                session = capturedSession;
                acceptedAttemptAdmission = capturedAcceptedAttemptAdmission;
                loadSync = capturedLoadSync;
                transport = capturedTransport;
                reliable = capturedReliable;
                transportLobby = capturedTransportLobby;
                localNonce = capturedLocalNonce;
                localNonceLifetime = capturedLocalNonceLifetime;
                actorSteamId = capturedSession.LocalActorSteamId;
                generationId = capturedAttempt.WorldGenerationId;
                nativeBootstrap = capturedNativeBootstrap;
            }

            private CheckpointTransferAttemptSourceAdmission(
                WorldEntryLoadAttempt capturedAttempt,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                    capturedAcceptedAttemptAdmission,
                GameLoadSync capturedLoadSync,
                JoinerProfileManager capturedEnrollmentOwner,
                object capturedStartupReceipt, object capturedEnrollment,
                PostDecodeSource capturedSource,
                ActiveTypedWorldCustody capturedActiveWorld,
                TypedCheckpointCustody capturedHead,
                WorldGenerationNativeRoots capturedRoots,
                ActorOperationSessionBinding capturedWorldSession,
                SteamP2PManager capturedTransport,
                ulong capturedActorSteamId, ulong capturedGenerationId,
                CheckpointNativeMaterializationReadSource capturedNativeReadSource,
                CheckpointNativeMaterializationReadReceipt capturedNativeReadReceipt,
                ReliableTransport capturedReliable, CSteamID capturedTransportLobby,
                ulong capturedLocalNonce, object capturedLocalNonceLifetime,
                CampaignRevisionReference capturedExpectedContinuation)
            {
                attempt = capturedAttempt;
                session = capturedSession;
                acceptedAttemptAdmission = capturedAcceptedAttemptAdmission;
                loadSync = capturedLoadSync;
                expectedContinuation = capturedExpectedContinuation;
                enrollmentOwner = capturedEnrollmentOwner;
                startupReceipt = capturedStartupReceipt;
                enrollment = capturedEnrollment;
                source = capturedSource;
                activeWorld = capturedActiveWorld;
                admittedHead = capturedHead;
                roots = capturedRoots;
                transport = capturedTransport;
                actorSteamId = capturedActorSteamId;
                generationId = capturedGenerationId;
                nativeReadSource = capturedNativeReadSource;
                nativeReadReceipt = capturedNativeReadReceipt;
                reliable = capturedReliable;
                transportLobby = capturedTransportLobby;
                localNonce = capturedLocalNonce;
                localNonceLifetime = capturedLocalNonceLifetime;
            }

            internal static bool TryCreateFromAcceptedRequest(
                SteamP2PManager.AcceptedCheckpointTransferRequest request,
                GameLoadSync capturedLoadSync,
                JoinerProfileManager capturedEnrollmentOwner,
                object capturedStartupReceipt, object capturedEnrollment,
                object capturedSourceObject,
                object capturedActiveWorldObject,
                TypedCheckpointCustody capturedHead,
                WorldGenerationNativeRoots capturedRoots,
                ActorOperationSessionBinding capturedSession,
                SteamP2PManager capturedTransport,
                ulong capturedActorSteamId, ulong capturedGenerationId,
                CheckpointNativeMaterializationReadSource capturedNativeReadSource,
                CheckpointNativeMaterializationReadReceipt capturedNativeReadReceipt,
                ReliableTransport capturedReliable, CSteamID capturedTransportLobby,
                ulong capturedLocalNonce, object capturedLocalNonceLifetime,
                out CheckpointTransferAttemptSourceAdmission admission,
                CampaignRevisionReference expectedContinuation = null)
            {
                admission = null;
                PostDecodeSource capturedSource =
                    capturedSourceObject as PostDecodeSource;
                ActiveTypedWorldCustody capturedActiveWorld =
                    capturedActiveWorldObject as ActiveTypedWorldCustody;
                if (request == null || !request.IsCurrent() ||
                    !ReferenceEquals(request.Owner, capturedTransport) ||
                    !ReferenceEquals(request.Session, capturedSession) ||
                    request.Attempt == null || capturedSource == null ||
                    capturedActiveWorld == null || capturedReliable == null ||
                    !ReferenceEquals(capturedTransport.Reliable, capturedReliable) ||
                    capturedActorSteamId != capturedSession.LocalActorSteamId ||
                    capturedGenerationId != request.Attempt.WorldGenerationId ||
                    capturedTransportLobby.m_SteamID != request.Attempt.LobbyId ||
                    capturedLocalNonce == 0 || capturedLocalNonceLifetime == null ||
                    !capturedReliable.IsLocalNonceLifetimeCurrent(
                        capturedTransportLobby, capturedLocalNonce,
                        capturedLocalNonceLifetime) ||
                    (expectedContinuation != null &&
                     (!request.IsRunningJoin ||
                      expectedContinuation.CampaignId !=
                          capturedNativeReadReceipt?.CampaignId)))
                    return false;
                if (!request.TryCreateAttemptSourceAdmission(
                        out SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                            acceptedAttemptAdmission)) return false;
                var candidate = new CheckpointTransferAttemptSourceAdmission(
                    request.Attempt, request.Session, acceptedAttemptAdmission,
                    capturedLoadSync, capturedEnrollmentOwner,
                    capturedStartupReceipt, capturedEnrollment, capturedSource,
                    capturedActiveWorld, capturedHead, capturedRoots,
                    capturedSession, capturedTransport, capturedActorSteamId,
                    capturedGenerationId, capturedNativeReadSource,
                    capturedNativeReadReceipt, capturedReliable,
                    capturedTransportLobby, capturedLocalNonce,
                    capturedLocalNonceLifetime, expectedContinuation);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }

            internal static bool TryCreateForNativeBootstrap(
                SteamP2PManager.AcceptedCheckpointTransferRequest request,
                GameLoadSync capturedLoadSync, ReliableTransport capturedReliable,
                CSteamID capturedTransportLobby, ulong capturedLocalNonce,
                object capturedLocalNonceLifetime,
                out CheckpointTransferAttemptSourceAdmission admission)
            {
                admission = null;
                INativeBootstrapCheckpointTransferAdmission nativeBootstrap =
                    request?.NativeBootstrapAdmission;
                if (nativeBootstrap == null || !request.IsCurrent() ||
                    request.Attempt == null || !request.Attempt.IsNewGame ||
                    request.Session == null || capturedLoadSync == null ||
                    capturedReliable == null ||
                    !ReferenceEquals(request.Owner?.Reliable, capturedReliable) ||
                    request.Session.LocalActorSteamId != request.Session.HostSteamId ||
                    capturedTransportLobby.m_SteamID != request.Attempt.LobbyId ||
                    capturedLocalNonce == 0 || capturedLocalNonceLifetime == null ||
                    !capturedReliable.IsLocalNonceLifetimeCurrent(capturedTransportLobby,
                        capturedLocalNonce, capturedLocalNonceLifetime) ||
                    !request.TryCreateAttemptSourceAdmission(
                        out SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                            acceptedAttemptAdmission))
                    return false;
                var candidate = new CheckpointTransferAttemptSourceAdmission(
                    request.Attempt, request.Session, acceptedAttemptAdmission,
                    capturedLoadSync, request.Owner, capturedReliable,
                    capturedTransportLobby, capturedLocalNonce,
                    capturedLocalNonceLifetime, nativeBootstrap);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }

            internal static bool TryCreateForReleasedWorld(
                SteamP2PManager.AcceptedCheckpointTransferRequest request,
                GameLoadSync capturedLoadSync,
                IReleasedWorldRunningJoinSource capturedReleasedWorld,
                ReliableTransport capturedReliable, CSteamID capturedTransportLobby,
                ulong capturedLocalNonce, object capturedLocalNonceLifetime,
                CampaignRevisionReference expectedContinuation,
                out CheckpointTransferAttemptSourceAdmission admission)
            {
                admission = null;
                if (capturedReleasedWorld == null || request == null ||
                    !request.IsCurrent() || !request.IsRunningJoin ||
                    request.NativeBootstrapAdmission != null ||
                    request.Attempt == null || request.Attempt.IsNewGame ||
                    request.Session == null || capturedLoadSync == null ||
                    capturedReliable == null ||
                    !ReferenceEquals(request.Owner?.Reliable, capturedReliable) ||
                    request.Session.LocalActorSteamId != request.Session.HostSteamId ||
                    capturedTransportLobby.m_SteamID != request.Attempt.LobbyId ||
                    capturedLocalNonce == 0 || capturedLocalNonceLifetime == null ||
                    !capturedReliable.IsLocalNonceLifetimeCurrent(capturedTransportLobby,
                        capturedLocalNonce, capturedLocalNonceLifetime) ||
                    (expectedContinuation != null &&
                     expectedContinuation.CampaignId != capturedReleasedWorld.CampaignId) ||
                    !request.TryCreateAttemptSourceAdmission(
                        out SteamP2PManager.AcceptedCheckpointTransferAttemptAdmission
                            acceptedAttemptAdmission))
                    return false;
                var candidate = new CheckpointTransferAttemptSourceAdmission(
                    request.Attempt, request.Session, acceptedAttemptAdmission,
                    capturedLoadSync, request.Owner, capturedReliable,
                    capturedTransportLobby, capturedLocalNonce,
                    capturedLocalNonceLifetime, capturedReleasedWorld,
                    expectedContinuation);
                if (!candidate.IsPassiveCurrent()) return false;
                admission = candidate;
                return true;
            }

            internal WorldEntryLoadAttempt Attempt => attempt;
            internal ActorOperationSessionBinding Session => session;
            /// <summary>
            /// Non-null for a released native bootstrap source, whose worker
            /// must pin exactly this H2, and for a running-join newcomer (of a
            /// typed world or a released new-game world), whose worker must pin
            /// exactly its enrollment's continuation; never a later head.
            /// </summary>
            internal CampaignRevisionReference ExpectedReference =>
                nativeBootstrap?.H2Reference ?? expectedContinuation;

            internal bool HasSameAttemptSourceIdentity(
                CheckpointTransferAttemptSourceAdmission other)
            {
                if (other == null || (nativeBootstrap == null) !=
                        (other.nativeBootstrap == null) ||
                    (releasedWorld == null) != (other.releasedWorld == null))
                    return false;
                if (releasedWorld != null)
                    return ReferenceEquals(attempt, other.attempt) &&
                        ReferenceEquals(session, other.session) &&
                        acceptedAttemptAdmission.HasSameAttemptSourceIdentity(
                            other.acceptedAttemptAdmission) &&
                        ReferenceEquals(loadSync, other.loadSync) &&
                        ReferenceEquals(transport, other.transport) &&
                        ReferenceEquals(reliable, other.reliable) &&
                        transportLobby == other.transportLobby &&
                        localNonce == other.localNonce &&
                        ReferenceEquals(localNonceLifetime, other.localNonceLifetime) &&
                        actorSteamId == other.actorSteamId &&
                        generationId == other.generationId &&
                        releasedWorld.HasSameSource(other.releasedWorld) &&
                        (expectedContinuation == null
                            ? other.expectedContinuation == null
                            : expectedContinuation.Equals(other.expectedContinuation));
                if (nativeBootstrap != null)
                    return ReferenceEquals(attempt, other.attempt) &&
                        ReferenceEquals(session, other.session) &&
                        acceptedAttemptAdmission.HasSameAttemptSourceIdentity(
                            other.acceptedAttemptAdmission) &&
                        ReferenceEquals(loadSync, other.loadSync) &&
                        ReferenceEquals(transport, other.transport) &&
                        ReferenceEquals(reliable, other.reliable) &&
                        transportLobby == other.transportLobby &&
                        localNonce == other.localNonce &&
                        ReferenceEquals(localNonceLifetime, other.localNonceLifetime) &&
                        actorSteamId == other.actorSteamId &&
                        generationId == other.generationId &&
                        nativeBootstrap.HasSameAttemptSource(other.nativeBootstrap);
                return other != null && ReferenceEquals(attempt, other.attempt) &&
                    ReferenceEquals(session, other.session) &&
                    acceptedAttemptAdmission.HasSameAttemptSourceIdentity(
                        other.acceptedAttemptAdmission) &&
                    ReferenceEquals(loadSync, other.loadSync) &&
                    ReferenceEquals(enrollmentOwner, other.enrollmentOwner) &&
                    ReferenceEquals(startupReceipt, other.startupReceipt) &&
                    ReferenceEquals(enrollment, other.enrollment) &&
                    ReferenceEquals(source, other.source) &&
                    ReferenceEquals(activeWorld, other.activeWorld) &&
                    ReferenceEquals(admittedHead, other.admittedHead) &&
                    ReferenceEquals(roots, other.roots) &&
                    ReferenceEquals(transport, other.transport) &&
                    ReferenceEquals(reliable, other.reliable) &&
                    transportLobby == other.transportLobby &&
                    localNonce == other.localNonce &&
                    ReferenceEquals(localNonceLifetime, other.localNonceLifetime) &&
                    actorSteamId == other.actorSteamId &&
                    generationId == other.generationId &&
                    ReferenceEquals(nativeReadSource, other.nativeReadSource) &&
                    ReferenceEquals(nativeReadReceipt, other.nativeReadReceipt) &&
                    (expectedContinuation == null
                        ? other.expectedContinuation == null
                        : expectedContinuation.Equals(other.expectedContinuation));
            }

            internal bool IsCurrent()
            {
                if (nativeBootstrap != null)
                {
                    if (transport == null || acceptedAttemptAdmission == null ||
                        !acceptedAttemptAdmission.IsCurrent() ||
                        !nativeBootstrap.IsAttemptCurrent()) return false;
                    return IsPassiveCurrent();
                }
                if (releasedWorld != null)
                {
                    if (transport == null || acceptedAttemptAdmission == null ||
                        !acceptedAttemptAdmission.IsCurrent() ||
                        !releasedWorld.IsCurrent()) return false;
                    return IsPassiveCurrent();
                }
                if (transport == null || acceptedAttemptAdmission == null ||
                    !acceptedAttemptAdmission.IsCurrent() ||
                    !ActiveCampaignEnrollmentCoordinator.IsCurrent(enrollment,
                        enrollmentOwner, startupReceipt) ||
                    !IsActiveCampaignEnrollmentSourceCurrent(activeWorld,
                        source?.Decoded, admittedHead, roots, session, transport,
                        actorSteamId, generationId)) return false;
                return IsPassiveCurrent();
            }

            internal bool IsPassiveCurrent()
            {
                if (nativeBootstrap != null)
                    return attempt != null && session != null &&
                        acceptedAttemptAdmission != null && loadSync != null &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        ReferenceEquals(transport, SteamP2PManager.Instance) &&
                        acceptedAttemptAdmission.IsPassiveCurrent() &&
                        reliable != null && ReferenceEquals(transport.Reliable, reliable) &&
                        reliable.IsLocalNonceLifetimeCurrent(transportLobby,
                            localNonce, localNonceLifetime) &&
                        attempt.IsNewGame && session.LocalActorSteamId == actorSteamId &&
                        session.HostSteamId == actorSteamId &&
                        attempt.WorldGenerationId == generationId &&
                        nativeBootstrap.IsAttemptPassiveCurrent();
                if (releasedWorld != null)
                    return attempt != null && session != null &&
                        acceptedAttemptAdmission != null && loadSync != null &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        ReferenceEquals(transport, SteamP2PManager.Instance) &&
                        acceptedAttemptAdmission.IsPassiveCurrent() &&
                        reliable != null && ReferenceEquals(transport.Reliable, reliable) &&
                        reliable.IsLocalNonceLifetimeCurrent(transportLobby,
                            localNonce, localNonceLifetime) &&
                        !attempt.IsNewGame && session.LocalActorSteamId == actorSteamId &&
                        session.HostSteamId == actorSteamId &&
                        attempt.WorldGenerationId == generationId &&
                        releasedWorld.IsPassiveCurrent();
                return attempt != null && session != null &&
                    acceptedAttemptAdmission != null && loadSync != null &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    ReferenceEquals(transport, SteamP2PManager.Instance) &&
                    acceptedAttemptAdmission.IsPassiveCurrent() &&
                    reliable != null && ReferenceEquals(transport.Reliable, reliable) &&
                    reliable.IsLocalNonceLifetimeCurrent(transportLobby,
                        localNonce, localNonceLifetime) &&
                    ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                        enrollment, enrollmentOwner, startupReceipt,
                        allowCompletedReceipt: true) &&
                    ReferenceEquals(activePostDecodeSource, source) &&
                    ReferenceEquals(ActiveTypedWorld, activeWorld) &&
                    ReferenceEquals(source?.TypedCheckpoint, admittedHead) &&
                    ReferenceEquals(source?.ActiveTypedWorldCustody, activeWorld) &&
                    ReferenceEquals(source?.NativeReadSource, nativeReadSource) &&
                    ReferenceEquals(nativeReadSource?.Receipt, nativeReadReceipt) &&
                    ReferenceEquals(activeWorld?.Source, source) &&
                    ReferenceEquals(activeWorld?.Head, admittedHead) &&
                    ReferenceEquals(activeWorld?.Roots, roots) &&
                    ReferenceEquals(activeWorld?.Transport, transport) &&
                    ReferenceEquals(activeWorld?.Session, session) &&
                    activeWorld?.GenerationId == generationId &&
                    session.LocalActorSteamId == actorSteamId &&
                    attempt.WorldGenerationId == generationId &&
                    IsActiveCampaignEnrollmentSourcePassiveCurrent(activeWorld,
                        source?.Decoded, admittedHead, roots, session, transport,
                        actorSteamId, generationId);
            }
        }

        /// <summary>What the running-join newcomer route decided for one typed source request.</summary>
        internal enum RunningJoinSourceDecision
        {
            /// <summary>The joiner has a keeper, or could not be checked: serve the current head.</summary>
            ServeCurrentHead,
            /// <summary>Serve exactly the joiner's committed enrollment continuation.</summary>
            ServeExactContinuation,
            /// <summary>No source yet: the joiner is being enrolled, waits, or was refused.</summary>
            NoSourceYet
        }

        /// <summary>
        /// Implemented by the running-join newcomer route; without it every
        /// running joiner is served the current head.
        /// </summary>
        static partial void DecideRunningJoinSource(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            ref RunningJoinSourceDecision decision,
            ref CampaignRevisionReference expectedContinuation);

        /// <summary>
        /// The typed world a host serves its campaign from: the promoted world
        /// of this exact session, transport and world generation, read from a
        /// selected receipt of <paramref name="campaignId"/>. Passive: it reads
        /// only retained custody identities and calls nothing.
        /// </summary>
        private static bool TryCaptureActiveTypedWorldSource(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            ulong generationId, Guid campaignId, out PostDecodeSource source,
            out ActiveTypedWorldCustody activeWorld, out TypedCheckpointCustody admittedHead,
            out CheckpointNativeMaterializationReadSource nativeReadSource,
            out CheckpointNativeMaterializationReadReceipt nativeReadReceipt,
            out WorldGenerationNativeRoots roots)
        {
            source = activePostDecodeSource;
            activeWorld = ActiveTypedWorld;
            admittedHead = source?.TypedCheckpoint;
            nativeReadSource = source?.NativeReadSource;
            nativeReadReceipt = nativeReadSource?.Receipt;
            roots = activeWorld?.Roots;
            return session != null && transport != null && generationId != 0UL &&
                campaignId != Guid.Empty &&
                source != null && activeWorld != null && admittedHead != null &&
                nativeReadSource != null && nativeReadReceipt != null && roots != null &&
                ReferenceEquals(source.ActiveTypedWorldCustody, activeWorld) &&
                ReferenceEquals(activeWorld.Source, source) &&
                ReferenceEquals(activeWorld.Head, admittedHead) &&
                ReferenceEquals(activeWorld.Transport, transport) &&
                ReferenceEquals(activeWorld.Session, session) &&
                activeWorld.GenerationId == generationId &&
                source.Attempt?.WorldGenerationId == generationId &&
                nativeReadReceipt.CampaignId == campaignId &&
                nativeReadReceipt.StoreId != Guid.Empty &&
                nativeReadReceipt.SelectionGeneration != 0 &&
                !string.IsNullOrEmpty(nativeReadReceipt.CatalogRoot) &&
                nativeReadReceipt.Files != null;
        }

        /// <summary>
        /// Implemented with the native bootstrap host: the released new-game
        /// world of exactly this session, transport, world generation and
        /// campaign, while it is still the live world. Suites that link this
        /// file without it have no such source, so a session that started a
        /// new game cannot serve its campaign slot to a running joiner.
        /// </summary>
        static partial void TryCaptureReleasedWorldRunningJoinSource(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            ulong generationId, Guid campaignId,
            ref IReleasedWorldRunningJoinSource source);

        private static bool TryCaptureReleasedWorldSource(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            ulong generationId, Guid campaignId,
            out IReleasedWorldRunningJoinSource source)
        {
            source = null;
            if (session == null || transport == null || generationId == 0UL ||
                campaignId == Guid.Empty)
                return false;
            IReleasedWorldRunningJoinSource captured = null;
            TryCaptureReleasedWorldRunningJoinSource(session, transport, generationId,
                campaignId, ref captured);
            if (captured == null || captured.CampaignId != campaignId ||
                !captured.IsPassiveCurrent())
                return false;
            source = captured;
            return true;
        }

        /// <summary>
        /// Whether a running joiner of this host session could ever be served
        /// <paramref name="slot"/>. A campaign slot is served from the host's
        /// typed world of that campaign for this exact session, transport and
        /// world generation, or, in a session that started a new game, from
        /// its released world of that campaign while that is still the live
        /// world. A reserved name that is no valid campaign slot is served by
        /// no route; any other slot keeps its own route. Passive, like the
        /// first checks of the source admission it anticipates.
        /// </summary>
        internal static bool CanServeRunningJoinFromSlot(ActorOperationSessionBinding session,
            SteamP2PManager transport, ulong generationId, string slot)
        {
            switch (SteamP2PManager.ClassifyCheckpointSlot(slot))
            {
                case SteamP2PManager.CheckpointSlotMarker.Legacy:
                    return true;
                case SteamP2PManager.CheckpointSlotMarker.Modern:
                    return SteamP2PManager.TryGetCheckpointCampaignId(slot, out Guid campaignId) &&
                        (TryCaptureActiveTypedWorldSource(session, transport, generationId,
                             campaignId, out _, out _, out _, out _, out _, out _) ||
                         TryCaptureReleasedWorldSource(session, transport, generationId,
                             campaignId, out _));
                default:
                    return false;
            }
        }

        /// <summary>
        /// Captures a closed storage target from an actual accepted host request
        /// and promoted own-install enrollment. The admitted H is retained only
        /// as source provenance; no latest-head or file access occurs here.
        /// </summary>
        internal static bool TryCaptureCheckpointTransferSourceAdmission(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            out CheckpointTransferSourceAdmission admission,
            out CheckpointTransferStorageTarget storageTarget)
        {
            admission = null;
            storageTarget = null;
            if (request == null || !request.IsCurrent()) return false;
            if (request.NativeBootstrapAdmission != null)
                return TryCaptureNativeBootstrapCheckpointTransferSourceAdmission(
                    request, out admission, out storageTarget);

            ActorOperationSessionBinding session = request.Session;
            WorldEntryLoadAttempt attempt = request.Attempt;
            GameLoadSync loadSync = GameLoadSync.Instance;
            if (session?.Role != ActorOperationSessionRole.Host || attempt == null ||
                attempt.IsNewGame || attempt.WorldGenerationId == 0 ||
                session.LocalActorSteamId != session.HostSteamId ||
                !attempt.Contains(request.Peer.m_SteamID) || loadSync == null ||
                !ReferenceEquals(GameLoadSync.Instance, loadSync)) return false;

            if (!SteamP2PManager.TryGetCheckpointCampaignId(attempt.SaveSlotName,
                    out Guid expectedCampaignId)) return false;
            // A session that started a new game has no typed world: its running
            // joiner is served the released world's campaign instead.
            if (request.IsRunningJoin &&
                TryCaptureReleasedWorldSource(session, request.Owner,
                    attempt.WorldGenerationId, expectedCampaignId,
                    out IReleasedWorldRunningJoinSource releasedWorld))
                return TryCaptureReleasedWorldCheckpointTransferSourceAdmission(request,
                    loadSync, releasedWorld, out admission, out storageTarget);
            if (!loadSync.TryGetActiveNativeStartupEnrollmentForCheckpointTransfer(
                    out JoinerProfileManager enrollmentOwner,
                    out object startupReceipt, out object enrollment)) return false;

            SteamP2PManager transport = request.Owner;
            ulong actorSteamId = session.LocalActorSteamId;
            ulong generationId = attempt.WorldGenerationId;
            if (!TryCaptureActiveTypedWorldSource(session, transport, generationId,
                    expectedCampaignId, out PostDecodeSource source,
                    out ActiveTypedWorldCustody activeWorld,
                    out TypedCheckpointCustody admittedHead,
                    out CheckpointNativeMaterializationReadSource nativeReadSource,
                    out CheckpointNativeMaterializationReadReceipt nativeReadReceipt,
                    out WorldGenerationNativeRoots roots))
                return false;

            // A running joiner without a keeper in the campaign is enrolled
            // first: until its continuation is committed there is no source,
            // and then the worker must pin exactly that continuation.
            CampaignRevisionReference expectedContinuation = null;
            if (request.IsRunningJoin)
            {
                RunningJoinSourceDecision decision = RunningJoinSourceDecision.ServeCurrentHead;
                DecideRunningJoinSource(request, ref decision, ref expectedContinuation);
                if (decision == RunningJoinSourceDecision.NoSourceYet ||
                    (decision == RunningJoinSourceDecision.ServeExactContinuation) !=
                        (expectedContinuation != null) ||
                    !request.IsCurrent())
                    return false;
            }

            if (!CheckpointTransferSourceAdmission.TryCreateFromCapturedEnrollment(
                    request, loadSync, enrollmentOwner, startupReceipt, enrollment,
                    source, activeWorld, admittedHead, roots, session, transport,
                    actorSteamId, generationId, nativeReadSource, nativeReadReceipt,
                    out CheckpointTransferSourceAdmission candidate,
                    expectedContinuation)) return false;

            // Finish callback-capable Steam/session checks, then use only exact
            // passive facts. The receipt's original H is not compared with or
            // substituted for the worker's future current head.
            if (!IsActiveCampaignEnrollmentSourceCurrent(activeWorld,
                    source.Decoded, admittedHead, roots, session, transport,
                    actorSteamId, generationId) ||
                !candidate.IsPassiveCurrent()) return false;

            admission = candidate;
            return CheckpointTransferStorageTarget.TryCreateFromPromotedReceipt(
                nativeReadReceipt, out storageTarget);
        }

        /// <summary>
        /// Source admission for a running joiner of a session that started a
        /// new game. The newcomer route decides first, exactly as for a typed
        /// world: a joiner with a keeper is served the campaign's current head
        /// (its character as last saved; before the first save, as the game
        /// began), a newcomer only its committed continuation.
        /// </summary>
        private static bool TryCaptureReleasedWorldCheckpointTransferSourceAdmission(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            GameLoadSync loadSync, IReleasedWorldRunningJoinSource releasedWorld,
            out CheckpointTransferSourceAdmission admission,
            out CheckpointTransferStorageTarget storageTarget)
        {
            admission = null;
            storageTarget = null;
            CampaignRevisionReference expectedContinuation = null;
            RunningJoinSourceDecision decision = RunningJoinSourceDecision.ServeCurrentHead;
            DecideRunningJoinSource(request, ref decision, ref expectedContinuation);
            if (decision == RunningJoinSourceDecision.NoSourceYet ||
                (decision == RunningJoinSourceDecision.ServeExactContinuation) !=
                    (expectedContinuation != null) ||
                (expectedContinuation != null &&
                 expectedContinuation.CampaignId != releasedWorld.CampaignId) ||
                !request.IsCurrent() || !releasedWorld.IsCurrent() ||
                !CheckpointTransferStorageTarget.TryCreateFromReleasedWorld(releasedWorld,
                    out CheckpointTransferStorageTarget target) ||
                !CheckpointTransferSourceAdmission.TryCreateForReleasedWorld(request,
                    loadSync, releasedWorld, expectedContinuation,
                    out CheckpointTransferSourceAdmission candidate) ||
                !request.IsPassiveCurrent() || !releasedWorld.IsPassiveCurrent() ||
                !candidate.IsPassiveCurrent())
                return false;
            admission = candidate;
            storageTarget = target;
            NoteReleasedWorldRunningJoinServed(request, expectedContinuation != null);
            return true;
        }

        /// <summary>
        /// Implemented with the released-world source: tells the host, once per
        /// running-join attempt, what that joiner is served. Suites that link
        /// this file without it say nothing.
        /// </summary>
        static partial void NoteReleasedWorldRunningJoinServed(
            SteamP2PManager.AcceptedCheckpointTransferRequest request, bool newcomer);

        /// <summary>
        /// Source admission for an admitted entrant of a released native
        /// bootstrap attempt. It requires the released world for the exact
        /// attempt; a request that arrives before the release keeps its row
        /// and is retried by the host pump within the source-admission wait.
        /// </summary>
        private static bool TryCaptureNativeBootstrapCheckpointTransferSourceAdmission(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            out CheckpointTransferSourceAdmission admission,
            out CheckpointTransferStorageTarget storageTarget)
        {
            admission = null;
            storageTarget = null;
            INativeBootstrapCheckpointTransferAdmission nativeBootstrap =
                request.NativeBootstrapAdmission;
            ActorOperationSessionBinding session = request.Session;
            WorldEntryLoadAttempt attempt = request.Attempt;
            GameLoadSync loadSync = GameLoadSync.Instance;
            if (nativeBootstrap == null ||
                session?.Role != ActorOperationSessionRole.Host || attempt == null ||
                !attempt.IsNewGame || attempt.WorldGenerationId == 0 ||
                session.LocalActorSteamId != session.HostSteamId ||
                !attempt.Contains(request.Peer.m_SteamID) || loadSync == null ||
                !nativeBootstrap.IsAttemptCurrent() ||
                !CheckpointTransferStorageTarget.TryCreateFromNativeBootstrap(
                    nativeBootstrap, out CheckpointTransferStorageTarget target) ||
                !CheckpointTransferSourceAdmission.TryCreateForNativeBootstrap(request,
                    loadSync, out CheckpointTransferSourceAdmission candidate) ||
                !request.IsPassiveCurrent() || !candidate.IsPassiveCurrent())
                return false;
            admission = candidate;
            storageTarget = target;
            return true;
        }

        /// <summary>
        /// Worker-only fresh selected-head capture. A Continue before this call
        /// may advance H within the same selected StoreId/generation; any store
        /// switch refuses. The returned open snapshot remains pinned after the
        /// lease is released, so a later Continue cannot substitute its bytes.
        /// </summary>
        internal static bool TryCapturePinnedCheckpointTransferSource(
            CheckpointTransferStorageTarget target,
            out PinnedCheckpointTransferSource pinnedSource,
            out ActiveCampaignSelectionFailure selectionFailure,
            out CheckpointCampaignIdentitySupportFailure supportFailure)
        {
            pinnedSource = null;
            selectionFailure = ActiveCampaignSelectionFailure.InvalidRoot;
            supportFailure = CheckpointCampaignIdentitySupportFailure.InvalidReference;
            if (target == null || target.Files == null ||
                string.IsNullOrEmpty(target.CatalogRoot) || target.CampaignId == Guid.Empty ||
                target.StoreId == Guid.Empty || target.SelectionGeneration == 0)
                return false;

            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreLease(
                    target.CatalogRoot, target.CampaignId, target.Files,
                    out ActiveCheckpointStoreLease selected, out selectionFailure))
                return false;
            if (selected == null || selected.StoreId != target.StoreId ||
                selected.SelectionGeneration != target.SelectionGeneration ||
                selected.CurrentHead == null)
            {
                selectionFailure = ActiveCampaignSelectionFailure.GenerationConflict;
                return false;
            }

            if (!ActiveCampaignSelectionStore.TryAcquireCurrentStoreMutationLease(
                    target.CatalogRoot, target.CampaignId,
                    target.SelectionGeneration, target.StoreId, selected.CurrentHead,
                    target.Files, out ActiveCampaignSelectionMutationLease lease,
                    out selectionFailure) || lease == null)
                return false;

            CheckpointCommittedSnapshot snapshot = null;
            PinnedCheckpointTransferSource candidateSource = null;
            try
            {
                using (lease)
                {
                    if (!lease.TryOpenCurrentSnapshot(out snapshot) || snapshot == null ||
                        snapshot.Reference == null ||
                        !snapshot.Reference.Equals(lease.CurrentHead) ||
                        snapshot.TransitionWitness == null ||
                        !snapshot.TransitionWitness.ChildReference.Equals(snapshot.Reference) ||
                        !CheckpointTransitionWitnessCodec.TryEncode(
                            snapshot.TransitionWitness, out byte[] witnessBytes, out _))
                        return false;

                    if (!CheckpointCampaignIdentitySupportStore
                            .TryExportUnderHeldSelectionLease(lease, snapshot.Reference,
                                out CheckpointCampaignIdentitySupportStore.ExportedSupport support,
                                out supportFailure) || support == null ||
                        support.Reference == null || !support.Reference.Equals(snapshot.Reference) ||
                        !lease.IsCurrent() || !lease.IsLeaseCustodyCurrent())
                        return false;

                    if (!PinnedCheckpointTransferSource.TryCreateFromVerifiedSnapshot(
                            snapshot, support, witnessBytes, out candidateSource))
                    {
                        supportFailure = CheckpointCampaignIdentitySupportFailure.InvalidReference;
                        return false;
                    }
                    snapshot = null;
                }

                // Do not publish ownership to the caller until lease disposal
                // has also completed successfully. If Dispose throws, finally
                // still owns and closes the exact candidate snapshot.
                pinnedSource = candidateSource;
                candidateSource = null;
                selectionFailure = ActiveCampaignSelectionFailure.None;
                supportFailure = CheckpointCampaignIdentitySupportFailure.None;
                return true;
            }
            catch (Exception)
            {
                selectionFailure = ActiveCampaignSelectionFailure.StorageFailure;
                supportFailure = CheckpointCampaignIdentitySupportFailure.StorageFailure;
                return false;
            }
            finally
            {
                candidateSource?.Dispose();
                snapshot?.Dispose();
            }
        }
    }
}
