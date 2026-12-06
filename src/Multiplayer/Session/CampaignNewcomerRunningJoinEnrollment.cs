using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;
using Decision = GraveyardKeeperCoop.Multiplayer.CampaignNewcomerRunningJoinDecisions.Decision;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host side of the never-enrolled route for a player who joins a running
    /// typed session. The running join is accepted as usual; the joiner's
    /// first checkpoint request then decides how its source is served.
    /// <list type="number">
    /// <item>Detect: once no host checkpoint source is being prepared, the
    /// session slot's current receipt names the selected campaign head. With
    /// the roster {host, joiner}, the newcomer facts minted from that committed
    /// head say whether the joiner already has a keeper. A joiner that has
    /// one, or one that cannot be checked, is served the current head as
    /// before.</item>
    /// <item>Enroll: an opcode-127 newcomer enrollment for the joiner alone,
    /// bound to the running-join attempt's exact tuple and the keeper's-house
    /// start point the facts froze. The upload is admitted by byte-equal
    /// re-derivation from this host's live fresh recipe at that point.</item>
    /// <item>Publish: once no host checkpoint source is being prepared, the
    /// next continuation is committed, announced at once, and the session slot
    /// is re-materialized and its receipt swapped under a post-commit fence.
    /// Incumbents are carried verbatim and the host is re-framed with
    /// unchanged content.</item>
    /// <item>Serve: the joiner's source admission then pins exactly the
    /// committed continuation; a head that moved past it is refused, never
    /// substituted.</item>
    /// </list>
    /// One enrollment runs at a time. It holds its slot until the joiner's
    /// source has pinned the continuation or the join has ended, so a second
    /// newcomer always enrolls on the newer head. The joiner is refused only
    /// while nothing is committed; an uncertain commit refuses the transfer
    /// without an enrollment refusal. The pre-commit owner fence fails as soon
    /// as the running game, the session slot, the accepted join, the lobby or
    /// the session changes. The decisions and the slot are kept by
    /// <see cref="CampaignNewcomerRunningJoinDecisions"/>.
    /// </summary>
    internal sealed partial class CampaignNewcomerRunningJoinEnrollment
    {
        // Each running-join enrollment fits well inside the accepted join's
        // 180-second window and the joiner's 180-second wait for an offer.
        internal const double EnrollmentDeadlineSeconds = 60.0;
        internal const double PublicationDeadlineSeconds = 30.0;

        private static CampaignNewcomerRunningJoinDecisions Decisions =>
            CampaignNewcomerRunningJoinDecisions.Shared;

        private readonly SteamP2PManager.AcceptedCheckpointTransferRequest request;
        private readonly SteamP2PManager transport;
        private readonly SteamLobbyManager lobby;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly ulong peer;
        private readonly MainGame game;
        private readonly SaveSlotData slot;
        private readonly string nativeSaveFolder;
        private readonly CheckpointNativeMaterializationReadReceipt baseSlot;
        private readonly CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts;
        private readonly JoinerProfileManager profiles;
        private NativeFreshPersonalStateSource freshSource;
        private NativeFreshPersonalRecipe recipe;
        private NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment;
        private CheckpointPublicationReservation reservation;
        private CampaignRevisionReference committed;
        private string refusalReason;
        private int finished;
        private int publicationWaiting;

        private CampaignNewcomerRunningJoinEnrollment(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            SteamLobbyManager lobby, MainGame game, SaveSlotData slot,
            string nativeSaveFolder, CheckpointNativeMaterializationReadReceipt baseSlot,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            JoinerProfileManager profiles)
        {
            this.request = request;
            transport = request.Owner;
            this.lobby = lobby;
            session = request.Session;
            attempt = request.Attempt;
            peer = request.Peer.m_SteamID;
            this.game = game;
            this.slot = slot;
            this.nativeSaveFolder = nativeSaveFolder;
            this.baseSlot = baseSlot;
            this.facts = facts;
            this.profiles = profiles;
        }

        /// <summary>
        /// Called by the typed source admission for a running-join request.
        /// <paramref name="expectedReference"/> is set only for
        /// <see cref="Decision.Ready"/>: the worker must pin exactly it.
        /// </summary>
        internal static Decision Consult(SteamP2PManager.AcceptedCheckpointTransferRequest request,
            out CampaignRevisionReference expectedReference)
        {
            expectedReference = null;
            try
            {
                if (request == null || !request.IsRunningJoin || request.Owner == null ||
                    request.Attempt == null || request.Session == null ||
                    request.Peer == CSteamID.Nil)
                    return Decision.NotNewcomer;
                return Decisions.Consult(request.Peer.m_SteamID, request.Attempt,
                    request.Session, request.Owner.HasPendingHostCheckpointSourcePreparation,
                    () => DetectAndBegin(request), out expectedReference);
            }
            catch (Exception exception)
            {
                expectedReference = null;
                Log("the newcomer check failed safely, serving the campaign as usual: " +
                    exception.GetType().Name);
                return Decision.NotNewcomer;
            }
        }

        /// <summary>
        /// The runtime's view of one request whose source admission is still
        /// missing: true while this exact attempt's enrollment runs or its
        /// continuation waits to be pinned, so the row outlives the ordinary
        /// source-admission wait.
        /// </summary>
        internal static bool IsHoldingSourceFor(SteamP2PManager.AcceptedCheckpointTransferRequest request) =>
            request != null &&
            Decisions.IsHolding(request.Peer.m_SteamID, request.Attempt, request.Session);

        /// <summary>True when this exact request's joiner could not be enrolled.</summary>
        internal static bool IsRefused(SteamP2PManager.AcceptedCheckpointTransferRequest request) =>
            request != null &&
            Decisions.IsRefused(request.Peer.m_SteamID, request.Attempt, request.Session);

        /// <summary>
        /// Runs only while no host checkpoint source is being prepared, so its
        /// storage reads never compete with that worker for the store leases.
        /// </summary>
        private static Decision DetectAndBegin(SteamP2PManager.AcceptedCheckpointTransferRequest request)
        {
            ActorOperationSessionBinding session = request.Session;
            WorldEntryLoadAttempt attempt = request.Attempt;
            ulong peer = request.Peer.m_SteamID;
            MainGame game = MainGame.me;
            SaveSlotData slot = game?.save_slot;
            // Only the running game of a typed session, whose save slot is the
            // campaign's managed slot, has a head to enroll into.
            if (!MainGame.game_started || game == null || slot == null ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId || peer == session.HostSteamId ||
                attempt.IsNewGame || !attempt.MatchesSession(session) ||
                !attempt.Contains(peer) ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension) ||
                !string.Equals(attempt.SaveSlotName, slot.filename_no_extension,
                    StringComparison.Ordinal))
                return Decision.NotNewcomer;

            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { folder = null; }
            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            ulong[] roster = { session.HostSteamId, peer };
            CheckpointNativeMaterializationReadReceipt baseSlot = null;
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts = null;
            string refusal = "the session slot has no current checkpoint receipt";
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (string.IsNullOrEmpty(folder) ||
                !CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(slot, folder,
                    out baseSlot) || baseSlot == null)
            {
                Log("could not check whether player " + peer + " has a keeper, so the " +
                    "campaign is served as usual: " + refusal);
                return Decision.NotNewcomer;
            }

            Func<bool> recoveryFence = () => IsRunningJoinRecoveryCurrent(request,
                lobby, game, slot, session, attempt);
            bool recoveredPublishedContinuation = false;
            if (!IsExactCurrentReceipt(slot, folder, baseSlot))
            {
                if (!TryRecoverRunningJoinSlot(request, slot, folder, baseSlot,
                        recoveryFence,
                        out CheckpointNativeMaterializationReadReceipt recovered))
                {
                    Log("could not check whether player " + peer + " has a keeper, so the " +
                        "campaign is served as usual: the selected slot changed before recovery");
                    return Decision.NotNewcomer;
                }
                baseSlot = recovered;
                recoveredPublishedContinuation = true;
            }

            bool knownLegacyAwaitingImport = false;
            bool detected = CampaignNewcomerEnrollmentPublication.TryDetectNewcomers(baseSlot,
                roster, session.HostSteamId, CampaignNewcomerStartPoint.TryRead, files,
                out facts, out refusal, out knownLegacyAwaitingImport) && facts != null;
            if (knownLegacyAwaitingImport)
            {
                Log("player " + peer + " is named by a known legacy save but has no imported personal keeper; refusing fresh enrollment");
                return Decision.Refused;
            }
            if ((!detected || !IsExactCurrentReceipt(slot, folder, baseSlot)) &&
                !recoveredPublishedContinuation &&
                TryRecoverRunningJoinSlot(request, slot, folder, baseSlot,
                    recoveryFence,
                    out CheckpointNativeMaterializationReadReceipt recoveredAfterDetection))
            {
                baseSlot = recoveredAfterDetection;
                recoveredPublishedContinuation = true;
                detected = CampaignNewcomerEnrollmentPublication.TryDetectNewcomers(
                    baseSlot, roster, session.HostSteamId, CampaignNewcomerStartPoint.TryRead,
                    files, out facts, out refusal, out knownLegacyAwaitingImport) && facts != null;
                if (knownLegacyAwaitingImport)
                {
                    Log("player " + peer + " is named by a known legacy save but has no imported personal keeper; refusing fresh enrollment");
                    return Decision.Refused;
                }
            }
            if (!detected || facts == null ||
                !IsExactCurrentReceipt(slot, folder, baseSlot) || !recoveryFence())
            {
                // Serving the head as before is safe: a joiner without a keeper
                // is then refused at native entry, and nobody's state changes.
                Log("could not check whether player " + peer + " has a keeper, so the " +
                    "campaign is served as usual: " + refusal);
                return Decision.NotNewcomer;
            }
            // The session slot's receipt is verified current at the detected head. A
            // leftover Continue intent that this slot already satisfies (an earlier
            // commit whose refresh ended before completing it) would refuse every
            // later seal of the campaign until the game restarts, so it is cleared
            // here, only with the writers free and the live owner fenced. Nothing
            // is materialized or selected; a refusal keeps the intent for startup,
            // and the decision below never depends on it.
            if (CampaignNewcomerEnrollmentPublication.TryClearSatisfiedContinueIntent(baseSlot,
                    files, recoveryFence,
                    () => !SaveCutWriterGate.IsCheckpointHeld && !SaveCutWriterGate.IsActive,
                    out bool clearedIntent, out string intentRefusal))
            {
                if (clearedIntent)
                    Log("cleared the campaign's satisfied native-slot recovery intent");
            }
            else
                Log("the campaign's leftover native-slot recovery intent stays for the " +
                    "next start: " + intentRefusal);
            // Read-only evidence for the returning-character path: it records
            // what the carry-forward decision would say for this joiner and
            // never changes the decision below.
            ObserveReturningShadow(request, facts, baseSlot, recoveryFence);
            if (!facts.IsNewcomer(peer)) return Decision.NotNewcomer;

            JoinerProfileManager profiles = JoinerProfileManager.Instance;
            var created = new CampaignNewcomerRunningJoinEnrollment(request, lobby, game,
                slot, folder, baseSlot, facts, profiles);
            if (!Decisions.TryTakeSlot(created)) return Decision.Waiting;
            // Detection ran synchronously, so no source preparation began since
            // the caller's check; this stays as the reservation's own guard.
            if (request.Owner.HasPendingHostCheckpointSourcePreparation())
            {
                created.Release();
                return Decision.Waiting;
            }
            bool started;
            try { started = created.TryStart(out refusal); }
            catch (Exception exception)
            {
                started = false;
                refusal = "the enrollment failed safely: " + exception.GetType().Name;
            }
            if (!started)
            {
                Interlocked.Exchange(ref created.finished, 1);
                NativeBootstrapEnrollmentCoordinator.HostEnrollment begun = created.enrollment;
                if (begun != null) NativeBootstrapEnrollmentCoordinator.RetireHost(begun);
                created.Release();
                Log("player " + peer + " joined without a keeper and could not be enrolled: " +
                    refusal);
                return Decision.Refused;
            }
            Log("player " + peer + " joined without a keeper; enrolling a fresh keeper");
            return Decision.Enrolling;
        }

        private static bool TryRecoverRunningJoinSlot(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            SaveSlotData slot, string folder,
            CheckpointNativeMaterializationReadReceipt stale,
            Func<bool> liveOwnerFence,
            out CheckpointNativeMaterializationReadReceipt recovered)
        {
            recovered = null;
            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (request == null || stale == null || liveOwnerFence == null ||
                !liveOwnerFence() ||
                !CampaignNewcomerEnrollmentPublication.TryRecoverPublishedContinuation(
                    stale, files, liveOwnerFence,
                    out CheckpointNativeMaterializationReadReceipt candidate, out _) ||
                candidate == null ||
                !CheckpointNativeMaterializationPatches.TryBindRematerializedReceipt(
                    slot, stale, candidate) ||
                !CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot, folder,
                    out CheckpointNativeMaterializationReadReceipt current) ||
                !ReferenceEquals(current, candidate) || !liveOwnerFence())
                return false;
            recovered = candidate;
            return true;
        }

        private static bool IsExactCurrentReceipt(SaveSlotData slot, string folder,
            CheckpointNativeMaterializationReadReceipt expected) =>
            expected != null &&
            CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot, folder,
                out CheckpointNativeMaterializationReadReceipt current) &&
            ReferenceEquals(current, expected);

        private static bool IsRunningJoinRecoveryCurrent(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            SteamLobbyManager lobby, MainGame game, SaveSlotData slot,
            ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt)
        {
            try
            {
                return request != null && lobby != null && game != null && slot != null &&
                    session != null && attempt != null && request.IsCurrent() &&
                    request.IsRunningJoin && ReferenceEquals(request.Session, session) &&
                    ReferenceEquals(request.Attempt, attempt) && request.Peer != CSteamID.Nil &&
                    session.Role == ActorOperationSessionRole.Host &&
                    session.LocalActorSteamId != 0UL &&
                    session.LocalActorSteamId == session.HostSteamId &&
                    attempt.MatchesSession(session) && attempt.LobbyId == session.LobbyId &&
                    ReferenceEquals(SteamP2PManager.Instance, request.Owner) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                    MainGame.game_started && ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game.save_slot, slot) &&
                    ReferenceEquals(request.Owner.WorldEntryAdmissionSession, session);
            }
            catch (Exception) { return false; }
        }

        private bool TryStart(out string refusal)
        {
            refusal = "the newcomer enrollment could not begin";
            if (profiles == null || lobby == null || facts.NewcomerCount != 1 ||
                !IsOwnerCurrent())
            {
                refusal = "the running join changed before the enrollment began";
                return false;
            }
            if (!NativeFreshPersonalStateProducer.TryCreate(out freshSource,
                    out string sourceError) || freshSource == null ||
                !freshSource.TryCaptureRecipe(out recipe) || recipe == null ||
                !IsOwnerCurrent())
            {
                refusal = string.IsNullOrEmpty(sourceError)
                    ? "this installation's native fresh keeper defaults are unavailable"
                    : sourceError;
                return false;
            }

            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (!CampaignNewcomerEnrollmentPublication.TryReserveForFacts(facts, Guid.NewGuid(),
                    Guid.NewGuid(), files, IsOwnerCurrent, out reservation) ||
                reservation == null || !IsOwnerCurrent())
            {
                refusal = "the campaign's next revision could not be reserved";
                return false;
            }

            INativeBootstrapEnrollmentTransport enrollmentTransport =
                transport.CreateNativeBootstrapEnrollmentTransport(session);
            if (enrollmentTransport == null ||
                !NativeBootstrapEnrollmentAttempt.TryCreate(attempt.LobbyId,
                    attempt.HostSteamId, attempt.SessionEpoch, attempt.WorldGenerationId,
                    attempt.LoadId, facts.CopyRoster(),
                    out NativeBootstrapEnrollmentAttempt enrollmentAttempt))
            {
                refusal = "the newcomer enrollment transport or attempt was unavailable";
                return false;
            }

            var hostRequest = new NativeBootstrapEnrollmentCoordinator.HostRequest
            {
                Purpose = NativeBootstrapEnrollmentPurpose.Newcomer,
                Entrants = facts.CopyNewcomers(),
                Attempt = enrollmentAttempt,
                BootstrapId = Guid.NewGuid(),
                H1Reference = facts.BaseHead,
                X = facts.X,
                Y = facts.Y,
                Z = facts.Z,
                EnrollmentDeadlineSeconds = EnrollmentDeadlineSeconds,
                PublicationDeadlineSeconds = PublicationDeadlineSeconds,
                IsOwnerCurrent = IsOwnerCurrent,
                Transport = enrollmentTransport,
                Admit = Admit,
                DecideReturningRecord = (peer, lineage) =>
                {
                    try
                    {
                        if (baseSlot == null || lineage == null ||
                            lineage.SteamId != peer)
                            return CharacterRecordDecision.UnknownCharacter;
                        string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                            baseSlot.CatalogRoot, baseSlot.StoreId);
                        return CheckpointPublicationStore.DecideReturnAtCurrent(
                            storeRoot, baseSlot.CampaignId, peer, lineage,
                            out _, out _);
                    }
                    catch (Exception)
                    {
                        return CharacterRecordDecision.UnprovenAncestry;
                    }
                },
                OnAllAdmitted = OnAllAdmitted,
                IsRecipientCurrent = IsRecipientCurrent,
                OnFailure = (failed, reason) => Finish(Decision.Refused,
                    refusalReason ?? "the new player's keeper could not be created: " + reason),
                OnEntrantRefusedAfterAdmission = (admitted, newcomer, code) =>
                    Log("player " + newcomer + " ended its enrollment after admission: " + code)
            };
            if (!NativeBootstrapEnrollmentCoordinator.TryBeginHost(hostRequest,
                    Time.realtimeSinceStartup,
                    out NativeBootstrapEnrollmentCoordinator.HostEnrollment begun,
                    out string beginError) || begun == null)
            {
                refusal = "the newcomer enrollment could not begin: " + beginError;
                return false;
            }
            enrollment = begun;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Pre-commit owner: this running game and session slot, this host's
        /// lobby and session, and the joiner's exact accepted running join.
        /// </summary>
        private bool IsOwnerCurrent()
        {
            try
            {
                return Volatile.Read(ref finished) == 0 && MainGame.game_started &&
                    ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game.save_slot, slot) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                    request.IsPassiveCurrent();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// After the continuation is durable only this host's lobby and session
        /// matter, for the notice and the slot refresh.
        /// </summary>
        private bool IsPostCommitCurrent()
        {
            try
            {
                return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session);
            }
            catch (Exception) { return false; }
        }

        private bool IsRecipientCurrent(ulong recipient)
        {
            try
            {
                return recipient != 0UL && recipient == peer &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    transport.IsCurrentLobbyMember(new CSteamID(recipient)) &&
                    lobby.IsPeerCompatibilityValidated(new CSteamID(recipient));
            }
            catch (Exception) { return false; }
        }

        private bool Admit(NativeBootstrapEnrollmentCoordinator.HostEnrollment admitting,
            ulong newcomerSteamId, byte[] uploadedBody,
            out INativeBootstrapEntrantAdmission admission, out string refusal)
        {
            admission = null;
            refusal = "the newcomer admission owner is unavailable";
            NativeFreshPersonalRecipe current = recipe;
            if (admitting == null || current == null || freshSource == null ||
                !freshSource.IsStillCurrent() || !IsOwnerCurrent() ||
                !ReferenceEquals(admitting, enrollment))
                return false;
            if (newcomerSteamId != peer || !facts.IsNewcomer(newcomerSteamId))
            {
                refusal = "this player is not the joining new player";
                return false;
            }
            if (!profiles.TryAdmitCampaignNewcomerProfile(current, session.HostSteamId,
                    admitting.AdmissionOwner, newcomerSteamId, admitting.BootstrapId,
                    facts.BaseHead, facts.X, facts.Y, facts.Z, uploadedBody,
                    IsOwnerCurrent, out CampaignNewcomerAdmission admitted,
                    out refusal) ||
                admitted == null)
                return false;
            admission = admitted;
            return true;
        }

        private void OnAllAdmitted(NativeBootstrapEnrollmentCoordinator.HostEnrollment admitted)
        {
            if (!ReferenceEquals(admitted, enrollment) || Volatile.Read(ref finished) != 0)
                return;
            Interlocked.Exchange(ref publicationWaiting, 1);
            TryPublishWhenStoreIsFree();
        }

        /// <summary>
        /// Publication and the slot refresh run in one main-thread step, and
        /// only while no host checkpoint source is being prepared: that worker
        /// holds the store leases, and a busy publication would refuse the
        /// newcomer. Until then the step waits within the publication deadline.
        /// </summary>
        private void TryPublishWhenStoreIsFree()
        {
            NativeBootstrapEnrollmentCoordinator.HostEnrollment admitted = enrollment;
            if (Volatile.Read(ref publicationWaiting) == 0 || admitted == null ||
                Volatile.Read(ref finished) != 0 ||
                admitted.State != NativeBootstrapEnrollmentCoordinator.HostState.Admitted)
                return;
            if (!IsOwnerCurrent())
            {
                RefuseBeforeCommit("the running join ended before the new player's keeper was saved");
                return;
            }
            if (transport.HasPendingHostCheckpointSourcePreparation()) return;
            Interlocked.Exchange(ref publicationWaiting, 0);

            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            IReadOnlyList<INativeBootstrapEntrantAdmission> views = admitted.CopyAdmissions();
            var admissions = new List<CampaignNewcomerAdmission>();
            if (views != null)
                foreach (INativeBootstrapEntrantAdmission view in views)
                    if (view is CampaignNewcomerAdmission newcomer) admissions.Add(newcomer);
            if (views == null || admissions.Count != views.Count || admissions.Count != 1)
            {
                RefuseBeforeCommit("the admitted new player changed before its keeper was saved");
                return;
            }

            CheckpointNativeMaterializationIntentOwner intentOwner = null;
            if (!CampaignNewcomerEnrollmentPublication.TryCreateMaterializationIntentOwner(
                    facts, nativeSaveFolder, out intentOwner) || intentOwner == null)
            {
                RefuseBeforeCommit("the new player's native-slot recovery intent could not be set up");
                return;
            }
            CampaignNewcomerEnrollmentReceipt receipt = null;
            CampaignRevisionReference published;
            try
            {
                CampaignNewcomerEnrollmentPublication.TryPublishForFactsWithIntent(
                    facts, reservation, admissions, admitted.BootstrapId,
                    admitted.AdmissionOwner, files, IsOwnerCurrent, intentOwner,
                    out receipt, out published, out bool uncertain,
                    out string refusal);
                if (published == null)
                {
                    if (uncertain)
                        // Neither a notice nor an enrollment refusal: the durable
                        // state proves neither outcome, so only the transfer ends.
                        Finish(Decision.Refused, "saving the new player's keeper could not " +
                            "be confirmed");
                    else
                        RefuseBeforeCommit("the new player's keeper could not be saved: " +
                            refusal);
                    return;
                }
            }
            finally
            {
                receipt?.Dispose();
            }

            // The continuation is durable: announce it at once and never refuse
            // the newcomer from here on.
            committed = published;
            bool announced = NativeBootstrapEnrollmentCoordinator.TryAnnouncePublished(admitted,
                published, IsPostCommitCurrent, Time.realtimeSinceStartup);
            // The joiner's replica roster is frozen at the commit, before its transfer
            // can be offered. A refusal changes nothing about the durable head.
            HostReplicaAckProduction.FreezeCommitted(
                CheckpointReplicaInstallStore.StoreRootPath(facts.CatalogRoot,
                    facts.Selection.StoreId), published, session, facts.CopyRoster(),
                "running join");
            // The slot refresh follows the commit whatever the notice did; its own
            // post-commit fence decides. The joiner is served the continuation from
            // the store regardless; a slot left behind only blocks a later host
            // start until it is refreshed.
            if (!CampaignNewcomerEnrollmentPublication.TryMaterializeContinuation(facts,
                    baseSlot, published, nativeSaveFolder, files, IsPostCommitCurrent,
                    out CheckpointNativeMaterializationReadReceipt materialized,
                    out string materializeRefusal) || materialized == null)
                Log("the new player's keeper was saved, but the campaign's checkpoint save " +
                    "could not be refreshed: " + materializeRefusal);
            else if (!CheckpointNativeMaterializationPatches.TryBindRematerializedReceipt(
                    slot, baseSlot, materialized))
                Log("the campaign's checkpoint save was refreshed, but the session slot " +
                    "no longer carried its receipt");
            else
                CompleteMaterializationIntent(intentOwner, published);
            if (!announced)
            {
                Finish(Decision.Refused, "the new player's keeper was saved, but the host " +
                    "session ended before the player could be told");
                return;
            }
            // The transfer of the new revision gets the same window as any join.
            transport.TryRefreshAcceptedRunningGameJoin(request.Peer, attempt);
            Decisions.Settle(peer, attempt, session, Decision.Ready, published);
            // The notice may have been lost: the published enrollment stays
            // behind, outside the one active slot (the next newcomer enrolls
            // at once), and resends the same notice until the newcomer reports
            // the published revision installed or the redelivery bounds end.
            if (!NativeBootstrapEnrollmentCoordinator.TryDetachPublishedForRedelivery(admitted))
                NativeBootstrapEnrollmentCoordinator.RetireHost(admitted);
            ReleaseRecipe();
            Log("player " + peer + " has a fresh keeper in revision " + published.Revision);
        }

        /// <summary>
        /// Main-thread pump: retries a publication waiting for the store, and
        /// frees the slot once the joiner's source has pinned the continuation
        /// or its join has ended.
        /// </summary>
        internal static void PumpCurrent()
        {
            var running = Decisions.SlotOwner as CampaignNewcomerRunningJoinEnrollment;
            if (running == null) return;
            try
            {
                if (Volatile.Read(ref running.finished) != 0)
                {
                    running.Release();
                    return;
                }
                if (running.committed == null)
                {
                    running.TryPublishWhenStoreIsFree();
                    return;
                }
                if (running.transport.HasPinnedHostCheckpointSource(running.attempt,
                        running.committed) ||
                    !running.request.IsPassiveCurrent())
                {
                    Interlocked.Exchange(ref running.finished, 1);
                    running.Release();
                }
            }
            catch (Exception exception)
            {
                Log("the newcomer enrollment pump failed safely: " + exception.GetType().Name);
            }
        }

        // Only while nothing is committed: the newcomer receives the refusal.
        private void RefuseBeforeCommit(string reason)
        {
            refusalReason = reason;
            NativeBootstrapEnrollmentCoordinator.HostEnrollment begun = enrollment;
            if (begun != null &&
                (begun.State == NativeBootstrapEnrollmentCoordinator.HostState.Preparing ||
                 begun.State == NativeBootstrapEnrollmentCoordinator.HostState.Admitted))
                NativeBootstrapEnrollmentCoordinator.FailHost(begun, reason,
                    NativeBootstrapEnrollmentRefusal.PublicationFailed);
            Finish(Decision.Refused, reason);
        }

        // The slot refresh is durable, so the sealed intent has no further
        // recovery work. A failure only leaves storage bookkeeping for startup;
        // it never invalidates the committed continuation or the refreshed slot.
        private void CompleteMaterializationIntent(
            CheckpointNativeMaterializationIntentOwner intentOwner,
            CampaignRevisionReference committed)
        {
            if (intentOwner == null || committed == null) return;
            try
            {
                if (!intentOwner.TryComplete(committed, reservation.OperationId,
                        out string intentRefusal))
                    Log("the native-slot recovery intent could not be cleared: " +
                        (string.IsNullOrEmpty(intentRefusal) ? "unknown" : intentRefusal));
            }
            catch (Exception exception)
            {
                Log("the native-slot recovery intent could not be cleared: " +
                    exception.GetType().Name);
            }
        }

        private void Finish(Decision decision, string reason)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            Decisions.Settle(peer, attempt, session, decision, null);
            NativeBootstrapEnrollmentCoordinator.HostEnrollment begun = enrollment;
            if (begun != null) NativeBootstrapEnrollmentCoordinator.RetireHost(begun);
            Release();
            if (!string.IsNullOrEmpty(reason))
                Log("player " + peer + " was not enrolled: " + reason);
        }

        private void ReleaseRecipe()
        {
            NativeFreshPersonalStateSource source = freshSource;
            freshSource = null;
            recipe = null;
            try { source?.Dispose(); }
            catch (Exception) { }
        }

        private void Release()
        {
            ReleaseRecipe();
            Decisions.ReleaseSlot(this);
        }

        /// <summary>Ends any running enrollment silently, for session teardown.</summary>
        internal static void RetireForSessionTeardown()
        {
            var running = Decisions.Clear() as CampaignNewcomerRunningJoinEnrollment;
            if (running == null) return;
            Interlocked.Exchange(ref running.finished, 1);
            running.ReleaseRecipe();
        }

        private static void Log(string message)
        {
            try { CoopMod.Logger.LogInfo("[Newcomer] " + message); }
            catch (Exception) { }
        }

        /// <summary>
        /// Optional read-only returning-character evidence for the joiner this
        /// running join is deciding. It runs after the facts are verified and
        /// before the source decision, never throws into it and never
        /// influences it; builds without the implementation omit the call.
        /// </summary>
        static partial void ObserveReturningShadow(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            object nativeSlot, Func<bool> stillCurrent);
    }
}
