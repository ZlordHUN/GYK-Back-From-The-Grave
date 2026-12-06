using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private const long CheckpointTransferCreditWindowBytes =
            4L * CheckpointTransferMessageCodec.MaximumChunkBytes;
        private const int MaximumHostCheckpointTransfers = 3;
        private const int MaximumHostCheckpointSourceOwners = 4;
        private const int MaximumRetiredHostWorkTickets = 12;
        private const int MaximumRetiredTransferIdsPerAttempt = 12;

        // Implemented by the production party-convergence partial. Harnesses that
        // compile this transport without that partial keep the previous path.
        partial void NoteHostPartyCheckpointSource(HostCheckpointTransfer transfer);
        partial void NoteHostPartyCheckpointAccepted(HostCheckpointTransfer transfer);

        // Implemented by the returning-claim partial. Harnesses that compile this
        // transport without it read no claim, exactly as before it existed.
        partial void HandleHostReturningClaim(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame);
        partial void NoteHostReturningClaimAgreement(HostCheckpointTransfer transfer);
        partial void RetireReturningClaimsForPeer(CSteamID peer);
        partial void RetireReturningClaimsForSession(ActorOperationSessionBinding session);
        partial void PruneReturningClaimAttempts();
        private const float HostSourceAdmissionWaitSeconds = WorldEntryWaitBudget.ReadySeconds;
        private const float HostSourcePreparationWaitSeconds = 180f;
        private const float HostTransferIdleSeconds = 60f;
        private const float HostSelectionAgreementRetrySeconds = 5f;
        private const float HostSelectionAgreementWaitSeconds = 180f;

        private sealed class HostCheckpointTransfer
        {
            internal readonly Guid TransferId;
            internal readonly AcceptedCheckpointTransferRequest Request;
            internal LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission SourceAdmission;
            internal LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget StorageTarget;
            internal HostCheckpointSourceOwner SourceOwner;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source;
            internal CheckpointTransferWorker.HostSourceCursor Cursor;
            internal CampaignRevisionReference Reference;
            internal byte[] Digest;
            internal byte[] Witness;
            internal byte[] IdentitySupport;
            internal byte[] IdentitySupportDigest;
            internal byte[] SelectionAgreementDigest;
            internal long TotalBytes;
            internal long CreditThrough;
            internal long NextSendOffset;
            internal bool HasCredit;
            internal bool ReadPending;
            internal bool CursorOpenPending;
            internal bool OfferSendPending;
            internal bool OfferSent;
            internal bool ExactReplicaClaimReceived;
            internal bool EndSendPending;
            internal bool EndSent;
            internal bool PassiveInstalledReceivedPending;
            internal bool SelectionAgreementWaiting;
            internal bool SelectionHeadSendPending;
            internal bool SelectionHeadSent;
            internal bool SelectionAcceptanceReceivedPending;
            internal byte[] PendingSelectionAcceptanceDigest;
            internal bool Retired;
            internal CheckpointTransferWorkTicket PendingWorkTicket;
            internal readonly float SourceAdmissionDeadline;
            internal float SourcePreparationDeadline;
            internal float LastProgressAt;
            internal float SelectionAgreementDeadlineAt;
            internal float NextSelectionHeadRetryAt;
            internal int SelectionHeadRetryCount;

            internal HostCheckpointTransfer(
                Guid transferId, AcceptedCheckpointTransferRequest request,
                LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission sourceAdmission,
                LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget storageTarget)
            {
                TransferId = transferId;
                Request = request;
                SourceAdmission = sourceAdmission;
                StorageTarget = storageTarget;
                LastProgressAt = Time.realtimeSinceStartup;
                SourceAdmissionDeadline = Time.realtimeSinceStartup +
                    HostSourceAdmissionWaitSeconds;
            }

            internal bool IsCurrent(SteamP2PManager owner)
            {
                if (Retired || Request == null || !ReferenceEquals(Request.Owner, owner) ||
                    !Request.IsCurrent()) return false;
                return (SourceAdmission == null || SourceAdmission.IsCurrent()) &&
                    (SourceOwner == null || SourceOwner.IsCurrent(owner));
            }

            internal bool IsPassiveCurrent(SteamP2PManager owner) => !Retired &&
                Request != null && ReferenceEquals(Request.Owner, owner) &&
                Request.IsPassiveCurrent() && (SourceAdmission == null ||
                    SourceAdmission.IsPassiveCurrent()) &&
                (SourceOwner == null || SourceOwner.IsPassiveCurrent(owner));
        }

        /// <summary>
        /// One immutable H for an exact accepted world-entry attempt. This
        /// attempt-wide owner contains no peer request or remote nonce. Peer
        /// rows retain their own accepted request and receive independent
        /// worker cursors over this one pinned source.
        /// </summary>
        private sealed class HostCheckpointSourceOwner
        {
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly LocalHostNativeReadCoordinator
                .CheckpointTransferAttemptSourceAdmission Admission;
            internal readonly LocalHostNativeReadCoordinator
                .CheckpointTransferStorageTarget Target;
            internal CheckpointTransferWorkTicket PendingPreparationTicket;
            internal LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source;
            internal CheckpointTransferWorker.HostSourceCursor SpareCursor;
            internal CampaignRevisionReference Reference;
            internal byte[] Digest;
            internal byte[] Witness;
            internal byte[] IdentitySupport;
            internal byte[] IdentitySupportDigest;
            internal byte[] SelectionAgreementDigest;
            internal long TotalBytes;
            internal float PreparationDeadline;
            internal bool Retired;

            internal HostCheckpointSourceOwner(
                LocalHostNativeReadCoordinator.CheckpointTransferAttemptSourceAdmission admission,
                LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget target)
            {
                Admission = admission;
                Attempt = admission?.Attempt;
                Target = target;
                PreparationDeadline = Time.realtimeSinceStartup +
                    HostSourcePreparationWaitSeconds;
            }

            internal bool IsCurrent(SteamP2PManager owner) =>
                !Retired && Admission != null &&
                ReferenceEquals(owner, Instance) && Admission.IsCurrent();

            internal bool IsPassiveCurrent(SteamP2PManager owner) =>
                !Retired && Admission != null &&
                ReferenceEquals(owner, Instance) && Admission.IsPassiveCurrent();
        }

        private sealed class RetiredHostSource
        {
            internal readonly LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource Source;
            internal readonly CheckpointTransferWorker.HostSourceCursor Cursor;

            internal RetiredHostSource(
                LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source,
                CheckpointTransferWorker.HostSourceCursor cursor)
            {
                Source = source;
                Cursor = cursor;
            }
        }

        private sealed class HostAttemptTombstones
        {
            internal readonly ActorOperationSessionBinding Session;
            internal readonly HashSet<string> TransferKeys = new HashSet<string>(StringComparer.Ordinal);
            internal bool Saturated;

            internal HostAttemptTombstones(ActorOperationSessionBinding session) => Session = session;
        }

        private readonly Dictionary<Guid, HostCheckpointTransfer> hostCheckpointTransfers =
            new Dictionary<Guid, HostCheckpointTransfer>();
        private readonly List<RetiredHostSource> retiredCheckpointSources = new List<RetiredHostSource>();
        private readonly HashSet<object> retiredHostWorkTickets = new HashSet<object>();
        private readonly Dictionary<WorldEntryLoadAttempt, HostAttemptTombstones>
            retiredHostTransferIds = new Dictionary<WorldEntryLoadAttempt, HostAttemptTombstones>();
        private readonly Dictionary<WorldEntryLoadAttempt, HostCheckpointSourceOwner>
            hostCheckpointSourceOwners = new Dictionary<WorldEntryLoadAttempt, HostCheckpointSourceOwner>();
        private ActorOperationSessionBinding saturatedHostTransferSession;

        internal bool IsCurrentCheckpointTransferAttemptAdmission(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            object acceptedAttemptAdmission)
        {
            if (attempt == null || session?.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(this, Instance) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !attempt.MatchesSession(session)) return false;
            if (acceptedAttemptAdmission is AcceptedRunningGameJoin runningJoin)
                return ReferenceEquals(runningJoin.Attempt, attempt) &&
                    ReferenceEquals(runningJoin.Session, session) &&
                    IsAcceptedRunningGameJoinCurrent(runningJoin) &&
                    ReferenceEquals(worldEntrySession, session);
            return ReferenceEquals(acceptedAttemptAdmission, attempt) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                IsCurrentWorldEntryAttempt(attempt) &&
                ReferenceEquals(worldEntrySession, session);
        }

        /// <summary>Callback-free exact closure for the attempt-wide source lifetime.</summary>
        internal bool IsPassiveCheckpointTransferAttemptAdmission(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            object acceptedAttemptAdmission)
        {
            if (attempt == null || session?.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(this, Instance) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !attempt.MatchesSession(session)) return false;
            if (acceptedAttemptAdmission is AcceptedRunningGameJoin runningJoin)
                return ReferenceEquals(runningJoin.Attempt, attempt) &&
                    ReferenceEquals(runningJoin.Session, session) &&
                    Time.realtimeSinceStartup < runningJoin.ExpiresAt &&
                    acceptedRunningGameJoins.TryGetValue(runningJoin.Peer.m_SteamID,
                        out AcceptedRunningGameJoin current) &&
                    ReferenceEquals(current, runningJoin) &&
                    ReferenceEquals(worldEntrySession, session);
            return ReferenceEquals(acceptedAttemptAdmission, attempt) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(worldEntrySession, session);
        }

        internal void HandleCheckpointTransferMessage(CSteamID sender,
            byte[] data, int length)
        {
            if (sender == CSteamID.Nil || data == null || length < 0 ||
                length > data.Length ||
                !CheckpointTransferMessageCodec.TryDecode(data, length,
                    out CheckpointTransferMessageCodec.Frame frame, out _)) return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ActorOperationSessionBinding session = worldEntrySession;
            if (lobby?.IsInLobby != true || session == null ||
                !ReferenceEquals(worldEntrySession, session) ||
                frame.LobbyId != session.LobbyId ||
                frame.HostSteamId != session.HostSteamId ||
                frame.SessionEpoch != session.Epoch) return;

            // Inner-kind direction: a host reads only what a receiver may author and a
            // receiver only what the host may author. A kind of the wrong direction
            // never reaches either state machine.
            if (!CheckpointTransferMessageCodec.IsKindAllowed(frame.Kind,
                    session.Role == ActorOperationSessionRole.Host,
                    sender.m_SteamID == session.HostSteamId)) return;

            if (session.Role == ActorOperationSessionRole.Host)
                HandleHostCheckpointTransferFrame(sender, frame);
            else
                SaveTransferManager.HandleCheckpointTransferFrame(sender, frame);
        }

        private void HandleHostCheckpointTransferFrame(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (frame == null) return;
            switch (frame.Kind)
            {
                case CheckpointTransferMessageKind.Request:
                    HandleHostCheckpointTransferRequest(sender, frame);
                    break;
                case CheckpointTransferMessageKind.Credit:
                    HandleHostCheckpointTransferCredit(sender, frame);
                    break;
                case CheckpointTransferMessageKind.Cancel:
                    if (TryGetCurrentHostCheckpointTransfer(sender, frame,
                            out HostCheckpointTransfer cancelled))
                        RetireHostCheckpointTransfer(cancelled, sendCancel: false,
                            ackFailure: CheckpointReplicaAckFailureReason.TransferCancelled);
                    break;
                case CheckpointTransferMessageKind.PassiveResult:
                    HandleHostCheckpointPassiveResult(sender, frame);
                    break;
                case CheckpointTransferMessageKind.SelectedHeadAccepted:
                    HandleHostCheckpointSelectedHeadAccepted(sender, frame);
                    break;
                case CheckpointTransferMessageKind.DurableReplicaAck:
                    HandleHostDurableReplicaAck(sender, frame);
                    break;
                case CheckpointTransferMessageKind.ReturningClaim:
                    HandleHostReturningClaim(sender, frame);
                    break;
                default:
                    break;
            }
        }

        // A required peer reports that it re-hashed its own installed replica. The
        // order is the cheapest refusal first: the frame budget of that roster member
        // for that checkpoint, then the authenticated sender (the receiver the frame
        // names, an admitted peer of this host's current attempt), then evidence built
        // from the frozen context and never from the frame, then the durable write on
        // the worker. A report moves no head, no character and no readiness.
        private void HandleHostDurableReplicaAck(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (frame == null || frame.Reference == null || sender == CSteamID.Nil ||
                !CheckpointTransferMessageCodec.TryGetKindRow(
                    CheckpointTransferMessageKind.DurableReplicaAck,
                    out CheckpointTransferMessageCodec.KindRow row) ||
                !HostReplicaAckProduction.TryChargeReport(sender.m_SteamID, frame.Reference,
                    Time.realtimeSinceStartup, row.MaximumFramesPerWindow,
                    row.WindowSeconds)) return;

            if (!TryCaptureHostCheckpointTransferRequest(sender, frame.LobbyId,
                    frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                    frame.LoadId, frame.ReceiverSteamId,
                    out AcceptedCheckpointTransferRequest request) || request == null ||
                !request.IsCurrent()) return;

            ActorOperationSessionBinding session = request.Session;
            if (!HostReplicaAckProduction.TryBuildReportEvidence(sender.m_SteamID, session,
                    frame.Reference, frame.AckSessionId,
                    frame.GetInstalledContainerDigest(), frame.GetRevisionIndexDigest(),
                    out CheckpointReplicaAckEvidence evidence) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !request.IsPassiveCurrent()) return;

            if (!CheckpointTransferWorker.TryQueueHostReplicaAckAccept(sender.m_SteamID,
                    evidence, CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    new CheckpointTransferWorkTicket()))
                CoopMod.Logger.LogWarning("[ReplicaAck] A replica report was dropped " +
                    "because the checkpoint worker is busy; the roster stays pending.");
        }

        // The worker persisted (or refused) one report or one failure record. Only
        // the outcome is logged, with the revision and never an identity.
        private void HandleHostReplicaAckCompletion(CheckpointTransferWorker.Completion result)
        {
            if (result == null) return;
            try
            {
                if (result.AckAction == HostReplicaAckAction.Accept)
                {
                    string revision = result.AckEvidence?.Reference == null
                        ? "?" : result.AckEvidence.Reference.Revision.ToString();
                    if (result.AckAccepted)
                        CoopMod.Logger.LogInfo("[ReplicaAck] A required peer's replica report " +
                            "for revision " + revision + " is recorded.");
                    else if (result.Failure != CheckpointTransferWorkFailure.Cancelled)
                        CoopMod.Logger.LogWarning("[ReplicaAck] A replica report for revision " +
                            revision + " was refused (" + result.AckOwnerFailure + ", " +
                            result.AckStoreFailure + "); the roster is unchanged.");
                }
                else if (result.AckAction == HostReplicaAckAction.MarkFailed &&
                    result.AckMarked > 0)
                    CoopMod.Logger.LogInfo("[ReplicaAck] A required peer's replication was " +
                        "recorded as failed for " + result.AckMarked + " revision(s).");
            }
            catch (Exception) { }
        }

        // The peer left or its transfer ended without success: the revisions that
        // waited for it record the failure on the worker. Bookkeeping only; a later
        // exact report recovers the peer, and an acknowledged peer keeps its record.
        private void QueueHostReplicaAckFailure(CSteamID peer,
            CampaignRevisionReference referenceOrNull,
            CheckpointReplicaAckFailureReason reason,
            ActorOperationSessionBinding originatingSession)
        {
            if (peer == CSteamID.Nil || originatingSession == null ||
                originatingSession.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(worldEntrySession, originatingSession) ||
                !HostReplicaAckProduction.TryCapturePeerFailure(peer.m_SteamID,
                    referenceOrNull, reason, originatingSession,
                    out CheckpointReplicaAckOwner.FailureOperation operation)) return;
            CheckpointTransferWorker.TryQueueHostReplicaAckFailure(operation,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                new CheckpointTransferWorkTicket());
        }

        private void HandleHostCheckpointTransferRequest(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            // TransferId is peer supplied and the active dictionary is global to
            // this host. A different admitted peer may not retire or replace the
            // current peer's row by guessing its identifier. Do this before the
            // admission observer below, which can call back into this manager.
            bool hadPrevious = hostCheckpointTransfers.TryGetValue(frame.TransferId,
                out HostCheckpointTransfer previous);
            if (hadPrevious && (previous == null || previous.Request == null ||
                previous.Request.Peer != sender)) return;

            if (!TryCaptureHostCheckpointTransferRequest(sender, frame.LobbyId,
                    frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                    frame.LoadId, frame.ReceiverSteamId,
                    out AcceptedCheckpointTransferRequest request)) return;

            if (hadPrevious)
            {
                // The admission call above may reenter the handler. Only operate
                // on the exact row we observed before it; never adopt/retire an
                // intervening row for this peer or another peer.
                if (!IsRegisteredHostCheckpointTransfer(previous)) return;
                bool previousCurrent = previous.IsCurrent(this);
                if (!IsRegisteredHostCheckpointTransfer(previous)) return;
                if (previousCurrent &&
                    ReferenceEquals(previous.Request.Attempt, request.Attempt) &&
                    previous.Request.Peer == request.Peer)
                {
                    if (previous.SelectionAgreementWaiting)
                    {
                        // A duplicate request cannot restart the transfer or
                        // extend the absolute agreement deadline. The fixed
                        // runtime retry owns SelectedHead retransmission.
                    }
                    else if (previous.Source != null)
                        SendHostCheckpointOffer(previous);
                    else
                        TryStartHostCheckpointSource(previous);
                    return;
                }
                RetireHostCheckpointTransfer(previous, sendCancel: false);
            }
            else if (hostCheckpointTransfers.ContainsKey(frame.TransferId))
            {
                // A reentrant Request claimed this identifier after our initial
                // empty lookup. It owns the row now; this outer frame is stale.
                return;
            }

            HostCheckpointTransfer stalePeerTransfer = null;
            if (WasHostTransferRetired(request.Attempt, request.Peer, frame.TransferId) ||
                IsHostAttemptTombstoneCapacityExhausted(request.Session, request.Attempt) ||
                hostCheckpointTransfers.Count >= MaximumHostCheckpointTransfers ||
                retiredHostWorkTickets.Count >= MaximumRetiredHostWorkTickets ||
                retiredCheckpointSources.Count >= MaximumRetiredHostWorkTickets ||
                HasCurrentHostTransferForPeer(request.Peer, out stalePeerTransfer))
            {
                if (stalePeerTransfer != null && !stalePeerTransfer.IsCurrent(this))
                    RetireHostCheckpointTransfer(stalePeerTransfer, sendCancel: false);
                SendCheckpointPassiveResult(request, frame.TransferId,
                    CheckpointTransferPassiveResult.Refused);
                return;
            }

            var transfer = new HostCheckpointTransfer(frame.TransferId, request,
                null, null);
            hostCheckpointTransfers.Add(frame.TransferId, transfer);
            // The entrant's request proves it received the H2 notice; stop
            // re-announcing to it.
            request.NativeBootstrapAdmission?.AcknowledgePublished();
            if (!IsRegisteredHostCheckpointTransfer(transfer)) return;
            TryStartHostCheckpointSource(transfer);
        }

        private bool IsRegisteredHostCheckpointTransfer(
            HostCheckpointTransfer transfer)
        {
            return transfer != null && !transfer.Retired &&
                hostCheckpointTransfers.TryGetValue(transfer.TransferId,
                    out HostCheckpointTransfer registered) &&
                ReferenceEquals(registered, transfer);
        }

        private bool TryStartHostCheckpointSource(HostCheckpointTransfer transfer)
        {
            if (transfer == null || transfer.Retired || transfer.Cursor != null ||
                transfer.CursorOpenPending || transfer.PendingWorkTicket != null ||
                !IsRegisteredHostCheckpointTransfer(transfer)) return false;
            AcceptedCheckpointTransferRequest originalRequest = transfer.Request;
            LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission
                originalAdmission = transfer.SourceAdmission;
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget
                originalTarget = transfer.StorageTarget;
            if (!originalRequest.IsCurrent() ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Request, originalRequest) ||
                transfer.Cursor != null || transfer.PendingWorkTicket != null) return false;
            if (transfer.SourceAdmission == null)
            {
                if (!LocalHostNativeReadCoordinator.TryCaptureCheckpointTransferSourceAdmission(
                        transfer.Request,
                        out LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission sourceAdmission,
                        out LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget storageTarget) ||
                    sourceAdmission == null || storageTarget == null)
                    return false;
                // Source capture may reenter host request handling. Its outputs
                // are adoptable only while the original registered row remains
                // current and the captured request is still passively owned.
                if (!originalRequest.IsPassiveCurrent() ||
                    !IsRegisteredHostCheckpointTransfer(transfer) ||
                    !ReferenceEquals(transfer.Request, originalRequest) ||
                    !ReferenceEquals(transfer.SourceAdmission, originalAdmission) ||
                    !ReferenceEquals(transfer.StorageTarget, originalTarget) ||
                    transfer.Cursor != null || transfer.PendingWorkTicket != null ||
                    sourceAdmission.AttemptLifetime == null ||
                    !sourceAdmission.IsPassiveCurrent() ||
                    !sourceAdmission.AttemptLifetime.IsPassiveCurrent()) return false;
                transfer.SourceAdmission = sourceAdmission;
                transfer.StorageTarget = storageTarget;
            }
            LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission admission =
                transfer.SourceAdmission;
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget target =
                transfer.StorageTarget;
            if (admission == null || target == null || !admission.IsCurrent() ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Request, originalRequest) ||
                !ReferenceEquals(transfer.SourceAdmission, admission) ||
                !ReferenceEquals(transfer.StorageTarget, target) ||
                !admission.IsPassiveCurrent() ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.SourceAdmission, admission) ||
                !ReferenceEquals(transfer.StorageTarget, target) ||
                !admission.AttemptLifetime.IsPassiveCurrent()) return false;

            WorldEntryLoadAttempt attempt = originalRequest.Attempt;
            HostCheckpointSourceOwner owner = null;
            bool hadOwner = hostCheckpointSourceOwners.TryGetValue(attempt,
                out owner);
            if (hadOwner)
            {
                if (owner == null || !owner.IsCurrent(this) ||
                    !IsRegisteredHostCheckpointTransfer(transfer) ||
                    !ReferenceEquals(transfer.Request, originalRequest) ||
                    !ReferenceEquals(transfer.SourceAdmission, admission) ||
                    !ReferenceEquals(transfer.StorageTarget, target) ||
                    !owner.Admission.IsPassiveCurrent() ||
                    !owner.Admission.HasSameAttemptSourceIdentity(
                        admission.AttemptLifetime) ||
                    !SameCheckpointTransferTarget(owner.Target, target)) return false;
            }
            else
            {
                if (hostCheckpointSourceOwners.Count >=
                    MaximumHostCheckpointSourceOwners)
                {
                    SendCheckpointPassiveResult(originalRequest, transfer.TransferId,
                        CheckpointTransferPassiveResult.Refused);
                    if (IsRegisteredHostCheckpointTransfer(transfer))
                        RetireHostCheckpointTransfer(transfer, sendCancel: false);
                    return false;
                }
                owner = new HostCheckpointSourceOwner(admission.AttemptLifetime,
                    target);
                if (owner.Attempt == null ||
                    hostCheckpointSourceOwners.ContainsKey(owner.Attempt)) return false;
                hostCheckpointSourceOwners.Add(owner.Attempt, owner);
            }

            transfer.SourceOwner = owner;
            transfer.StorageTarget = owner.Target;
            if (owner.Source != null)
            {
                if (transfer.Source == null && !TryAssignOrQueueHostCursor(
                        transfer, owner)) return false;
                return transfer.Cursor != null || transfer.CursorOpenPending;
            }

            if (transfer.SourcePreparationDeadline <= 0f)
                transfer.SourcePreparationDeadline = Time.realtimeSinceStartup +
                    HostSourcePreparationWaitSeconds;
            if (owner.PreparationDeadline <= 0f)
                owner.PreparationDeadline = Time.realtimeSinceStartup +
                    HostSourcePreparationWaitSeconds;
            if (owner.PendingPreparationTicket != null) return true;
            var ownerTicket = new CheckpointTransferWorkTicket();
            owner.PendingPreparationTicket = ownerTicket;
            if (CheckpointTransferWorker.TryQueueHostAttemptPreparation(
                    ownerTicket, owner.Target)) return true;
            if (ReferenceEquals(owner.PendingPreparationTicket, ownerTicket) &&
                IsRegisteredHostCheckpointSourceOwner(owner))
                owner.PendingPreparationTicket = null;
            return false;
        }

        private static bool SameCheckpointTransferTarget(
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget left,
            LocalHostNativeReadCoordinator.CheckpointTransferStorageTarget right) =>
            left != null && right != null &&
            string.Equals(left.CatalogRoot, right.CatalogRoot,
                StringComparison.Ordinal) && left.CampaignId == right.CampaignId &&
            left.StoreId == right.StoreId &&
            left.SelectionGeneration == right.SelectionGeneration &&
            ReferenceEquals(left.Files, right.Files);

        private bool IsRegisteredHostCheckpointSourceOwner(
            HostCheckpointSourceOwner owner) => owner != null && !owner.Retired &&
            owner.Attempt != null &&
            hostCheckpointSourceOwners.TryGetValue(owner.Attempt,
                out HostCheckpointSourceOwner registered) &&
            ReferenceEquals(registered, owner);

        private bool TryAssignOrQueueHostCursor(HostCheckpointTransfer transfer,
            HostCheckpointSourceOwner owner)
        {
            if (transfer == null || owner == null || owner.Source == null ||
                transfer.Cursor != null || transfer.CursorOpenPending ||
                transfer.PendingWorkTicket != null ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.SourceOwner, owner)) return false;
            AcceptedCheckpointTransferRequest originalRequest = transfer.Request;
            LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission
                originalAdmission = transfer.SourceAdmission;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource originalSource =
                owner.Source;
            if (!transfer.IsCurrent(this) || !owner.IsCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !IsRegisteredHostCheckpointSourceOwner(owner) ||
                !ReferenceEquals(transfer.Request, originalRequest) ||
                !ReferenceEquals(transfer.SourceAdmission, originalAdmission) ||
                !ReferenceEquals(owner.Source, originalSource) ||
                !transfer.IsPassiveCurrent(this) ||
                !owner.IsPassiveCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !IsRegisteredHostCheckpointSourceOwner(owner) ||
                !ReferenceEquals(transfer.Request, originalRequest) ||
                !ReferenceEquals(owner.Source, originalSource)) return false;

            if (owner.SpareCursor != null)
            {
                CheckpointTransferWorker.HostSourceCursor spare = owner.SpareCursor;
                owner.SpareCursor = null;
                AttachHostSourceToTransfer(transfer, owner, spare);
                SendHostCheckpointOffer(transfer);
                return IsRegisteredHostCheckpointTransfer(transfer) &&
                    ReferenceEquals(transfer.Cursor, spare);
            }

            var ticket = new CheckpointTransferWorkTicket();
            transfer.PendingWorkTicket = ticket;
            transfer.CursorOpenPending = true;
            if (CheckpointTransferWorker.TryQueueHostCursor(transfer.TransferId,
                    ticket, originalSource)) return true;
            if (IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.PendingWorkTicket, ticket))
            {
                transfer.PendingWorkTicket = null;
                transfer.CursorOpenPending = false;
            }
            return false;
        }

        private static void AttachHostSourceToTransfer(HostCheckpointTransfer transfer,
            HostCheckpointSourceOwner owner,
            CheckpointTransferWorker.HostSourceCursor cursor)
        {
            transfer.SourceOwner = owner;
            transfer.Source = owner.Source;
            transfer.Cursor = cursor;
            transfer.Reference = owner.Reference;
            transfer.TotalBytes = owner.TotalBytes;
            transfer.Digest = owner.Digest;
            transfer.Witness = owner.Witness;
            transfer.IdentitySupport = owner.IdentitySupport;
            transfer.IdentitySupportDigest = owner.IdentitySupportDigest;
            transfer.SelectionAgreementDigest = owner.SelectionAgreementDigest == null
                ? null : (byte[])owner.SelectionAgreementDigest.Clone();
            transfer.LastProgressAt = Time.realtimeSinceStartup;
        }

        private bool HasCurrentHostTransferForPeer(CSteamID peer,
            out HostCheckpointTransfer staleTransfer)
        {
            staleTransfer = null;
            foreach (HostCheckpointTransfer transfer in
                     new List<HostCheckpointTransfer>(hostCheckpointTransfers.Values))
            {
                if (transfer.Request.Peer != peer) continue;
                if (transfer.IsCurrent(this)) return true;
                staleTransfer = transfer;
            }
            return staleTransfer != null;
        }

        private bool IsHostAttemptTombstoneCapacityExhausted(
            ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt)
        {
            return ReferenceEquals(session, saturatedHostTransferSession) ||
                attempt != null && retiredHostTransferIds.TryGetValue(attempt,
                out HostAttemptTombstones retired) && retired.Saturated;
        }

        private bool WasHostTransferRetired(WorldEntryLoadAttempt attempt,
            CSteamID peer, Guid transferId)
        {
            if (attempt == null || peer == CSteamID.Nil || transferId == Guid.Empty ||
                !retiredHostTransferIds.TryGetValue(attempt, out HostAttemptTombstones retired))
                return false;
            return retired.Saturated || retired.TransferKeys.Contains(
                peer.m_SteamID.ToString("x16") + transferId.ToString("N"));
        }

        private bool RecordRetiredHostTransfer(HostCheckpointTransfer transfer)
        {
            WorldEntryLoadAttempt attempt = transfer?.Request?.Attempt;
            ActorOperationSessionBinding session = transfer?.Request?.Session;
            if (attempt == null || session == null) return false;
            if (!retiredHostTransferIds.TryGetValue(attempt, out HostAttemptTombstones retired))
            {
                // Keep the attempt/session history bounded. History of an
                // attempt that can never bind a request again gives way first;
                // exhaustion then rejects future transfers in this session
                // instead of evicting custody.
                if (retiredHostTransferIds.Count >= 16)
                    RemoveUnadmittableHostTransferTombstones();
                if (retiredHostTransferIds.Count >= 16)
                {
                    saturatedHostTransferSession = session;
                    return false;
                }
                retired = new HostAttemptTombstones(session);
                retiredHostTransferIds.Add(attempt, retired);
            }
            string key = transfer.Request.Peer.m_SteamID.ToString("x16") +
                transfer.TransferId.ToString("N");
            if (retired.TransferKeys.Contains(key)) return true;
            if (retired.TransferKeys.Count >= MaximumRetiredTransferIdsPerAttempt)
            {
                retired.Saturated = true;
                return false;
            }
            retired.TransferKeys.Add(key);
            return true;
        }

        private void HandleHostCheckpointTransferCredit(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (!TryGetCurrentHostCheckpointTransfer(sender, frame,
                    out HostCheckpointTransfer transfer) || transfer.Source == null ||
                !(transfer.OfferSent || transfer.OfferSendPending) ||
                transfer.EndSent) return;

            if (frame.Offset > long.MaxValue)
            {
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            long creditThrough = (long)frame.Offset;
            long maximumGrant = Math.Min(transfer.TotalBytes,
                checked(transfer.NextSendOffset + CheckpointTransferCreditWindowBytes));
            if (creditThrough <= 0 || creditThrough > transfer.TotalBytes ||
                creditThrough > maximumGrant ||
                transfer.HasCredit && creditThrough < transfer.CreditThrough)
            {
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            if (transfer.HasCredit && creditThrough == transfer.CreditThrough) return;
            long previousCreditThrough = transfer.HasCredit
                ? transfer.CreditThrough : 0L;
            float previousTransferProgressAt = transfer.LastProgressAt;
            transfer.HasCredit = true;
            transfer.CreditThrough = creditThrough;
            transfer.LastProgressAt = Time.realtimeSinceStartup;
            // The first grant only opens the receiver window. Later strictly
            // advancing grants acknowledge persisted bytes from an earlier send.
            if (previousCreditThrough > 0 && creditThrough > previousCreditThrough &&
                transfer.NextSendOffset > 0)
                NoteRunningJoinCheckpointDataProgress(transfer,
                    previousTransferProgressAt);
            QueueNextHostCheckpointChunk(transfer);
        }

        private void HandleHostCheckpointPassiveResult(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (!TryGetCurrentHostCheckpointTransfer(sender, frame,
                    out HostCheckpointTransfer transfer)) return;
            if (frame.Result == CheckpointTransferPassiveResult.Refused)
            {
                RetireHostCheckpointTransfer(transfer, sendCancel: false,
                    ackFailure: CheckpointReplicaAckFailureReason.TransferRefused);
                return;
            }
            if (frame.Result == CheckpointTransferPassiveResult.PassiveReplicaInstalled)
            {
                if (!transfer.EndSent)
                {
                    if (transfer.EndSendPending)
                        transfer.PassiveInstalledReceivedPending = true;
                    else
                        RetireHostCheckpointTransfer(transfer, sendCancel: true);
                    return;
                }
                BeginHostCheckpointSelectionAgreement(transfer);
                if (!transfer.SelectionAgreementWaiting &&
                    IsRegisteredHostCheckpointTransfer(transfer))
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            if (frame.Result != CheckpointTransferPassiveResult.ExactReplicaAvailable)
                return;

            if (transfer.ExactReplicaClaimReceived)
            {
                // A replay is idempotent and does not extend the idle deadline.
                if (transfer.EndSent) return;
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            if (!(transfer.OfferSent || transfer.OfferSendPending) ||
                transfer.Source == null || transfer.Cursor == null ||
                transfer.EndSent || transfer.HasCredit || transfer.ReadPending ||
                transfer.EndSendPending || transfer.NextSendOffset != 0 ||
                transfer.PendingWorkTicket != null)
            {
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            transfer.ExactReplicaClaimReceived = true;
            transfer.LastProgressAt = Time.realtimeSinceStartup;
            if (!SendHostCheckpointEnd(transfer))
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
        }

        private void BeginHostCheckpointSelectionAgreement(
            HostCheckpointTransfer transfer)
        {
            if (transfer == null || transfer.Retired || transfer.SelectionAgreementWaiting ||
                !transfer.EndSent || transfer.SourceOwner == null ||
                !ReferenceEquals(transfer.SourceOwner, GetRegisteredHostSourceOwner(
                    transfer.Request?.Attempt)) ||
                !IsRegisteredHostCheckpointTransfer(transfer)) return;

            HostCheckpointSourceOwner owner = transfer.SourceOwner;
            AcceptedCheckpointTransferRequest request = transfer.Request;
            byte[] digest = owner.SelectionAgreementDigest;
            if (digest == null || digest.Length != 32 || owner.Source == null ||
                !owner.IsPassiveCurrent(this) || !transfer.IsPassiveCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.SourceOwner, owner) ||
                !ReferenceEquals(transfer.Request, request)) return;

            CheckpointTransferWorker.HostSourceCursor completedCursor = transfer.Cursor;
            transfer.Source = null;
            transfer.Cursor = null;
            transfer.SelectionAgreementDigest = (byte[])digest.Clone();
            transfer.SelectionAgreementWaiting = true;
            transfer.SelectionHeadSent = false;
            transfer.SelectionHeadSendPending = false;
            transfer.SelectionAcceptanceReceivedPending = false;
            transfer.PendingSelectionAcceptanceDigest = null;
            transfer.SelectionAgreementDeadlineAt = Time.realtimeSinceStartup +
                HostSelectionAgreementWaitSeconds;
            transfer.NextSelectionHeadRetryAt = Time.realtimeSinceStartup;
            transfer.SelectionHeadRetryCount = 0;
            transfer.PassiveInstalledReceivedPending = false;
            // The completed per-peer cursor is independent of the common H pin.
            // Release it on the worker before waiting for the peer's agreement.
            RetainOrQueueRetiredSource(transfer.TransferId, null, completedCursor);
            NoteHostPartyCheckpointSource(transfer);
            if (transfer.Retired || !transfer.IsPassiveCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.SourceOwner, owner) ||
                !ReferenceEquals(transfer.Request, request) ||
                !IsRegisteredHostCheckpointSourceOwner(owner) ||
                !ReferenceEquals(owner, GetRegisteredHostSourceOwner(request.Attempt)) ||
                !owner.IsPassiveCurrent(this) ||
                !transfer.SelectionAgreementWaiting ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest, digest)) return;
            // The party observer above can run callbacks, so the receipt is read
            // only now, from the same exact owner, request and pinned source the
            // rechecks just proved current.
            NoteRunningJoinCheckpointSelectionPhase(transfer);
            RecordServedCheckpointReceipt(request, owner);
            SendHostCheckpointSelectedHead(transfer);
        }

        /// <summary>
        /// Records, for this exact attempt and authenticated peer, the receipt of
        /// the checkpoint the host just served: the pinned source's reference and
        /// the digest of that peer's record in the served manifest (the manifest's
        /// content address of the record, never a hash of a live item or a decoded
        /// profile). The world-entry barrier judges the peer's Prepared report
        /// against it. A manifest with no record for the peer records nothing, and
        /// the barrier then refuses that member for want of an expectation.
        /// </summary>
        private static void RecordServedCheckpointReceipt(
            AcceptedCheckpointTransferRequest request, HostCheckpointSourceOwner owner)
        {
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                owner?.Source;
            CampaignRevisionReference reference = source?.Reference;
            CheckpointManifest manifest = source?.Manifest;
            if (request == null || reference == null || manifest == null ||
                !manifest.TryGetCharacter(request.Peer.m_SteamID,
                    out CheckpointCharacterReference record) || record?.State == null ||
                !WorldEntryInstalledReceipt.TryCreate(reference.CampaignId,
                    reference.Revision, reference.GetManifestHash(),
                    record.State.GetHash(), out WorldEntryInstalledReceipt served))
            {
                CoopMod.Logger.LogWarning("[ServedReceipt] No receipt was recorded for peer " +
                    (request == null ? 0UL : request.Peer.m_SteamID) +
                    ": the served checkpoint offers no record for it.");
                return;
            }
            if (!ServedCheckpointReceiptLedger.TryRecord(request.Session,
                    request.Attempt, request.Peer.m_SteamID, served))
                CoopMod.Logger.LogWarning("[ServedReceipt] The receipt served to peer " +
                    request.Peer.m_SteamID + " was not recorded (a different receipt is " +
                    "already on record for this attempt, or the attempt or session is no " +
                    "longer current); the barrier will refuse that member.");
        }

        private void HandleHostCheckpointSelectedHeadAccepted(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (!TryGetCurrentHostCheckpointTransfer(sender, frame,
                    out HostCheckpointTransfer transfer)) return;
            if (!transfer.SelectionAgreementWaiting ||
                transfer.SelectionAgreementDigest == null ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest,
                    frame.GetSelectionAgreementDigest())) return;
            if (Time.realtimeSinceStartup >= transfer.SelectionAgreementDeadlineAt)
                return;

            AcceptedCheckpointTransferRequest request = transfer.Request;
            HostCheckpointSourceOwner owner = transfer.SourceOwner;
            byte[] expected = transfer.SelectionAgreementDigest;
            bool exactAfterAuthentication = transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.Request, request) &&
                ReferenceEquals(transfer.SourceOwner, owner) &&
                owner != null && IsRegisteredHostCheckpointSourceOwner(owner) &&
                ReferenceEquals(owner, GetRegisteredHostSourceOwner(request.Attempt)) &&
                owner.IsPassiveCurrent(this) && transfer.SelectionAgreementWaiting &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest, expected) &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    frame.GetSelectionAgreementDigest(), expected) &&
                Time.realtimeSinceStartup < transfer.SelectionAgreementDeadlineAt;
            if (!exactAfterAuthentication) return;
            NoteHostPartyCheckpointAccepted(transfer);
            bool exactAfterPartyAcceptance = transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.Request, request) &&
                ReferenceEquals(transfer.SourceOwner, owner) &&
                owner != null && IsRegisteredHostCheckpointSourceOwner(owner) &&
                ReferenceEquals(owner, GetRegisteredHostSourceOwner(request.Attempt)) &&
                owner.IsPassiveCurrent(this) && transfer.SelectionAgreementWaiting &&
                transfer.SelectionAgreementDigest != null &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest, expected) &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    frame.GetSelectionAgreementDigest(), expected) &&
                Time.realtimeSinceStartup < transfer.SelectionAgreementDeadlineAt;
            if (!exactAfterPartyAcceptance) return;

            if (!transfer.SelectionHeadSent)
            {
                // During the initial reliable send, a synchronous test/native
                // callback can deliver the exact ACK before SendBinary returns.
                // Hold it against this row until that send's success fence passes.
                if (!transfer.SelectionHeadSendPending) return;
                transfer.SelectionAcceptanceReceivedPending = true;
                transfer.PendingSelectionAcceptanceDigest = (byte[])expected.Clone();
                return;
            }

            // Retiring this peer row queues no common source disposal because
            // the immutable attempt owner remains separately registered. The
            // agreement is noted first: the claim handler reads it after the row
            // is gone.
            NoteHostReturningClaimAgreement(transfer);
            if (!transfer.IsPassiveCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Request, request) ||
                !ReferenceEquals(transfer.SourceOwner, owner) ||
                !owner.IsPassiveCurrent(this) || !transfer.SelectionAgreementWaiting ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest, expected) ||
                Time.realtimeSinceStartup >= transfer.SelectionAgreementDeadlineAt)
                return;
            NoteRunningJoinCheckpointReadyPhase(transfer);
            RetireHostCheckpointTransfer(transfer, sendCancel: false);
        }

        private bool SendHostCheckpointSelectedHead(
            HostCheckpointTransfer transfer)
        {
            if (transfer == null || transfer.Retired ||
                !transfer.SelectionAgreementWaiting || transfer.SelectionHeadSendPending ||
                transfer.SourceOwner == null || transfer.SelectionAgreementDigest == null ||
                transfer.SelectionAgreementDigest.Length != 32 ||
                Time.realtimeSinceStartup >= transfer.SelectionAgreementDeadlineAt ||
                !IsRegisteredHostCheckpointTransfer(transfer)) return false;
            HostCheckpointSourceOwner owner = transfer.SourceOwner;
            AcceptedCheckpointTransferRequest request = transfer.Request;
            byte[] digest = (byte[])transfer.SelectionAgreementDigest.Clone();
            if (!transfer.IsCurrent(this) || !owner.IsCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !IsRegisteredHostCheckpointSourceOwner(owner) ||
                !ReferenceEquals(transfer.SourceOwner, owner) ||
                !ReferenceEquals(transfer.Request, request) ||
                !owner.IsPassiveCurrent(this) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    owner.SelectionAgreementDigest, digest) ||
                !CheckpointTransferMessageCodec.Frame.TryCreateSelectedHead(
                    transfer.TransferId, request.Attempt.LobbyId,
                    request.Attempt.HostSteamId, request.Attempt.SessionEpoch,
                    request.Attempt.WorldGenerationId, request.Attempt.LoadId,
                    request.Peer.m_SteamID, digest,
                    out CheckpointTransferMessageCodec.Frame frame)) return false;

            transfer.SelectionHeadSendPending = true;
            bool sent = TrySendCheckpointTransferFrame(request.Peer, frame,
                () => transfer.IsCurrent(this));
            bool exactAfterSend = sent && transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                IsRegisteredHostCheckpointSourceOwner(owner) &&
                ReferenceEquals(transfer.SourceOwner, owner) &&
                ReferenceEquals(transfer.Request, request) &&
                transfer.SelectionAgreementWaiting &&
                transfer.SelectionHeadSendPending &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest, digest) &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    owner.SelectionAgreementDigest, digest) &&
                Time.realtimeSinceStartup < transfer.SelectionAgreementDeadlineAt;
            if (!exactAfterSend)
            {
                if (IsRegisteredHostCheckpointTransfer(transfer) &&
                    ReferenceEquals(transfer.SourceOwner, owner) &&
                    ReferenceEquals(transfer.Request, request) &&
                    transfer.SelectionAgreementWaiting)
                {
                    transfer.SelectionHeadSendPending = false;
                    transfer.SelectionAcceptanceReceivedPending = false;
                    transfer.PendingSelectionAcceptanceDigest = null;
                    transfer.NextSelectionHeadRetryAt = Time.realtimeSinceStartup +
                        HostSelectionAgreementRetrySeconds;
                }
                return false;
            }

            transfer.SelectionHeadSendPending = false;
            transfer.SelectionHeadSent = true;
            transfer.SelectionHeadRetryCount++;
            transfer.NextSelectionHeadRetryAt = Time.realtimeSinceStartup +
                HostSelectionAgreementRetrySeconds;
            if (transfer.SelectionAcceptanceReceivedPending)
            {
                byte[] pendingDigest = transfer.PendingSelectionAcceptanceDigest;
                transfer.SelectionAcceptanceReceivedPending = false;
                transfer.PendingSelectionAcceptanceDigest = null;
                if (Time.realtimeSinceStartup < transfer.SelectionAgreementDeadlineAt &&
                    ReceivedCheckpointIdentitySupport.BytesEqual(pendingDigest, digest) &&
                    transfer.IsPassiveCurrent(this) &&
                    IsRegisteredHostCheckpointTransfer(transfer) &&
                    IsRegisteredHostCheckpointSourceOwner(owner) &&
                    ReferenceEquals(transfer.Request, request) &&
                    ReferenceEquals(transfer.SourceOwner, owner) &&
                    transfer.SelectionAgreementWaiting && transfer.SelectionHeadSent &&
                    ReceivedCheckpointIdentitySupport.BytesEqual(
                        transfer.SelectionAgreementDigest, digest))
                {
                    NoteHostReturningClaimAgreement(transfer);
                    if (transfer.IsPassiveCurrent(this) &&
                        IsRegisteredHostCheckpointTransfer(transfer) &&
                        IsRegisteredHostCheckpointSourceOwner(owner) &&
                        ReferenceEquals(transfer.Request, request) &&
                        ReferenceEquals(transfer.SourceOwner, owner) &&
                        owner.IsPassiveCurrent(this) &&
                        transfer.SelectionAgreementWaiting &&
                        transfer.SelectionHeadSent &&
                        ReceivedCheckpointIdentitySupport.BytesEqual(
                            transfer.SelectionAgreementDigest, digest) &&
                        Time.realtimeSinceStartup <
                            transfer.SelectionAgreementDeadlineAt)
                    {
                        NoteRunningJoinCheckpointReadyPhase(transfer);
                        RetireHostCheckpointTransfer(transfer, sendCancel: false);
                    }
                }
            }
            return true;
        }

        private bool ReceivedCheckpointTransferFrameMatches(
            HostCheckpointTransfer transfer, CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            return transfer != null && frame != null && sender == transfer.Request.Peer &&
                frame.Kind == CheckpointTransferMessageKind.SelectedHeadAccepted &&
                frame.TransferId == transfer.TransferId &&
                frame.LobbyId == transfer.Request.Attempt.LobbyId &&
                frame.HostSteamId == transfer.Request.Attempt.HostSteamId &&
                frame.SessionEpoch == transfer.Request.Attempt.SessionEpoch &&
                frame.WorldGenerationId == transfer.Request.Attempt.WorldGenerationId &&
                frame.LoadId == transfer.Request.Attempt.LoadId &&
                frame.ReceiverSteamId == transfer.Request.Peer.m_SteamID &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    transfer.SelectionAgreementDigest,
                    frame.GetSelectionAgreementDigest());
        }

        private HostCheckpointSourceOwner GetRegisteredHostSourceOwner(
            WorldEntryLoadAttempt attempt)
        {
            return attempt != null && hostCheckpointSourceOwners.TryGetValue(attempt,
                out HostCheckpointSourceOwner owner) && owner != null ? owner : null;
        }

        private bool TryGetCurrentHostCheckpointTransfer(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame,
            out HostCheckpointTransfer transfer)
        {
            transfer = null;
            if (frame == null || sender == CSteamID.Nil ||
                !hostCheckpointTransfers.TryGetValue(frame.TransferId,
                    out HostCheckpointTransfer candidate) || candidate == null ||
                candidate.Request.Peer != sender ||
                !MatchesHostCheckpointTransfer(candidate, frame)) return false;
            bool current = candidate.IsCurrent(this);
            if (!current || !IsRegisteredHostCheckpointTransfer(candidate) ||
                candidate.Request.Peer != sender ||
                !MatchesHostCheckpointTransfer(candidate, frame)) return false;
            bool passive = candidate.IsPassiveCurrent(this);
            if (!passive || !IsRegisteredHostCheckpointTransfer(candidate) ||
                candidate.Request.Peer != sender ||
                !MatchesHostCheckpointTransfer(candidate, frame)) return false;
            transfer = candidate;
            return true;
        }

        private static bool MatchesHostCheckpointTransfer(
            HostCheckpointTransfer transfer,
            CheckpointTransferMessageCodec.Frame frame)
        {
            WorldEntryLoadAttempt attempt = transfer?.Request?.Attempt;
            ActorOperationSessionBinding session = transfer?.Request?.Session;
            return attempt != null && session != null && frame != null &&
                frame.TransferId != Guid.Empty && frame.LobbyId == attempt.LobbyId &&
                frame.HostSteamId == attempt.HostSteamId &&
                frame.SessionEpoch == attempt.SessionEpoch &&
                frame.WorldGenerationId == attempt.WorldGenerationId &&
                frame.LoadId == attempt.LoadId &&
                frame.ReceiverSteamId == transfer.Request.Peer.m_SteamID &&
                frame.Reference == null;
        }

        private void QueueNextHostCheckpointChunk(HostCheckpointTransfer transfer)
        {
            if (transfer == null || transfer.Retired || transfer.Source == null ||
                transfer.Cursor == null || !transfer.OfferSent || transfer.ReadPending ||
                transfer.EndSent || !transfer.HasCredit ||
                transfer.NextSendOffset >= transfer.CreditThrough) return;
            if (!IsRegisteredHostCheckpointTransfer(transfer)) return;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                transfer.Source;
            CheckpointTransferWorker.HostSourceCursor cursor = transfer.Cursor;
            if (!transfer.IsCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Source, source) ||
                !ReferenceEquals(transfer.Cursor, cursor) || !transfer.OfferSent ||
                transfer.ReadPending || transfer.EndSent || !transfer.HasCredit ||
                transfer.NextSendOffset >= transfer.CreditThrough ||
                !transfer.IsPassiveCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Source, source) ||
                !ReferenceEquals(transfer.Cursor, cursor))
            {
                RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            var ticket = new CheckpointTransferWorkTicket();
            transfer.PendingWorkTicket = ticket;
            transfer.ReadPending = true;
            if (!CheckpointTransferWorker.TryQueueHostChunk(transfer.TransferId,
                    ticket, source, cursor, transfer.NextSendOffset))
            {
                if (IsRegisteredHostCheckpointTransfer(transfer) &&
                    ReferenceEquals(transfer.PendingWorkTicket, ticket))
                {
                    transfer.PendingWorkTicket = null;
                    transfer.ReadPending = false;
                }
            }
        }

        internal void PumpCheckpointTransferRuntime()
        {
            if (!ReferenceEquals(Instance, this)) return;
            if (HostReplicaAckProduction.HasLiveEntries)
                HostReplicaAckProduction.TryExpirePending(
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
            while (CheckpointTransferWorker.TryDequeueCompletion(
                       out CheckpointTransferWorker.Completion result))
            {
                if (result.Kind == CheckpointTransferWorkKind.PrepareHostSource ||
                    result.Kind == CheckpointTransferWorkKind.OpenHostCursor ||
                    result.Kind == CheckpointTransferWorkKind.ReadHostChunk ||
                    result.Kind == CheckpointTransferWorkKind.DisposeHostSource)
                    HandleHostCheckpointWorkerCompletion(result);
                else if (result.Kind == CheckpointTransferWorkKind.PersistHostReplicaAck)
                    HandleHostReplicaAckCompletion(result);
                else
                    SaveTransferManager.HandleCheckpointTransferWorkerCompletion(result);
            }

            for (int index = retiredCheckpointSources.Count - 1; index >= 0; index--)
            {
                RetiredHostSource retired = retiredCheckpointSources[index];
                if (CheckpointTransferWorker.TryQueueHostSourceDisposal(Guid.Empty,
                        retired.Source, retired.Cursor))
                    retiredCheckpointSources.RemoveAt(index);
            }

            var retiredOwners = new List<HostCheckpointSourceOwner>();
            foreach (HostCheckpointSourceOwner owner in
                     new List<HostCheckpointSourceOwner>(hostCheckpointSourceOwners.Values))
                if (!owner.IsCurrent(this)) retiredOwners.Add(owner);
            foreach (HostCheckpointSourceOwner owner in retiredOwners)
                RetireHostCheckpointSourceOwner(owner);
            // An attempt that ended takes its returning-claim decisions with it.
            PruneReturningClaimAttempts();

            var stale = new List<HostCheckpointTransfer>();
            foreach (HostCheckpointTransfer transfer in
                     new List<HostCheckpointTransfer>(hostCheckpointTransfers.Values))
                if (!transfer.IsCurrent(this)) stale.Add(transfer);
            foreach (HostCheckpointTransfer transfer in stale)
                RetireHostCheckpointTransfer(transfer, sendCancel: false);

            foreach (HostCheckpointTransfer transfer in
                     new List<HostCheckpointTransfer>(hostCheckpointTransfers.Values))
            {
                if (transfer.SelectionAgreementWaiting)
                {
                    float now = Time.realtimeSinceStartup;
                    if (now >= transfer.SelectionAgreementDeadlineAt)
                    {
                        RetireHostCheckpointTransfer(transfer, sendCancel: true,
                            ackFailure: CheckpointReplicaAckFailureReason.TransferTimedOut);
                    }
                    else if (!transfer.SelectionHeadSendPending &&
                        now >= transfer.NextSelectionHeadRetryAt)
                    {
                        SendHostCheckpointSelectedHead(transfer);
                    }
                    continue;
                }
                if (transfer.Cursor == null)
                {
                    float now = Time.realtimeSinceStartup;
                    if (transfer.SourceAdmission != null &&
                        ((transfer.SourcePreparationDeadline > 0f &&
                          now >= transfer.SourcePreparationDeadline) ||
                         (transfer.SourceOwner != null &&
                          transfer.SourceOwner.PreparationDeadline > 0f &&
                          now >= transfer.SourceOwner.PreparationDeadline)))
                    {
                        RetireHostCheckpointTransfer(transfer, sendCancel: true,
                            ackFailure: CheckpointReplicaAckFailureReason.TransferTimedOut);
                    }
                    else if (transfer.SourceAdmission == null &&
                        IsHostCheckpointSourceAdmissionOver(transfer, now))
                    {
                        SendCheckpointPassiveResult(transfer.Request, transfer.TransferId,
                            CheckpointTransferPassiveResult.Refused);
                        RetireHostCheckpointTransfer(transfer, sendCancel: false);
                    }
                    else if (transfer.PendingWorkTicket == null)
                    {
                        TryStartHostCheckpointSource(transfer);
                    }
                    continue;
                }
                if (Time.realtimeSinceStartup - transfer.LastProgressAt >=
                    HostTransferIdleSeconds)
                {
                    RetireHostCheckpointTransfer(transfer, sendCancel: true,
                        ackFailure: CheckpointReplicaAckFailureReason.TransferTimedOut);
                    continue;
                }
                QueueNextHostCheckpointChunk(transfer);
            }
        }

        /// <summary>
        /// The running-join newcomer route's hold on one request whose source
        /// is still missing. While that exact joiner's enrollment runs, or its
        /// committed continuation waits to be pinned, the row outlives the
        /// ordinary source-admission wait, bounded by the accepted join and
        /// the enrollment's own deadlines; a joiner that could not be enrolled
        /// is refused at once.
        /// </summary>
        partial void GetRunningJoinNewcomerSourceHold(
            AcceptedCheckpointTransferRequest request, ref bool held, ref bool refused);

        private bool IsHostCheckpointSourceAdmissionOver(HostCheckpointTransfer transfer,
            float now)
        {
            bool held = false;
            bool refused = false;
            if (transfer.Request != null && transfer.Request.IsRunningJoin)
                GetRunningJoinNewcomerSourceHold(transfer.Request, ref held, ref refused);
            return refused || (!held && now >= transfer.SourceAdmissionDeadline);
        }

        /// <summary>
        /// True while a host checkpoint source may still be prepared: that
        /// worker holds the selected store's leases, so a publication now
        /// would be busy. A cancelled ticket counts until its completion
        /// arrives, because the worker may still be running it.
        /// </summary>
        internal bool HasPendingHostCheckpointSourcePreparation()
        {
            if (retiredHostWorkTickets.Count > 0) return true;
            foreach (HostCheckpointSourceOwner owner in hostCheckpointSourceOwners.Values)
                if (owner != null && !owner.Retired && owner.PendingPreparationTicket != null)
                    return true;
            return false;
        }

        /// <summary>True once the exact attempt's source pinned exactly <paramref name="reference"/>.</summary>
        internal bool HasPinnedHostCheckpointSource(WorldEntryLoadAttempt attempt,
            CampaignRevisionReference reference)
        {
            return attempt != null && reference != null &&
                hostCheckpointSourceOwners.TryGetValue(attempt,
                    out HostCheckpointSourceOwner owner) &&
                owner != null && !owner.Retired && owner.Source != null &&
                owner.Reference != null && owner.Reference.Equals(reference);
        }

        private void HandleHostCheckpointAttemptSourceCompletion(
            CheckpointTransferWorker.Completion result)
        {
            HostCheckpointSourceOwner owner = null;
            foreach (HostCheckpointSourceOwner candidate in
                     hostCheckpointSourceOwners.Values)
            {
                if (candidate != null &&
                    ReferenceEquals(candidate.PendingPreparationTicket,
                        result?.HostTicket))
                {
                    owner = candidate;
                    break;
                }
            }
            if (owner == null || result == null ||
                !IsRegisteredHostCheckpointSourceOwner(owner) ||
                !ReferenceEquals(owner.PendingPreparationTicket, result.OwnerTicket) ||
                !ReferenceEquals(result.HostTicket, result.OwnerTicket) ||
                result.TransferId != Guid.Empty || result.Target == null ||
                !ReferenceEquals(result.Target, owner.Target))
            {
                if (result?.OwnerTicket != null)
                    retiredHostWorkTickets.Remove(result.OwnerTicket);
                RetainOrQueueRetiredSource(result?.TransferId ?? Guid.Empty,
                    result?.Source, result?.Cursor);
                return;
            }

            CheckpointTransferWorkTicket ticket = owner.PendingPreparationTicket;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource originalSource =
                owner.Source;
            CheckpointTransferWorker.HostSourceCursor originalSpare = owner.SpareCursor;
            LocalHostNativeReadCoordinator.CheckpointTransferAttemptSourceAdmission
                originalAdmission = owner.Admission;
            bool current = owner.IsCurrent(this);
            bool passive = current && IsRegisteredHostCheckpointSourceOwner(owner) &&
                ReferenceEquals(owner.PendingPreparationTicket, ticket) &&
                ReferenceEquals(owner.Source, originalSource) &&
                ReferenceEquals(owner.SpareCursor, originalSpare) &&
                ReferenceEquals(owner.Admission, originalAdmission) &&
                ReferenceEquals(result.Target, owner.Target) &&
                owner.IsPassiveCurrent(this);
            bool exactAfterCallbacks = passive &&
                IsRegisteredHostCheckpointSourceOwner(owner) &&
                ReferenceEquals(owner.PendingPreparationTicket, ticket) &&
                ReferenceEquals(owner.Source, originalSource) &&
                ReferenceEquals(owner.SpareCursor, originalSpare) &&
                ReferenceEquals(owner.Admission, originalAdmission) &&
                ReferenceEquals(ticket, result.OwnerTicket) &&
                ReferenceEquals(ticket, result.HostTicket) &&
                result.TransferId == Guid.Empty &&
                ReferenceEquals(result.Target, owner.Target);
            if (!exactAfterCallbacks)
            {
                RetireHostCheckpointSourceOwner(owner, ticket);
                retiredHostWorkTickets.Remove(ticket);
                RetainOrQueueRetiredSource(Guid.Empty, result.Source, result.Cursor);
                return;
            }

            // A released native bootstrap source serves exactly its published
            // H2, and a running-join newcomer exactly its enrollment's
            // continuation; a head that moved past it is refused, never
            // substituted.
            CampaignRevisionReference expectedReference =
                owner.Admission?.ExpectedReference;
            if (result.Failure != CheckpointTransferWorkFailure.None ||
                result.Source == null || result.Reference == null ||
                (expectedReference != null &&
                 !expectedReference.Equals(result.Reference)) ||
                result.Cursor == null || !ReferenceEquals(result.Cursor.Source,
                    result.Source) || result.ContainerLength <= 0 ||
                result.ContainerDigest?.Length != 32 || result.WitnessBytes == null ||
                result.IdentitySupportBytes == null ||
                result.IdentitySupportDigest?.Length != 32 ||
                result.ContainerLength >
                    (long)CheckpointTransferMessageCodec.MaximumContainerBytes)
            {
                RetireHostCheckpointSourceOwner(owner, ticket);
                retiredHostWorkTickets.Remove(ticket);
                RefuseHostTransfersForSourceOwner(owner);
                // The preparation result has not been adopted by the common
                // owner yet. Retiring its ticket therefore cannot release
                // these newly opened source/cursor resources.
                RetainOrQueueRetiredSource(Guid.Empty, result.Source, result.Cursor);
                return;
            }

            owner.Source = result.Source;
            owner.SpareCursor = result.Cursor;
            owner.Reference = result.Reference;
            owner.TotalBytes = result.ContainerLength;
            owner.Digest = (byte[])result.ContainerDigest.Clone();
            owner.Witness = (byte[])result.WitnessBytes.Clone();
            owner.IdentitySupport = (byte[])result.IdentitySupportBytes.Clone();
            owner.IdentitySupportDigest =
                (byte[])result.IdentitySupportDigest.Clone();
            if (!TryComputeHostCheckpointSelectionAgreementDigest(owner.Attempt,
                    owner.Reference, (ulong)owner.TotalBytes, owner.Digest,
                    owner.Witness, owner.IdentitySupportDigest,
                    out byte[] agreementDigest))
            {
                owner.Source = result.Source;
                owner.SpareCursor = result.Cursor;
                RetireHostCheckpointSourceOwner(owner, ticket);
                retiredHostWorkTickets.Remove(ticket);
                RefuseHostTransfersForSourceOwner(owner);
                return;
            }
            owner.SelectionAgreementDigest = agreementDigest;
            owner.PendingPreparationTicket = null;
            retiredHostWorkTickets.Remove(ticket);

            foreach (HostCheckpointTransfer transfer in
                     new List<HostCheckpointTransfer>(hostCheckpointTransfers.Values))
            {
                if (!ReferenceEquals(transfer.SourceOwner, owner) ||
                    transfer.Cursor != null || transfer.CursorOpenPending ||
                    transfer.PendingWorkTicket != null ||
                    !IsRegisteredHostCheckpointTransfer(transfer)) continue;
                TryAssignOrQueueHostCursor(transfer, owner);
            }
        }

        private void RefuseHostTransfersForSourceOwner(
            HostCheckpointSourceOwner owner)
        {
            var matching = new List<HostCheckpointTransfer>();
            foreach (HostCheckpointTransfer transfer in hostCheckpointTransfers.Values)
                if (ReferenceEquals(transfer.SourceOwner, owner)) matching.Add(transfer);
            foreach (HostCheckpointTransfer transfer in matching)
            {
                if (!IsRegisteredHostCheckpointTransfer(transfer)) continue;
                AcceptedCheckpointTransferRequest request = transfer.Request;
                Guid transferId = transfer.TransferId;
                SendCheckpointPassiveResult(request, transferId,
                    CheckpointTransferPassiveResult.Refused);
                if (IsRegisteredHostCheckpointTransfer(transfer) &&
                    ReferenceEquals(transfer.Request, request))
                    RetireHostCheckpointTransfer(transfer, sendCancel: false);
            }
        }

        private void HandleHostCheckpointWorkerCompletion(
            CheckpointTransferWorker.Completion result)
        {
            if (result.Kind == CheckpointTransferWorkKind.PrepareHostSource &&
                result.TransferId == Guid.Empty)
            {
                HandleHostCheckpointAttemptSourceCompletion(result);
                return;
            }
            if (result.Kind == CheckpointTransferWorkKind.DisposeHostSource)
            {
                if (result.Failure != CheckpointTransferWorkFailure.None)
                    RetainOrQueueRetiredSource(result.TransferId, result.Source, result.Cursor);
                return;
            }
            if (!hostCheckpointTransfers.TryGetValue(result.TransferId,
                    out HostCheckpointTransfer transfer) || transfer == null ||
                transfer.Retired)
            {
                bool retiredTicket = result.OwnerTicket != null &&
                    retiredHostWorkTickets.Remove(result.OwnerTicket);
                if (!(retiredTicket &&
                    result.Kind == CheckpointTransferWorkKind.ReadHostChunk))
                    RetainStaleHostCompletionIfUnowned(result);
                return;
            }
            CheckpointTransferWorkTicket ticket = transfer.PendingWorkTicket;
            AcceptedCheckpointTransferRequest originalRequest = transfer.Request;
            LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission
                originalAdmission = transfer.SourceAdmission;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource
                originalSource = transfer.Source;
            CheckpointTransferWorker.HostSourceCursor originalCursor = transfer.Cursor;
            bool exactWork = ticket != null && result.OwnerTicket != null &&
                ReferenceEquals(ticket, result.OwnerTicket) &&
                ReferenceEquals(ticket, result.HostTicket) &&
                result.TransferId == transfer.TransferId;
            if (exactWork && result.Kind == CheckpointTransferWorkKind.PrepareHostSource)
                exactWork = transfer.Source == null && transfer.Cursor == null &&
                    result.Target != null && ReferenceEquals(result.Target,
                        transfer.StorageTarget);
            else if (exactWork && result.Kind == CheckpointTransferWorkKind.OpenHostCursor)
                exactWork = transfer.CursorOpenPending && transfer.Source == null &&
                    transfer.Cursor == null && transfer.SourceOwner != null &&
                    ReferenceEquals(result.Source, transfer.SourceOwner.Source) &&
                    result.Cursor != null;
            else if (exactWork && result.Kind == CheckpointTransferWorkKind.ReadHostChunk)
                exactWork = transfer.ReadPending && transfer.Source != null &&
                    transfer.Cursor != null && ReferenceEquals(result.Source,
                        transfer.Source) && ReferenceEquals(result.Cursor, transfer.Cursor);
            else
                exactWork = false;

            if (!exactWork)
            {
                bool sameConsumedTicket = ticket != null &&
                    ReferenceEquals(ticket, result.OwnerTicket) &&
                    result.TransferId == transfer.TransferId;
                if (sameConsumedTicket)
                {
                    // A malformed completion can still consume the unique
                    // pending ticket. Retire only that exact row/ticket and
                    // release any result resources that were not row-owned.
                    RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                        originalRequest, originalAdmission, originalSource,
                        originalCursor, sendCancel: false);
                    return;
                }
                bool retiredTicket = result.OwnerTicket != null &&
                    retiredHostWorkTickets.Remove(result.OwnerTicket);
                // This completion may belong to an older row that was retired
                // and replaced under the same peer-supplied TransferId. The old
                // row already queued its Read source/cursor for disposal. Never
                // retire the currently registered successor based on resource
                // aliasing alone.
                if (!(retiredTicket &&
                    result.Kind == CheckpointTransferWorkKind.ReadHostChunk))
                    RetainStaleHostCompletionIfUnowned(result);
                return;
            }

            // These observers may reenter request handling and replace this row
            // or its work ticket. The exact ticket/source/target is checked again
            // after both callback-capable admission and passive lifetime closure.
            bool current = transfer.IsCurrent(this);
            bool passive = current && IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.PendingWorkTicket, ticket) &&
                ReferenceEquals(transfer.Request, originalRequest) &&
                ReferenceEquals(transfer.SourceAdmission, originalAdmission) &&
                (result.Kind != CheckpointTransferWorkKind.PrepareHostSource ||
                    ReferenceEquals(transfer.StorageTarget, result.Target)) &&
                (result.Kind != CheckpointTransferWorkKind.OpenHostCursor ||
                    transfer.CursorOpenPending && transfer.SourceOwner != null &&
                    ReferenceEquals(transfer.SourceOwner.Source, result.Source)) &&
                (result.Kind != CheckpointTransferWorkKind.ReadHostChunk ||
                    ReferenceEquals(transfer.Source, result.Source) &&
                    ReferenceEquals(transfer.Cursor, result.Cursor)) &&
                transfer.IsPassiveCurrent(this);
            bool exactAfterCallbacks = passive &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.PendingWorkTicket, ticket) &&
                ReferenceEquals(transfer.Request, originalRequest) &&
                ReferenceEquals(transfer.SourceAdmission, originalAdmission) &&
                ReferenceEquals(ticket, result.OwnerTicket) &&
                ReferenceEquals(ticket, result.HostTicket) &&
                result.TransferId == transfer.TransferId &&
                (result.Kind != CheckpointTransferWorkKind.PrepareHostSource ||
                    ReferenceEquals(transfer.StorageTarget, result.Target) &&
                    transfer.Source == null && transfer.Cursor == null) &&
                (result.Kind != CheckpointTransferWorkKind.OpenHostCursor ||
                    transfer.CursorOpenPending && transfer.Source == null &&
                    transfer.Cursor == null && transfer.SourceOwner != null &&
                    ReferenceEquals(transfer.SourceOwner.Source, result.Source)) &&
                (result.Kind != CheckpointTransferWorkKind.ReadHostChunk ||
                    transfer.ReadPending && ReferenceEquals(transfer.Source, result.Source) &&
                    ReferenceEquals(transfer.Cursor, result.Cursor));
            if (!exactAfterCallbacks)
            {
                RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                    originalRequest, originalAdmission, originalSource,
                    originalCursor, sendCancel: false);
                return;
            }

            if (result.Kind == CheckpointTransferWorkKind.PrepareHostSource)
            {
                if (result.Failure != CheckpointTransferWorkFailure.None ||
                    result.Source == null || result.Reference == null ||
                    result.Cursor == null || !ReferenceEquals(result.Cursor.Source, result.Source) ||
                    result.ContainerLength <= 0 || result.ContainerDigest?.Length != 32 ||
                    result.WitnessBytes == null || result.IdentitySupportBytes == null ||
                    result.IdentitySupportDigest?.Length != 32 ||
                    result.ContainerLength >
                        (long)CheckpointTransferMessageCodec.MaximumContainerBytes)
                {
                    AcceptedCheckpointTransferRequest request = transfer.Request;
                    RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                        originalRequest, originalAdmission, originalSource,
                        originalCursor, sendCancel: false);
                    SendCheckpointPassiveResult(request, result.TransferId,
                        CheckpointTransferPassiveResult.Refused);
                    return;
                }
                transfer.Source = result.Source;
                transfer.Cursor = result.Cursor;
                transfer.Reference = result.Reference;
                transfer.TotalBytes = result.ContainerLength;
                transfer.Digest = result.ContainerDigest;
                transfer.Witness = result.WitnessBytes;
                transfer.IdentitySupport = result.IdentitySupportBytes;
                transfer.IdentitySupportDigest = result.IdentitySupportDigest;
                if (!TryComputeHostCheckpointSelectionAgreementDigest(
                        transfer.Request.Attempt, transfer.Reference,
                        (ulong)transfer.TotalBytes, transfer.Digest,
                        transfer.Witness, transfer.IdentitySupportDigest,
                        out byte[] agreementDigest))
                {
                    RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                        originalRequest, originalAdmission, originalSource,
                        originalCursor, sendCancel: true);
                    return;
                }
                transfer.SelectionAgreementDigest = agreementDigest;
                transfer.PendingWorkTicket = null;
                if (!IsRegisteredHostCheckpointTransfer(transfer) ||
                    !ReferenceEquals(transfer.Source, result.Source) ||
                    !ReferenceEquals(transfer.Cursor, result.Cursor))
                {
                    RetainStaleHostCompletionIfUnowned(result);
                    return;
                }
                SendHostCheckpointOffer(transfer);
                return;
            }

            if (result.Kind == CheckpointTransferWorkKind.OpenHostCursor)
            {
                HostCheckpointSourceOwner owner = transfer.SourceOwner;
                if (result.Failure != CheckpointTransferWorkFailure.None ||
                    owner == null || result.Source == null || result.Cursor == null ||
                    !ReferenceEquals(result.Source, owner.Source) ||
                    result.ContainerLength != owner.TotalBytes ||
                    !Equals(result.Reference, owner.Reference) ||
                    !owner.IsPassiveCurrent(this))
                {
                    RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                        originalRequest, originalAdmission, originalSource,
                        originalCursor, sendCancel: false);
                    return;
                }
                transfer.PendingWorkTicket = null;
                transfer.CursorOpenPending = false;
                AttachHostSourceToTransfer(transfer, owner, result.Cursor);
                if (!IsRegisteredHostCheckpointTransfer(transfer) ||
                    !ReferenceEquals(transfer.Cursor, result.Cursor))
                {
                    RetainStaleHostCompletionIfUnowned(result);
                    return;
                }
                SendHostCheckpointOffer(transfer);
                return;
            }

            if (result.Kind != CheckpointTransferWorkKind.ReadHostChunk) return;
            if (result.Failure != CheckpointTransferWorkFailure.None ||
                result.ChunkBytes == null || result.ChunkBytes.Length == 0 ||
                result.Offset != transfer.NextSendOffset ||
                transfer.Cursor.Position != checked(result.Offset + result.ChunkBytes.Length) ||
                result.Offset + result.ChunkBytes.Length > transfer.CreditThrough ||
                !CheckpointTransferMessageCodec.Frame.TryCreateChunk(
                    transfer.TransferId, transfer.Request.Attempt.LobbyId,
                    transfer.Request.Attempt.HostSteamId,
                    transfer.Request.Attempt.SessionEpoch,
                    transfer.Request.Attempt.WorldGenerationId,
                    transfer.Request.Attempt.LoadId,
                    transfer.Request.Peer.m_SteamID, (ulong)result.Offset,
                    result.ChunkBytes, out CheckpointTransferMessageCodec.Frame frame) ||
                !TrySendCheckpointTransferFrame(transfer.Request.Peer, frame,
                    () => transfer.IsCurrent(this)))
            {
                RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                    originalRequest, originalAdmission, originalSource,
                    originalCursor, sendCancel: true);
                return;
            }

            bool sendStillOwned = transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.PendingWorkTicket, ticket) &&
                ReferenceEquals(ticket, result.OwnerTicket) &&
                ReferenceEquals(ticket, result.HostTicket) && transfer.ReadPending &&
                ReferenceEquals(transfer.Source, result.Source) &&
                ReferenceEquals(transfer.Cursor, result.Cursor) &&
                transfer.NextSendOffset == result.Offset &&
                result.TransferId == transfer.TransferId;
            if (!sendStillOwned)
            {
                RejectConsumedHostCheckpointCompletion(transfer, result, ticket,
                    originalRequest, originalAdmission, originalSource,
                    originalCursor, sendCancel: false);
                return;
            }

            transfer.PendingWorkTicket = null;
            transfer.ReadPending = false;
            long previousSendOffset = transfer.NextSendOffset;
            float previousTransferProgressAt = transfer.LastProgressAt;
            transfer.NextSendOffset = checked(result.Offset + result.ChunkBytes.Length);
            transfer.LastProgressAt = Time.realtimeSinceStartup;
            if (transfer.NextSendOffset > previousSendOffset)
                NoteRunningJoinCheckpointDataProgress(transfer,
                    previousTransferProgressAt);
            if (transfer.NextSendOffset == transfer.TotalBytes)
            {
                if (!SendHostCheckpointEnd(transfer))
                {
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
                    return;
                }
            }
            else
            {
                QueueNextHostCheckpointChunk(transfer);
            }
        }

        private void RejectConsumedHostCheckpointCompletion(
            HostCheckpointTransfer transfer,
            CheckpointTransferWorker.Completion result,
            CheckpointTransferWorkTicket consumedTicket,
            AcceptedCheckpointTransferRequest originalRequest,
            LocalHostNativeReadCoordinator.CheckpointTransferSourceAdmission
                originalAdmission,
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource originalSource,
            CheckpointTransferWorker.HostSourceCursor originalCursor,
            bool sendCancel)
        {
            if (result == null) return;

            bool resultWasOwnedByOriginalRead =
                result.Kind == CheckpointTransferWorkKind.ReadHostChunk &&
                originalSource != null && originalCursor != null &&
                ReferenceEquals(result.Source, originalSource) &&
                ReferenceEquals(result.Cursor, originalCursor);
            bool exactPendingRow = consumedTicket != null &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.PendingWorkTicket, consumedTicket) &&
                ReferenceEquals(transfer.Request, originalRequest) &&
                ReferenceEquals(transfer.SourceAdmission, originalAdmission) &&
                ReferenceEquals(result.OwnerTicket, consumedTicket) &&
                result.TransferId == transfer.TransferId;
            bool rowRetirementAlreadyOwnsResult = transfer != null && transfer.Retired &&
                resultWasOwnedByOriginalRead;

            if (exactPendingRow)
            {
                // The completed ticket is being consumed now. Retirement must
                // not put it back in the stale-ticket table; only the exact
                // captured row and its pending ticket can be retired here.
                RetireHostCheckpointTransfer(transfer, sendCancel,
                    consumedTicket);
                rowRetirementAlreadyOwnsResult |= resultWasOwnedByOriginalRead;
            }

            // A Read result whose exact row was already retired has had its
            // cursor/source queued by that retirement. Prepare results have not
            // yet been attached to the row, so their source/cursor still need
            // ownership transfer even when a callback retired the row first.
            if (!rowRetirementAlreadyOwnsResult)
                RetainStaleHostCompletionIfUnowned(result);

            // This exact work item has no future completion to discharge its
            // retirement marker. Removing only the captured ticket cannot
            // settle a successor operation that replaced the row's ticket.
            if (consumedTicket != null)
                retiredHostWorkTickets.Remove(consumedTicket);
        }

        private void RetainStaleHostCompletionIfUnowned(
            CheckpointTransferWorker.Completion result)
        {
            if (result == null || (result.Source == null && result.Cursor == null)) return;

            // OpenHostCursor and ReadHostChunk carry a row-specific cursor over
            // an attempt-wide shared source. Another row retaining that source
            // does not own this completion's cursor; only exact cursor identity
            // can establish that it was already adopted or queued for release.
            if (result.Kind == CheckpointTransferWorkKind.OpenHostCursor ||
                result.Kind == CheckpointTransferWorkKind.ReadHostChunk)
            {
                if (result.Cursor != null)
                {
                    foreach (HostCheckpointTransfer active in hostCheckpointTransfers.Values)
                        if (ReferenceEquals(active.Cursor, result.Cursor)) return;
                    foreach (HostCheckpointSourceOwner active in hostCheckpointSourceOwners.Values)
                        if (ReferenceEquals(active.SpareCursor, result.Cursor)) return;
                    RetainOrQueueRetiredSource(result.TransferId, null, result.Cursor);
                }
                return;
            }

            foreach (HostCheckpointTransfer active in hostCheckpointTransfers.Values)
                if ((result.Source != null && ReferenceEquals(active.Source, result.Source)) ||
                    (result.Cursor != null && ReferenceEquals(active.Cursor, result.Cursor))) return;
            foreach (HostCheckpointSourceOwner active in hostCheckpointSourceOwners.Values)
                if ((result.Source != null && ReferenceEquals(active.Source, result.Source)) ||
                    (result.Cursor != null && ReferenceEquals(active.SpareCursor, result.Cursor))) return;
            RetainOrQueueRetiredSource(result.TransferId, result.Source, result.Cursor);
        }

        private void SendHostCheckpointOffer(HostCheckpointTransfer transfer)
        {
            if (transfer != null && (transfer.OfferSent || transfer.OfferSendPending)) return;
            if (transfer == null || transfer.Source == null ||
                !IsRegisteredHostCheckpointTransfer(transfer))
            {
                if (transfer != null && IsRegisteredHostCheckpointTransfer(transfer))
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                transfer.Source;
            CheckpointTransferWorker.HostSourceCursor cursor = transfer.Cursor;
            AcceptedCheckpointTransferRequest request = transfer.Request;
            CheckpointTransferMessageCodec.Frame offer = null;
            bool rosterRefused = false;
            bool offerCreated = transfer.IsCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.Source, source) &&
                ReferenceEquals(transfer.Cursor, cursor) &&
                ReferenceEquals(transfer.Request, request) &&
                !transfer.OfferSent && !transfer.EndSent &&
                TryCreateHostCheckpointOffer(transfer, out offer, out rosterRefused);
            if (!offerCreated ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !request.IsPassiveCurrent())
            {
                if (rosterRefused && IsRegisteredHostCheckpointTransfer(transfer) &&
                    request.IsCurrent() && request.IsPassiveCurrent())
                {
                    // The transport is authenticated, and a required peer's live
                    // frozen ACK context no longer describes these exact bytes.
                    // Refuse explicitly so the receiver ends its load instead of
                    // waiting out the request deadline. Nonmembers are offered the
                    // bytes without ACK context; an absent roster is unknown.
                    SendCheckpointPassiveResult(request, transfer.TransferId,
                        CheckpointTransferPassiveResult.Refused);
                    if (IsRegisteredHostCheckpointTransfer(transfer))
                        RetireHostCheckpointTransfer(transfer, sendCancel: false,
                            ackFailure: CheckpointReplicaAckFailureReason.TransferRefused);
                    return;
                }
                if (IsRegisteredHostCheckpointTransfer(transfer))
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
                return;
            }
            transfer.OfferSendPending = true;
            bool sent = TrySendCheckpointTransferFrame(request.Peer, offer,
                () => transfer.IsCurrent(this));
            bool stillOwned = sent && transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.Source, source) &&
                ReferenceEquals(transfer.Cursor, cursor) &&
                ReferenceEquals(transfer.Request, request) &&
                transfer.OfferSendPending && !transfer.OfferSent && !transfer.EndSent;
            if (!stillOwned)
            {
                if (IsRegisteredHostCheckpointTransfer(transfer))
                {
                    transfer.OfferSendPending = false;
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
                }
                return;
            }
            transfer.OfferSendPending = false;
            transfer.OfferSent = true;
            transfer.LastProgressAt = Time.realtimeSinceStartup;
        }

        // The offer of one pinned source. A peer named by a live frozen roster gets
        // ACK context only when the frozen package and transfer digests still
        // describe these exact bytes; a required peer with mismatched digests is
        // refused. An authenticated admitted peer outside that historical roster
        // still receives a context-less offer. An absent roster is unknown and also
        // carries no context.
        private static bool TryCreateHostCheckpointOffer(HostCheckpointTransfer transfer,
            out CheckpointTransferMessageCodec.Frame offer, out bool rosterRefused)
        {
            offer = null;
            rosterRefused = false;
            AcceptedCheckpointTransferRequest request = transfer.Request;
            WorldEntryLoadAttempt attempt = request.Attempt;
            // A host restarted after a freeze has no live ACK entry. Adopt the
            // durable roster for this exact revision before offering, so the
            // offer carries the frozen ACK session and a resumed report can reach
            // its durable peer record.
            byte[] legacyOrigin = null;
            if (transfer.StorageTarget != null && transfer.Reference != null)
            {
                // A missing record is optional. Existing storage must be safe
                // to read, and its bounded frame header must name this exact
                // campaign before ACK roster adoption or offer publication.
                // Full GKLO evidence and ancestry checks remain receiver-side.
                if (!TryReadHostCheckpointOfferLegacyOrigin(
                        transfer.StorageTarget.CatalogRoot,
                        transfer.Reference.CampaignId, transfer.StorageTarget.Files,
                        out legacyOrigin))
                    return false;
            }
            if (transfer.StorageTarget != null && request.Session != null &&
                !HostReplicaAckProduction.Owner.TryGetOffer(transfer.Reference, out _))
            {
                string ackStoreRoot = CheckpointReplicaInstallStore.StoreRootPath(
                    transfer.StorageTarget.CatalogRoot, transfer.StorageTarget.StoreId);
                // The owner may call this fence from the checkpoint worker while a
                // report is applied. Use the lock-protected application session,
                // never a Steam/Unity closure whose state is main-thread only.
                ActorOperationSessionBinding ackSession = request.Session;
                HostReplicaAckProduction.TryAdoptDurableRoster(ackStoreRoot,
                    transfer.Reference, ackSession,
                    () => ActorOperationSession.TryGetCurrent(ackSession.LobbyId,
                        ackSession.LocalActorSteamId, ackSession.HostSteamId,
                        out ActorOperationSessionBinding live, out _) &&
                        ReferenceEquals(live, ackSession),
                    transfer.StorageTarget.Files,
                    out CheckpointReplicaAckFailure _);
            }
            // A frozen ACK roster records who was required when this revision was
            // published; it is not a transfer ACL. Current transport admission
            // already authenticated the peer. Only a required peer may receive
            // ACK context, and that context is withheld by refusing the transfer
            // when the frozen package/transfer identity no longer matches.
            if (HostReplicaAckProduction.Owner.TryGetOffer(transfer.Reference, out _))
            {
                if (HostReplicaAckProduction.Owner.TryGetOfferForPeer(transfer.Reference,
                        request.Peer.m_SteamID, out _))
                {
                    if (!HostReplicaAckProduction.TryDescribeOffer(transfer.Reference,
                            request.Peer.m_SteamID, (ulong)transfer.TotalBytes, transfer.Digest,
                            out CheckpointReplicaAckOfferContext frozenContext))
                    {
                        rosterRefused = true;
                        return false;
                    }
                    return CheckpointTransferMessageCodec.Frame.TryCreateOffer(
                        transfer.TransferId, attempt.LobbyId, attempt.HostSteamId,
                        attempt.SessionEpoch, attempt.WorldGenerationId, attempt.LoadId,
                        request.Peer.m_SteamID, transfer.Reference, (ulong)transfer.TotalBytes,
                        transfer.Digest, transfer.Witness, transfer.IdentitySupport,
                        frozenContext.SessionId, frozenContext.GetPackageDigest(),
                        frozenContext.GetTransferDigest(), legacyOrigin, out offer);
                }
            }
            return CheckpointTransferMessageCodec.Frame.TryCreateOffer(
                transfer.TransferId, attempt.LobbyId, attempt.HostSteamId,
                attempt.SessionEpoch, attempt.WorldGenerationId, attempt.LoadId,
                request.Peer.m_SteamID, transfer.Reference, (ulong)transfer.TotalBytes,
                transfer.Digest, transfer.Witness, transfer.IdentitySupport,
                legacyOrigin, out offer);
        }

        /// <summary>
        /// Loads the optional offer-side origin bytes and verifies the exact
        /// bounded transfer-frame contract before any ACK roster side effect.
        /// A present record with a foreign campaign, unsupported header, or
        /// malformed frame refuses the offer; only genuine absence is omitted.
        /// Semantic evidence and ancestry are checked by the receiving
        /// campaign-enrollment path.
        /// </summary>
        internal static bool TryReadHostCheckpointOfferLegacyOrigin(
            string catalogRoot, Guid campaignId, ICheckpointPublicationFiles files,
            out byte[] legacyOrigin)
        {
            legacyOrigin = null;
            if (campaignId == Guid.Empty ||
                !LegacyOriginTransferFile.TryReadOptionalForOffer(catalogRoot,
                    campaignId, files, out byte[] candidate) ||
                !CheckpointTransferMessageCodec.IsOptionalLegacyOriginForCampaign(
                    candidate, campaignId))
                return false;
            legacyOrigin = candidate;
            return true;
        }

        private static bool TryComputeHostCheckpointSelectionAgreementDigest(
            WorldEntryLoadAttempt attempt, CampaignRevisionReference reference,
            ulong containerLength, byte[] containerDigest, byte[] witnessBytes,
            byte[] identitySupportDigest, out byte[] agreementDigest)
        {
            agreementDigest = null;
            if (attempt == null) return false;
            byte[] descriptor;
            try { descriptor = WorldEntryLoadCodec.WriteStart(attempt); }
            catch (Exception) { return false; }
            return CheckpointTransferMessageCodec.TryComputeSelectionAgreementDigest(
                descriptor, reference, containerLength, containerDigest, witnessBytes,
                identitySupportDigest, out agreementDigest);
        }

        private bool SendHostCheckpointEnd(HostCheckpointTransfer transfer)
        {
            if (transfer == null || transfer.EndSent || transfer.EndSendPending ||
                !(transfer.OfferSent || transfer.OfferSendPending) ||
                transfer.Source == null || !IsRegisteredHostCheckpointTransfer(transfer))
                return false;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                transfer.Source;
            CheckpointTransferWorker.HostSourceCursor cursor = transfer.Cursor;
            AcceptedCheckpointTransferRequest request = transfer.Request;
            if (!transfer.IsCurrent(this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !ReferenceEquals(transfer.Source, source) ||
                !ReferenceEquals(transfer.Cursor, cursor) ||
                !ReferenceEquals(transfer.Request, request) ||
                !(transfer.OfferSent || transfer.OfferSendPending) ||
                !CheckpointTransferMessageCodec.Frame.TryCreateEnd(
                    transfer.TransferId, transfer.Request.Attempt.LobbyId,
                    transfer.Request.Attempt.HostSteamId,
                    transfer.Request.Attempt.SessionEpoch,
                    transfer.Request.Attempt.WorldGenerationId,
                    transfer.Request.Attempt.LoadId,
                    request.Peer.m_SteamID,
                    (ulong)transfer.TotalBytes, transfer.Digest,
                    out CheckpointTransferMessageCodec.Frame end) ||
                !request.IsPassiveCurrent()) return false;
            transfer.EndSendPending = true;
            bool sent = TrySendCheckpointTransferFrame(request.Peer, end,
                () => transfer.IsCurrent(this));
            // A synchronous test/transport callback can deliver the receiver's
            // response before SendBinary returns. That exact End proves it was
            // accepted, and the callback may already have retired this row.
            if (!IsRegisteredHostCheckpointTransfer(transfer)) return sent;
            bool stillOwned = sent && transfer.IsPassiveCurrent(this) &&
                IsRegisteredHostCheckpointTransfer(transfer) &&
                ReferenceEquals(transfer.Source, source) &&
                ReferenceEquals(transfer.Cursor, cursor) &&
                ReferenceEquals(transfer.Request, request) &&
                transfer.EndSendPending && !transfer.EndSent;
            if (!stillOwned)
            {
                if (IsRegisteredHostCheckpointTransfer(transfer))
                    transfer.EndSendPending = false;
                return false;
            }
            transfer.EndSendPending = false;
            float previousTransferProgressAt = transfer.LastProgressAt;
            transfer.EndSent = true;
            transfer.LastProgressAt = Time.realtimeSinceStartup;
            NoteRunningJoinCheckpointEndSent(transfer,
                previousTransferProgressAt);
            if (transfer.PassiveInstalledReceivedPending)
            {
                transfer.PassiveInstalledReceivedPending = false;
                BeginHostCheckpointSelectionAgreement(transfer);
                if (!transfer.SelectionAgreementWaiting &&
                    IsRegisteredHostCheckpointTransfer(transfer))
                    RetireHostCheckpointTransfer(transfer, sendCancel: true);
            }
            return true;
        }

        private void SendCheckpointPassiveResult(
            AcceptedCheckpointTransferRequest request, Guid transferId,
            CheckpointTransferPassiveResult result)
        {
            if (request == null || transferId == Guid.Empty || !request.IsCurrent()) return;
            if (!CheckpointTransferMessageCodec.Frame.TryCreatePassiveResult(
                    transferId, request.Attempt.LobbyId,
                    request.Attempt.HostSteamId, request.Attempt.SessionEpoch,
                    request.Attempt.WorldGenerationId, request.Attempt.LoadId,
                    request.Peer.m_SteamID, result,
                    out CheckpointTransferMessageCodec.Frame frame)) return;
            TrySendCheckpointTransferFrame(request.Peer, frame,
                request.IsCurrent);
        }

        private void SendCheckpointCancel(AcceptedCheckpointTransferRequest request,
            Guid transferId, CheckpointTransferCancelReason reason)
        {
            if (request == null || transferId == Guid.Empty || !request.IsCurrent() ||
                !CheckpointTransferMessageCodec.Frame.TryCreateCancel(
                    transferId, request.Attempt.LobbyId,
                    request.Attempt.HostSteamId, request.Attempt.SessionEpoch,
                    request.Attempt.WorldGenerationId, request.Attempt.LoadId,
                    request.Peer.m_SteamID, reason,
                    out CheckpointTransferMessageCodec.Frame frame)) return;
            TrySendCheckpointTransferFrame(request.Peer, frame, request.IsCurrent);
        }

        private bool TrySendCheckpointTransferFrame(CSteamID peer,
            CheckpointTransferMessageCodec.Frame frame, Func<bool> isCurrent)
        {
            return frame != null && CheckpointTransferMessageCodec.TryEncode(frame,
                       out byte[] bytes) &&
                SendBinary(peer, bytes, EP2PSend.k_EP2PSendReliable, 0, isCurrent);
        }

        private void RetireHostCheckpointTransfer(HostCheckpointTransfer transfer,
            bool sendCancel,
            CheckpointTransferWorkTicket consumedTicket = null,
            CheckpointReplicaAckFailureReason? ackFailure = null)
        {
            if (transfer == null || transfer.Retired) return;
            RecordRetiredHostTransfer(transfer);
            transfer.Retired = true;
            // A row that ended before its peer's selection agreement completed, for a
            // reason its caller names and a checkpoint with a frozen roster, records the
            // failed replication attempt. The success path and every ending that names
            // no reason record nothing; the roster stays pending.
            if (ackFailure.HasValue && transfer.Reference != null && transfer.Request != null)
                QueueHostReplicaAckFailure(transfer.Request.Peer, transfer.Reference,
                    ackFailure.Value, transfer.Request.Session);
            if (hostCheckpointTransfers.TryGetValue(transfer.TransferId,
                    out HostCheckpointTransfer current) && ReferenceEquals(current, transfer))
                hostCheckpointTransfers.Remove(transfer.TransferId);
            AcceptedCheckpointTransferRequest request = transfer.Request;
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                transfer.Source;
            CheckpointTransferWorker.HostSourceCursor cursor = transfer.Cursor;
            bool sourceOwnedByAttempt = transfer.SourceOwner != null;
            transfer.Source = null;
            transfer.Cursor = null;
            transfer.SourceOwner = null;
            transfer.SelectionAgreementDigest = null;
            transfer.SelectionAgreementWaiting = false;
            transfer.SelectionHeadSendPending = false;
            transfer.SelectionAcceptanceReceivedPending = false;
            transfer.PendingSelectionAcceptanceDigest = null;
            transfer.CursorOpenPending = false;
            if (transfer.PendingWorkTicket != null)
            {
                CheckpointTransferWorkTicket pending = transfer.PendingWorkTicket;
                if (!ReferenceEquals(pending, consumedTicket))
                {
                    pending.Cancel();
                    if (retiredHostWorkTickets.Count < MaximumRetiredHostWorkTickets)
                        retiredHostWorkTickets.Add(pending);
                }
                transfer.PendingWorkTicket = null;
            }
            RetainOrQueueRetiredSource(transfer.TransferId,
                sourceOwnedByAttempt ? null : source, cursor);
            // Drop the dictionary row and transfer-owned resources before any
            // reliable-send callback can synchronously admit a successor.
            if (sendCancel)
                SendCheckpointCancel(request,
                    transfer.TransferId, CheckpointTransferCancelReason.AttemptRetired);
        }

        private void RetainOrQueueRetiredSource(Guid transferId,
            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source,
            CheckpointTransferWorker.HostSourceCursor cursor = null)
        {
            if (source == null && cursor == null) return;
            if (!CheckpointTransferWorker.TryQueueHostSourceDisposal(transferId, source, cursor))
                retiredCheckpointSources.Add(new RetiredHostSource(source, cursor));
        }

        private void RetireHostCheckpointSourceOwner(
            HostCheckpointSourceOwner owner,
            CheckpointTransferWorkTicket consumedTicket = null)
        {
            if (owner == null || owner.Retired ||
                !IsRegisteredHostCheckpointSourceOwner(owner)) return;
            owner.Retired = true;
            if (hostCheckpointSourceOwners.TryGetValue(owner.Attempt,
                    out HostCheckpointSourceOwner current) &&
                ReferenceEquals(current, owner))
                hostCheckpointSourceOwners.Remove(owner.Attempt);

            CheckpointTransferWorkTicket pending = owner.PendingPreparationTicket;
            owner.PendingPreparationTicket = null;
            if (pending != null && !ReferenceEquals(pending, consumedTicket))
            {
                pending.Cancel();
                if (retiredHostWorkTickets.Count < MaximumRetiredHostWorkTickets)
                    retiredHostWorkTickets.Add(pending);
            }

            LocalHostNativeReadCoordinator.PinnedCheckpointTransferSource source =
                owner.Source;
            CheckpointTransferWorker.HostSourceCursor spare = owner.SpareCursor;
            owner.Source = null;
            owner.SpareCursor = null;
            owner.Reference = null;
            owner.Digest = null;
            owner.Witness = null;
            owner.IdentitySupport = null;
            owner.IdentitySupportDigest = null;
            owner.SelectionAgreementDigest = null;
            owner.TotalBytes = 0;
            RetainOrQueueRetiredSource(Guid.Empty, source, spare);
        }

        internal void RetireCheckpointTransfersForPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil) return;
            // What the host served a departed peer describes no one afterwards.
            ServedCheckpointReceiptLedger.RetirePeer(peer.m_SteamID);
            // Its returning-claim decisions, agreements and claim window go too.
            RetireReturningClaimsForPeer(peer);
            var matching = new List<HostCheckpointTransfer>();
            foreach (HostCheckpointTransfer transfer in hostCheckpointTransfers.Values)
                if (transfer.Request.Peer == peer) matching.Add(transfer);
            foreach (HostCheckpointTransfer transfer in matching)
                RetireHostCheckpointTransfer(transfer, sendCancel: false);
            // The peer left: the revisions that still wait for its report record the
            // failure.
            QueueHostReplicaAckFailure(peer, null, CheckpointReplicaAckFailureReason.PeerLeft,
                worldEntrySession);
            SaveTransferManager.RetireCheckpointTransferForPeer(peer);
        }

        internal void RetireCheckpointTransfersForSession(
            ActorOperationSessionBinding session)
        {
            if (session == null) return;
            // The served receipts of an ended or replaced session leave memory with it.
            ServedCheckpointReceiptLedger.RetireSession(session);
            RetireReturningClaimsForSession(session);
            var matching = new List<HostCheckpointTransfer>();
            foreach (HostCheckpointTransfer transfer in hostCheckpointTransfers.Values)
                if (ReferenceEquals(transfer.Request.Session, session)) matching.Add(transfer);
            foreach (HostCheckpointTransfer transfer in matching)
                RetireHostCheckpointTransfer(transfer, sendCancel: false);
            var owners = new List<HostCheckpointSourceOwner>();
            foreach (HostCheckpointSourceOwner owner in hostCheckpointSourceOwners.Values)
                if (ReferenceEquals(owner.Admission.Session, session)) owners.Add(owner);
            foreach (HostCheckpointSourceOwner owner in owners)
                RetireHostCheckpointSourceOwner(owner);
            RemoveHostTransferTombstonesForSession(session);
            // The session ended or was replaced: its replica roster entries leave
            // memory, so no report of the old session can be accepted afterwards.
            HostReplicaAckProduction.RetireSession(session);
            SaveTransferManager.RetireCheckpointTransferForSession(session);
        }

        internal static void ShutdownCheckpointTransferRuntime()
        {
            ServedCheckpointReceiptLedger.Reset();
            SteamP2PManager owner = _instance;
            if (owner != null && owner.worldEntrySession != null)
            {
                owner.RetireCheckpointTransfersForSession(owner.worldEntrySession);
                for (int index = owner.retiredCheckpointSources.Count - 1;
                     index >= 0; index--)
                {
                    RetiredHostSource retired = owner.retiredCheckpointSources[index];
                    if (CheckpointTransferWorker.TryQueueShutdownHostDisposal(
                            retired.Source, retired.Cursor))
                        owner.retiredCheckpointSources.RemoveAt(index);
                }
            }

            SaveTransferManager.QueueCheckpointTransferShutdownCleanup();
            CheckpointTransferWorker.CloseAdmission();
        }

        /// <summary>
        /// Tombstones only fence requests that can still be admitted. An attempt
        /// of another session, or one that is neither this session's world-entry
        /// attempt nor held by an accepted running join, can never bind a
        /// request again, so its history is dropped.
        /// </summary>
        private void RemoveUnadmittableHostTransferTombstones()
        {
            var attempts = new List<WorldEntryLoadAttempt>();
            foreach (KeyValuePair<WorldEntryLoadAttempt, HostAttemptTombstones> pair in
                     retiredHostTransferIds)
                if (!IsHostTransferAttemptAdmittable(pair.Key, pair.Value.Session))
                    attempts.Add(pair.Key);
            foreach (WorldEntryLoadAttempt attempt in attempts)
                retiredHostTransferIds.Remove(attempt);
        }

        private bool IsHostTransferAttemptAdmittable(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session)
        {
            if (attempt == null || session == null ||
                !ReferenceEquals(session, worldEntrySession)) return false;
            if (ReferenceEquals(attempt, activeWorldEntryAttempt)) return true;
            foreach (AcceptedRunningGameJoin join in acceptedRunningGameJoins.Values)
                if (join != null && ReferenceEquals(join.Attempt, attempt)) return true;
            return false;
        }

        private void RemoveHostTransferTombstonesForSession(
            ActorOperationSessionBinding session)
        {
            if (session == null) return;
            var attempts = new List<WorldEntryLoadAttempt>();
            foreach (KeyValuePair<WorldEntryLoadAttempt, HostAttemptTombstones> pair in
                     retiredHostTransferIds)
                if (ReferenceEquals(pair.Value.Session, session)) attempts.Add(pair.Key);
            foreach (WorldEntryLoadAttempt attempt in attempts)
                retiredHostTransferIds.Remove(attempt);
            if (ReferenceEquals(saturatedHostTransferSession, session))
                saturatedHostTransferSession = null;
        }
    }
}
