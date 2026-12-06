using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        private const float ModernCheckpointRequestRetrySeconds = 5f;
        private const float ModernCheckpointRequestWaitSeconds = 180f;
        private const float ModernCheckpointTransferIdleSeconds = 60f;
        private const float ModernCheckpointWorkerWaitSeconds = 180f;
        private const float ModernCheckpointSelectionAgreementWaitSeconds = 180f;
        // Replica ACK (protocol revision 61). The evidence is rebuilt on the worker
        // at most three times (a busy lease is the usual cause of a retry) and the
        // finished report is sent at most three times, fifteen seconds apart.
        // Implemented by the production party-convergence partial. Test harnesses
        // that compile this file without it keep the previous receiver path.
        static partial void NoteClientPartyCheckpointOffer(
            PendingCheckpointTransferRequest row, CampaignRevisionReference reference);

        private const int MaximumReplicaAckBuildAttempts = 3;
        private const float ReplicaAckBuildRetrySeconds = 5f;
        private const int MaximumReplicaAckSends = 3;
        private const float ReplicaAckResendSeconds = 15f;
        private static PendingCheckpointTransferRequest pendingCheckpointTransferRequest;
        private static readonly List<RetiredCheckpointTransferCleanup> retiredCheckpointTransferCleanups =
            new List<RetiredCheckpointTransferCleanup>();

        private sealed class RetiredCheckpointTransferCleanup
        {
            internal readonly Guid TransferId;
            internal readonly CheckpointTransferAttempt Attempt;
            internal readonly CheckpointTransferReservation Reservation;

            internal RetiredCheckpointTransferCleanup(Guid transferId,
                CheckpointTransferAttempt attempt,
                CheckpointTransferReservation reservation)
            {
                TransferId = transferId;
                Attempt = attempt;
                Reservation = reservation;
            }
        }

        /// <summary>
        /// Exact local receiver operation for one modern request. The request
        /// context and native transport lifetimes stay on the main-owned row;
        /// only immutable values are copied into AuthenticatedOfferAdmission.
        /// </summary>
        private sealed class PendingCheckpointTransferRequest
        {
            internal readonly ReceivedSaveRequestContext Request;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly SteamP2PManager Transport;
            internal readonly ReliableTransport Reliable;
            /// <summary>
            /// The returning-claim gate of this row, set once a local candidate
            /// waits for the host's decision. Null for newcomers and no-claim rows.
            /// </summary>
            internal ReturningClaimDecisionGate ReturningGate;
            internal readonly Guid TransferId;
            internal readonly Guid CampaignId;
            internal readonly ulong LocalNonce;
            internal readonly ulong HostNonce;
            internal readonly object HostNonceLifetime;
            internal readonly string NativeSaveFolder;
            internal readonly int RequestGeneration;
            /// <summary>
            /// The announced H2 of an entrant's bootstrap request; the host
            /// may offer exactly this reference and nothing else.
            /// </summary>
            internal readonly CampaignRevisionReference ExpectedReference;
            internal readonly float CreatedAt;
            internal readonly float RequestDeadlineAt;
            internal float NextRequestRetryAt;
            internal float LastProgressAt;
            internal long LastCompletedBytes;
            internal int RequestRetryCount;
            internal AuthenticatedOfferAdmission Admission;
            internal ReceivedCheckpointIdentitySupport Support;
            internal CheckpointTransferAttempt TransferAttempt;
            internal CheckpointTransferReservation Reservation;
            internal CheckpointReplicaInstallReceipt PassiveInstallReceipt;
            internal AuthenticatedCheckpointSelectionAgreement SelectionAgreement;
            // A distinct owner is created only after the real SelectedHead has
            // matched this row's exact reopened passive install receipt.
            internal ReceivedCheckpointEntryOwner EntryOwner;
            // Minted only by the actual final typed-component completion and
            // retained on that exact row for the native handoff consumer.
            internal ReceivedTypedEntryPreparation EntryPreparation;
            internal ReceivedTypedEntryMaterialization EntryMaterialization;
            internal CheckpointTransferWorkTicket SelectionBaselineTicket;
            internal CheckpointTransferWorkTicket EntryMaterializationTicket;
            internal ActiveCampaignSelectionRecord SelectionBaseline;
            internal CampaignRevisionReference SelectionBaselineHead;
            internal ulong ExpectedSelectionGeneration;
            internal Guid ExpectedSelectionStoreId;
            internal bool SelectionBaselinePresent;
            internal bool SelectionBaselineReady;
            internal bool SelectionMaterializationQueued;
            internal float SelectionAgreementDeadlineAt;
            internal long NextChunkOffset;
            internal long GrantedThrough;
            internal int AppendsInFlight;
            internal bool ReservationQueued;
            internal bool InstallQueued;
            internal bool EndReceived;
            internal bool OfferAccepted;
            internal bool ExactReplicaAvailable;
            internal bool PassiveInstalled;
            internal byte[] EndDigest;
            internal bool Retired;
            // The one worker build of the replica ACK evidence, the finished report
            // frame and how often it was sent. Nothing here survives the row.
            internal CheckpointTransferWorkTicket AckEvidenceTicket;
            internal int AckBuildAttempts;
            internal float NextAckBuildAt;
            internal CheckpointTransferMessageCodec.Frame AckReport;
            internal int AckSends;
            internal float NextAckSendAt;
            internal bool AckSettled;

            internal PendingCheckpointTransferRequest(
                ReceivedSaveRequestContext request, Guid transferId,
                Guid campaignId, ReliableTransport reliable, ulong localNonce,
                ulong hostNonce, object hostNonceLifetime,
                string nativeSaveFolder)
            {
                Request = request;
                Attempt = request.Attempt;
                Session = request.Session;
                Transport = request.Transport;
                TransferId = transferId;
                CampaignId = campaignId;
                Reliable = reliable;
                LocalNonce = localNonce;
                HostNonce = hostNonce;
                HostNonceLifetime = hostNonceLifetime;
                NativeSaveFolder = nativeSaveFolder;
                RequestGeneration = request.Generation;
                ExpectedReference = request.Bootstrap?.H2Reference;
                CreatedAt = Time.realtimeSinceStartup;
                RequestDeadlineAt = CreatedAt + ModernCheckpointRequestWaitSeconds;
                NextRequestRetryAt = CreatedAt + ModernCheckpointRequestRetrySeconds;
                LastProgressAt = CreatedAt;
            }

            internal bool IsCurrent()
            {
                if (!IsPassiveCurrent() ||
                    !IsReceivedSaveRequestContextCurrent(Request) ||
                    !SteamP2PManager.IsExactCurrentLobbyOwner(Request.Host) ||
                    !Reliable.IsRemoteNonceLifetimeCurrent(Request.Host,
                        HostNonce, HostNonceLifetime)) return false;
                return IsPassiveCurrent();
            }

            internal bool IsPassiveCurrent()
            {
                return !Retired && TransferId != Guid.Empty && CampaignId != Guid.Empty &&
                    Request != null && Attempt != null && Session != null &&
                    (Request.Bootstrap == null
                        ? ExpectedReference == null
                        : ExpectedReference != null &&
                          ExpectedReference.Equals(Request.Bootstrap.H2Reference) &&
                          ExpectedReference.CampaignId == CampaignId) &&
                    Transport != null && Reliable != null && HostNonceLifetime != null &&
                    !string.IsNullOrEmpty(NativeSaveFolder) && NativeSaveFolder.Length <= 4096 &&
                    ReferenceEquals(pendingCheckpointTransferRequest, this) &&
                    ReferenceEquals(receivedSaveRequestContext, Request) &&
                    Request.Generation == RequestGeneration &&
                    RequestGeneration == receivedSaveLoadGeneration &&
                    ReferenceEquals(Request.Attempt, Attempt) &&
                    ReferenceEquals(Transport.ActiveWorldEntryAttempt, Attempt) &&
                    ReferenceEquals(Request.Session, Session) &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) &&
                    ReferenceEquals(Transport, SteamP2PManager.Instance) &&
                    ReferenceEquals(Transport.Reliable, Reliable) &&
                    ReferenceEquals(Request.LoadSync, GameLoadSync.Instance) &&
                    Attempt.MatchesSession(Session) &&
                    Attempt.WorldGenerationId != 0 &&
                    Attempt.LoadId != 0 && Attempt.LobbyId == Request.LobbyId.m_SteamID &&
                    Attempt.HostSteamId == Request.Host.m_SteamID &&
                    Request.Actor.m_SteamID == Session.LocalActorSteamId &&
                    Request.Host.m_SteamID == Session.HostSteamId &&
                    RequestGeneration > 0 &&
                    pendingSenderHost == Request.Host && !transferCompletionReceived &&
                    Reliable.LocalNonce == LocalNonce && LocalNonce != 0 &&
                    Reliable.IsRemoteNonceLifetimeCurrent(Request.Host,
                        HostNonce, HostNonceLifetime);
            }
        }

        /// <summary>
        /// Receiver-owned agreement for one exact private transfer row and its
        /// reopened passive receipt. It is minted only by the real SelectedHead
        /// handler after the accepted attempt and Offer are independently
        /// checked; it grants no selection, materialization, or gameplay right.
        /// </summary>
        private sealed class AuthenticatedCheckpointSelectionAgreement
        {
            private readonly PendingCheckpointTransferRequest row;
            private readonly ReceivedSaveRequestContext request;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly ActorOperationSessionBinding session;
            private readonly SteamP2PManager transport;
            private readonly ReliableTransport reliable;
            private readonly object hostNonceLifetime;
            private readonly AuthenticatedOfferAdmission admission;
            private readonly ReceivedCheckpointIdentitySupport support;
            private readonly CheckpointTransferReservation reservation;
            private readonly CheckpointReplicaInstallReceipt receipt;
            private readonly byte[] digest;

            private AuthenticatedCheckpointSelectionAgreement(
                PendingCheckpointTransferRequest ownedRow, byte[] ownedDigest)
            {
                row = ownedRow;
                request = ownedRow.Request;
                attempt = ownedRow.Attempt;
                session = ownedRow.Session;
                transport = ownedRow.Transport;
                reliable = ownedRow.Reliable;
                hostNonceLifetime = ownedRow.HostNonceLifetime;
                admission = ownedRow.Admission;
                support = ownedRow.Support;
                reservation = ownedRow.Reservation;
                receipt = ownedRow.PassiveInstallReceipt;
                digest = (byte[])ownedDigest.Clone();
            }

            internal byte[] GetDigest() => (byte[])digest.Clone();

            internal static bool TryCreateFromCurrentRow(
                PendingCheckpointTransferRequest candidate, byte[] ownedDigest,
                out AuthenticatedCheckpointSelectionAgreement agreement)
            {
                agreement = null;
                if (candidate == null || ownedDigest == null || ownedDigest.Length != 32 ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, candidate) ||
                    candidate.Retired || !candidate.PassiveInstalled ||
                    !candidate.EndReceived || candidate.Request == null ||
                    candidate.Attempt == null || candidate.Session == null ||
                    candidate.Transport == null || candidate.Reliable == null ||
                    candidate.HostNonceLifetime == null || candidate.Admission == null ||
                    candidate.Support == null || !candidate.Support.IsBoundTo(candidate.Admission) ||
                    candidate.Reservation == null || candidate.PassiveInstallReceipt == null ||
                    !IsExactPassiveInstallReceipt(candidate,
                        candidate.PassiveInstallReceipt) ||
                    candidate.SelectionAgreement != null ||
                    !IsCheckpointSelectionAgreementWindowOpen(candidate) ||
                    !candidate.IsPassiveCurrent())
                    return false;

                agreement = new AuthenticatedCheckpointSelectionAgreement(
                    candidate, ownedDigest);
                return true;
            }

            internal bool IsPassiveCurrent() => row != null &&
                ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                ReferenceEquals(row.SelectionAgreement, this) && !row.Retired &&
                row.PassiveInstalled && row.EndReceived &&
                ReferenceEquals(row.Request, request) &&
                ReferenceEquals(row.Attempt, attempt) &&
                ReferenceEquals(row.Session, session) &&
                ReferenceEquals(row.Transport, transport) &&
                ReferenceEquals(row.Reliable, reliable) &&
                ReferenceEquals(row.HostNonceLifetime, hostNonceLifetime) &&
                ReferenceEquals(row.Admission, admission) &&
                ReferenceEquals(row.Support, support) &&
                ReferenceEquals(row.Reservation, reservation) &&
                ReferenceEquals(row.PassiveInstallReceipt, receipt) &&
                support != null && support.IsBoundTo(admission) &&
                IsExactPassiveInstallReceipt(row, receipt) &&
                ReceivedCheckpointIdentitySupport.BytesEqual(
                    row.SelectionAgreement.GetDigest(), digest) && row.IsPassiveCurrent();
        }

        /// <summary>
        /// Closed receiver-side Offer identity. It contains immutable pure
        /// values only; it has no Steam, Unity, attempt, session, or callback
        /// references and cannot authorize anything by itself.
        /// </summary>
        internal sealed class AuthenticatedOfferAdmission
        {
            private static readonly byte[] FingerprintDomain =
                Encoding.ASCII.GetBytes("BFTG/CHECKPOINT-TRANSFER/FINGERPRINT/v1\0");
            private readonly byte[] containerDigest;
            private readonly byte[] identitySupportBytes;
            private readonly byte[] identitySupportDigest;
            private readonly byte[] witnessBytes;
            private readonly byte[] witnessDigest;
            private readonly byte[] legacyOriginBytes;
            private readonly byte[] fingerprint;
            private readonly string nativeSaveFolder;

            private AuthenticatedOfferAdmission(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, Guid campaignId,
                CampaignRevisionReference reference, ulong containerLength,
                byte[] ownedContainerDigest, byte[] ownedWitnessBytes,
                byte[] ownedIdentitySupportBytes,
                byte[] ownedIdentitySupportDigest, byte[] ownedWitnessDigest,
                byte[] ownedLegacyOriginBytes,
                byte[] ownedFingerprint, string capturedNativeSaveFolder,
                CheckpointReplicaAckOfferContext offeredAckContext)
            {
                TransferId = transferId;
                LobbyId = lobbyId;
                HostSteamId = hostSteamId;
                SessionEpoch = sessionEpoch;
                WorldGenerationId = worldGenerationId;
                LoadId = loadId;
                ReceiverSteamId = receiverSteamId;
                CampaignId = campaignId;
                Reference = reference;
                ContainerLength = containerLength;
                containerDigest = (byte[])ownedContainerDigest.Clone();
                identitySupportBytes = (byte[])ownedIdentitySupportBytes.Clone();
                identitySupportDigest = (byte[])ownedIdentitySupportDigest.Clone();
                witnessBytes = (byte[])ownedWitnessBytes.Clone();
                witnessDigest = (byte[])ownedWitnessDigest.Clone();
                legacyOriginBytes = ownedLegacyOriginBytes == null ? null
                    : (byte[])ownedLegacyOriginBytes.Clone();
                fingerprint = (byte[])ownedFingerprint.Clone();
                nativeSaveFolder = capturedNativeSaveFolder;
                AckContext = offeredAckContext;
            }

            internal Guid TransferId { get; }
            internal ulong LobbyId { get; }
            internal ulong HostSteamId { get; }
            internal ulong SessionEpoch { get; }
            internal ulong WorldGenerationId { get; }
            internal ulong LoadId { get; }
            internal ulong ReceiverSteamId { get; }
            internal Guid CampaignId { get; }
            internal CampaignRevisionReference Reference { get; }
            internal ulong ContainerLength { get; }
            internal string NativeSaveFolder => nativeSaveFolder;
            /// <summary>
            /// The ACK context the host froze into this offer, or null when it froze
            /// none. It is an untrusted claim: the receiver reports only after the
            /// installed replica itself proves the package and transfer digests.
            /// </summary>
            internal CheckpointReplicaAckOfferContext AckContext { get; }
            internal byte[] GetContainerDigest() => (byte[])containerDigest.Clone();
            internal byte[] GetIdentitySupportBytes() => (byte[])identitySupportBytes.Clone();
            internal byte[] GetIdentitySupportDigest() => (byte[])identitySupportDigest.Clone();
            internal byte[] GetWitnessBytes() => (byte[])witnessBytes.Clone();
            internal byte[] GetWitnessDigest() => (byte[])witnessDigest.Clone();
            /// <summary>The optional schema-4 portable legacy-origin frame; it is
            /// opaque to this admission and validated only by the world-entry
            /// origin reader.</summary>
            internal byte[] GetLegacyOriginBytes()
                => legacyOriginBytes == null ? null : (byte[])legacyOriginBytes.Clone();
            internal byte[] GetFingerprint() => (byte[])fingerprint.Clone();

            /// <summary>
            /// Sole closed mint. The private row/context types are passed as
            /// object so this nested internal method cannot be invoked with a
            /// fabricated accepted-attempt value; it reopens those exact private
            /// types and checks their registered identities again.
            /// </summary>
            internal static bool TryCreateFromCurrentRequest(object requestRow,
                object requestContext, CheckpointTransferMessageCodec.Frame frame,
                out AuthenticatedOfferAdmission admission)
            {
                admission = null;
                var row = requestRow as PendingCheckpointTransferRequest;
                var request = requestContext as ReceivedSaveRequestContext;
                if (row == null || request == null || frame == null ||
                    frame.Kind != CheckpointTransferMessageKind.Offer ||
                    !ReferenceEquals(row.Request, request) ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    !ReferenceEquals(receivedSaveRequestContext, request) ||
                    !row.IsPassiveCurrent() || frame.TransferId != row.TransferId ||
                    frame.LobbyId != row.Attempt.LobbyId ||
                    frame.HostSteamId != row.Attempt.HostSteamId ||
                    frame.SessionEpoch != row.Attempt.SessionEpoch ||
                    frame.WorldGenerationId != row.Attempt.WorldGenerationId ||
                    frame.LoadId != row.Attempt.LoadId ||
                    frame.ReceiverSteamId != request.Actor.m_SteamID ||
                    frame.Reference == null || frame.Reference.CampaignId != row.CampaignId ||
                    frame.TotalBytes == 0 || frame.GetDigest()?.Length != 32 ||
                    frame.GetIdentitySupportDigest()?.Length != 32 ||
                    string.IsNullOrEmpty(row.NativeSaveFolder) ||
                    row.NativeSaveFolder.Length > 4096 ||
                    !IsOfferedReferenceAdmissible(row, frame.Reference))
                    return false;

                byte[] support = frame.GetIdentitySupportBytes();
                byte[] witness = frame.GetWitnessBytes();
                byte[] supportDigest = frame.GetIdentitySupportDigest();
                byte[] legacyOrigin = frame.GetLegacyOriginBytes();
                byte[] witnessDigest = Hash(witness);
                if (support == null || support.Length == 0 || witness == null ||
                    witness.Length == 0 || supportDigest == null ||
                    !CheckpointCampaignIdentitySupportCodec.TryDecode(support,
                        out CampaignRevisionReference supportReference,
                        out Guid[] supportedCampaigns, out _) ||
                    supportedCampaigns == null || supportedCampaigns.Length == 0 ||
                    !frame.Reference.Equals(supportReference) ||
                    !CheckpointTransitionWitnessCodec.TryDecode(witness,
                        out CheckpointTransitionWitness witnessRecord, out _) ||
                    witnessRecord == null ||
                    !frame.Reference.Equals(witnessRecord.ChildReference) ||
                    !TryComputeContentFingerprint(frame.Reference,
                    frame.TotalBytes, frame.GetDigest(), witnessDigest,
                        supportDigest, legacyOrigin, out byte[] contentFingerprint) ||
                    !row.IsPassiveCurrent()) return false;

                CheckpointReplicaAckOfferContext ackContext = null;
                if (frame.HasAckContext)
                    CheckpointReplicaAckOfferContext.TryCreate(frame.Reference,
                        frame.AckSessionId, frame.GetAckPackageDigest(),
                        frame.GetAckTransferDigest(), out ackContext);

                admission = new AuthenticatedOfferAdmission(frame.TransferId,
                    frame.LobbyId, frame.HostSteamId, frame.SessionEpoch,
                    frame.WorldGenerationId, frame.LoadId, frame.ReceiverSteamId,
                    frame.Reference.CampaignId, frame.Reference,
                    frame.TotalBytes, frame.GetDigest(), witness, support,
                    supportDigest, witnessDigest, legacyOrigin, contentFingerprint,
                    row.NativeSaveFolder, ackContext);
                return true;
            }

            // A Modern-slot request admits its marker's campaign; an entrant's
            // bootstrap request admits only its exact announced H2.
            private static bool IsOfferedReferenceAdmissible(
                PendingCheckpointTransferRequest row, CampaignRevisionReference offered)
            {
                if (row.ExpectedReference != null)
                    return row.Request.Bootstrap != null && row.Attempt.IsNewGame &&
                        string.IsNullOrEmpty(row.Attempt.SaveSlotName) &&
                        row.ExpectedReference.Equals(offered);
                return row.Request.Bootstrap == null &&
                    SteamP2PManager.TryGetCheckpointCampaignId(row.Attempt.SaveSlotName,
                        out Guid markerCampaignId) && markerCampaignId == row.CampaignId;
            }

            private static bool TryComputeContentFingerprint(
                CampaignRevisionReference reference, ulong containerLength,
                byte[] contentDigest, byte[] witnessDigest,
                byte[] supportDigest, byte[] legacyOrigin, out byte[] fingerprint)
            {
                fingerprint = null;
                if (reference == null || containerLength == 0 ||
                    contentDigest == null || contentDigest.Length != 32 ||
                    witnessDigest == null || witnessDigest.Length != 32 ||
                    supportDigest == null || supportDigest.Length != 32 ||
                    !CampaignLineageCodec.TryEncodeReference(reference,
                        out byte[] referenceBytes, out _)) return false;
                try
                {
                    using (var stream = new MemoryStream())
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                    using (SHA256 sha = SHA256.Create())
                    {
                        writer.Write(FingerprintDomain);
                        writer.Write((uint)referenceBytes.Length);
                        writer.Write(referenceBytes);
                        writer.Write(containerLength);
                        writer.Write(contentDigest);
                        writer.Write(witnessDigest);
                        writer.Write(supportDigest);
                        if (legacyOrigin != null)
                        {
                            writer.Write((uint)legacyOrigin.Length);
                            writer.Write(legacyOrigin);
                        }
                        writer.Flush();
                        fingerprint = sha.ComputeHash(stream.ToArray());
                        return fingerprint.Length == 32;
                    }
                }
                catch (Exception)
                {
                    fingerprint = null;
                    return false;
                }
            }

            private static byte[] Hash(byte[] bytes)
            {
                if (bytes == null) return null;
                using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
            }
        }

        internal static bool TryAuthenticateCheckpointTransferOffer(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame,
            out AuthenticatedOfferAdmission admission)
        {
            admission = null;
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            ReceivedSaveRequestContext request = receivedSaveRequestContext;
            if (row == null || request == null || sender == CSteamID.Nil ||
                !ReferenceEquals(row.Request, request) || row.TransferId != frame?.TransferId ||
                sender != request.Host || request.Actor.m_SteamID !=
                    request.Session?.LocalActorSteamId || !row.IsCurrent()) return false;

            // This is the receiver's real accepted request and actual host owner.
            // The final factory check is passive and cannot bless a reentrant row.
            if (!IsReceivedSaveRequestContextCurrent(request) ||
                !SteamP2PManager.IsExactCurrentLobbyOwner(sender) ||
                !row.IsPassiveCurrent()) return false;

            if (!AuthenticatedOfferAdmission.TryCreateFromCurrentRequest(row,
                    request, frame, out AuthenticatedOfferAdmission candidate) ||
                !row.IsPassiveCurrent() ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !ReferenceEquals(receivedSaveRequestContext, request)) return false;

            admission = candidate;
            return true;
        }

        internal static void HandleCheckpointTransferFrame(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (frame == null) return;
            switch (frame.Kind)
            {
                case CheckpointTransferMessageKind.Offer:
                    HandleCheckpointTransferOffer(sender, frame);
                    break;
                case CheckpointTransferMessageKind.Chunk:
                    HandleCheckpointTransferChunk(sender, frame);
                    break;
                case CheckpointTransferMessageKind.End:
                    HandleCheckpointTransferEnd(sender, frame);
                    break;
                case CheckpointTransferMessageKind.PassiveResult:
                    if (TryGetCurrentCheckpointTransfer(sender, frame,
                            out PendingCheckpointTransferRequest resultRow))
                    {
                        if (frame.Result == CheckpointTransferPassiveResult.Refused)
                            RejectModernCheckpointTransfer(resultRow,
                                "The host refused the authenticated checkpoint transfer.");
                        else
                            FailCheckpointTransfer(resultRow,
                                CheckpointTransferCancelReason.ProtocolViolation);
                    }
                    break;
                case CheckpointTransferMessageKind.SelectedHead:
                    HandleCheckpointSelectedHead(sender, frame);
                    break;
                case CheckpointTransferMessageKind.ReturningDecision:
                    HandleReturningDecision(sender, frame);
                    break;
                case CheckpointTransferMessageKind.Cancel:
                    if (TryGetCurrentCheckpointTransfer(sender, frame,
                            out PendingCheckpointTransferRequest cancelled))
                    {
                        RetireCheckpointTransferRequest(cancelled.Request,
                            sendCancel: false);
                        ReportBootstrapTransferEnded(cancelled,
                            "the host cancelled the transfer of its new world");
                    }
                    break;
            }
        }

        /// <summary>
        /// Consumes the host's kind-12 decision. Only a row that already holds a
        /// returning gate, from the first verified local candidate, accepts it.
        /// The gate binds the lobby, host, epoch, generation, load, receiver,
        /// transfer and agreement digest; any other frame changes nothing.
        /// </summary>
        private static void HandleReturningDecision(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            // TryGetCurrentCheckpointTransfer refuses any frame that names a head,
            // and a kind-12 decision always names one, so the row is bound here.
            // The gate binds the lobby, host, epoch, generation, load, receiver and
            // agreement digest; any frame it does not accept changes nothing.
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row == null || frame == null || sender == CSteamID.Nil ||
                row.ReturningGate == null || row.Attempt == null || row.Request == null ||
                row.TransferId != frame.TransferId || row.Request.Host != sender ||
                !row.IsCurrent() || !row.IsPassiveCurrent()) return;
            row.ReturningGate.ConsumeFrame(frame, row.Attempt.LobbyId,
                row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                row.Attempt.LoadId, row.Request.Actor.m_SteamID, sender.m_SteamID,
                Time.realtimeSinceStartup);
        }

        /// <summary>
        /// Sends one kind-11 claim for this row: the 105-byte claim, or null for an
        /// explicit no-claim. It uses the reliable channel of kind 9 and binds the
        /// row's identities, the agreement digest and the agreed reference.
        /// </summary>
        private static bool TrySendReturningClaimFrame(
            PendingCheckpointTransferRequest row, byte[] claimOrNull)
        {
            if (row == null || row.Attempt == null || row.Request == null ||
                row.SelectionAgreement == null || row.Support == null ||
                !row.SelectionAgreement.IsPassiveCurrent()) return false;
            if (!CheckpointTransferMessageCodec.Frame.TryCreateReturningClaim(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                    row.SelectionAgreement.GetDigest(), row.Support.Reference,
                    claimOrNull, out CheckpointTransferMessageCodec.Frame claim))
                return false;
            return SendCheckpointClientFrame(row, claim);
        }

        private static void HandleCheckpointSelectedHead(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (!TryGetCurrentCheckpointTransfer(sender, frame,
                    out PendingCheckpointTransferRequest row) ||
                !row.PassiveInstalled || !row.EndReceived || row.Support == null ||
                row.Admission == null || !row.Support.IsBoundTo(row.Admission) ||
                row.PassiveInstallReceipt == null ||
                !IsExactPassiveInstallReceipt(row, row.PassiveInstallReceipt)) return;

            byte[] receivedDigest = frame.GetSelectionAgreementDigest();
            AuthenticatedCheckpointSelectionAgreement existing = row.SelectionAgreement;
            if (existing != null)
            {
                if (existing.IsPassiveCurrent() &&
                    ReceivedCheckpointIdentitySupport.BytesEqual(
                        existing.GetDigest(), receivedDigest))
                {
                    if (SendCheckpointSelectedHeadAccepted(row, existing))
                        EnsureReceivedEntryOwnerForAcceptedAgreement(row, existing);
                }
                return;
            }

            // A first agreement must be claimed inside the row's fixed window.
            // Existing exact agreements remain historical facts and may still
            // answer a duplicate SelectedHead after this negotiation window.
            if (!IsCheckpointSelectionAgreementWindowOpen(row)) return;

            if (!TryComputeCheckpointSelectionAgreementDigest(row,
                    out byte[] expectedDigest) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    expectedDigest, receivedDigest) || !row.IsPassiveCurrent() ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !IsExactPassiveInstallReceipt(row, row.PassiveInstallReceipt) ||
                !AuthenticatedCheckpointSelectionAgreement.TryCreateFromCurrentRow(
                    row, expectedDigest,
                    out AuthenticatedCheckpointSelectionAgreement agreement) ||
                !IsCheckpointSelectionAgreementWindowOpen(row)) return;

            // Claim the exact private owner before the reliable-send callback.
            row.SelectionAgreement = agreement;
            if (!agreement.IsPassiveCurrent())
            {
                if (ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.SelectionAgreement, agreement))
                    row.SelectionAgreement = null;
                return;
            }
            if (SendCheckpointSelectedHeadAccepted(row, agreement))
                EnsureReceivedEntryOwnerForAcceptedAgreement(row, agreement);
        }

        private static void EnsureReceivedEntryOwnerForAcceptedAgreement(
            PendingCheckpointTransferRequest row,
            AuthenticatedCheckpointSelectionAgreement agreement)
        {
            if (TryCreateCurrentReceivedEntryOwner(row, agreement,
                    out object opaqueOwner) &&
                opaqueOwner is ReceivedCheckpointEntryOwner owner)
            {
                owner.TryQueueNextSourceWork();
                return;
            }

            // This is a closed modern route. Failure to retain its exact
            // accepted source must never fall back to the legacy received-save
            // cache or native file reader.
            if (row != null && ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                row.PassiveInstalled && ReferenceEquals(row.SelectionAgreement, agreement))
                RejectModernCheckpointTransfer(row,
                    "The agreed checkpoint could not retain its exact received source.");
        }

        private static bool SendCheckpointSelectedHeadAccepted(
            PendingCheckpointTransferRequest row,
            AuthenticatedCheckpointSelectionAgreement agreement)
        {
            if (row == null || agreement == null ||
                !ReferenceEquals(row.SelectionAgreement, agreement) ||
                !agreement.IsPassiveCurrent() ||
                !CheckpointTransferMessageCodec.Frame.TryCreateSelectedHeadAccepted(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                    agreement.GetDigest(),
                    out CheckpointTransferMessageCodec.Frame accepted)) return false;
            bool sent = SendCheckpointClientFrame(row, accepted);
            return sent && ReferenceEquals(row.SelectionAgreement, agreement) &&
                agreement.IsPassiveCurrent();
        }

        private static bool TryComputeCheckpointSelectionAgreementDigest(
            PendingCheckpointTransferRequest row, out byte[] agreementDigest)
        {
            agreementDigest = null;
            if (row == null || row.Attempt == null || row.Support == null ||
                row.Admission == null || !row.Support.IsBoundTo(row.Admission)) return false;
            byte[] descriptor;
            try { descriptor = WorldEntryLoadCodec.WriteStart(row.Attempt); }
            catch (Exception) { return false; }
            return CheckpointTransferMessageCodec.TryComputeSelectionAgreementDigest(
                descriptor, row.Support.Reference, (ulong)row.Support.ContainerLength,
                row.Support.GetContainerDigest(), row.Support.GetEncodedWitness(),
                row.Support.GetSupportDigest(), out agreementDigest);
        }

        private static bool IsCheckpointSelectionAgreementWindowOpen(
            PendingCheckpointTransferRequest row)
        {
            return row != null && row.SelectionAgreementDeadlineAt > 0f &&
                Time.realtimeSinceStartup < row.SelectionAgreementDeadlineAt;
        }

        /// <summary>
        /// An entrant asked for exactly its announced H2. While it still waits
        /// for the first Offer, an Offer for this exact transfer from the exact
        /// current host that names any other revision can never be admitted,
        /// so the row ends at once instead of waiting out its request deadline.
        /// A row that already accepted its Offer ignores later ones as any row
        /// does.
        /// </summary>
        private static void RefuseUnannouncedBootstrapOffer(
            PendingCheckpointTransferRequest row, CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            ReceivedSaveRequestContext request = row?.Request;
            if (request?.Bootstrap == null || row.ExpectedReference == null ||
                row.OfferAccepted || row.Support != null ||
                frame == null || frame.Kind != CheckpointTransferMessageKind.Offer ||
                frame.Reference == null || row.ExpectedReference.Equals(frame.Reference) ||
                frame.TransferId != row.TransferId || sender == CSteamID.Nil ||
                sender != request.Host || frame.LobbyId != row.Attempt.LobbyId ||
                frame.HostSteamId != row.Attempt.HostSteamId ||
                frame.SessionEpoch != row.Attempt.SessionEpoch ||
                frame.WorldGenerationId != row.Attempt.WorldGenerationId ||
                frame.LoadId != row.Attempt.LoadId ||
                frame.ReceiverSteamId != request.Actor.m_SteamID ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !row.IsCurrent() || !SteamP2PManager.IsExactCurrentLobbyOwner(sender) ||
                !row.IsPassiveCurrent())
                return;
            RejectModernCheckpointTransfer(row,
                "the host offered a world other than its announced new world");
        }

        private static bool IsExactPassiveInstallReceipt(
            PendingCheckpointTransferRequest row,
            CheckpointReplicaInstallReceipt receipt)
        {
            if (row == null || receipt == null || row.Support == null ||
                row.Reservation == null || row.Support.Reference == null ||
                receipt.Record == null || receipt.StoreId == Guid.Empty ||
                receipt.StoreId != row.Reservation.StoreId ||
                receipt.Record.StoreId != receipt.StoreId ||
                receipt.Record.ContainerLength != row.Support.ContainerLength ||
                receipt.Reference == null ||
                !receipt.Reference.Equals(row.Support.Reference) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    receipt.Record.GetContainerDigest(), row.Support.GetContainerDigest()) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    receipt.Record.GetWitnessDigest(), row.Support.GetWitnessDigest()) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    receipt.Record.GetIdentitySupportDigest(), row.Support.GetSupportDigest()))
                return false;
            return true;
        }

        private static void HandleCheckpointTransferOffer(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            ReceivedSaveRequestContext request = row?.Request;
            if (row == null || request == null || !ReferenceEquals(request, row.Request) ||
                !row.IsCurrent()) return;
            if (!TryAuthenticateCheckpointTransferOffer(sender, frame,
                    out AuthenticatedOfferAdmission admission))
            {
                RefuseUnannouncedBootstrapOffer(row, sender, frame);
                return;
            }
            if (!ReceivedCheckpointIdentitySupport.TryBind(admission,
                    out ReceivedCheckpointIdentitySupport support)) return;

            if (row.Support != null)
            {
                if (!row.Support.HasSameContent(support))
                {
                    SendCheckpointPassiveResult(row,
                        CheckpointTransferPassiveResult.Refused);
                    return;
                }
                if (row.PassiveInstalled)
                {
                    SendCheckpointPassiveResult(row,
                        CheckpointTransferPassiveResult.PassiveReplicaInstalled);
                    return;
                }
                if (row.ExactReplicaAvailable && !row.EndReceived)
                {
                    SendCheckpointPassiveResult(row,
                        CheckpointTransferPassiveResult.ExactReplicaAvailable);
                    return;
                }
                if (row.TransferAttempt == null ||
                    !row.TransferAttempt.IsAttemptCurrent)
                {
                    SendCheckpointPassiveResult(row,
                        CheckpointTransferPassiveResult.Refused);
                    return;
                }
                if (row.Reservation != null && row.Reservation.Spool != null)
                    SendCheckpointCredit(row, row.GrantedThrough);
                return;
            }

            if (row.ReservationQueued ||
                !CheckpointTransferReservationStore.TryCreateAttempt(support,
                    out CheckpointTransferAttempt attempt) || attempt == null)
            {
                SendCheckpointPassiveResult(row,
                    CheckpointTransferPassiveResult.Refused);
                return;
            }

            row.Admission = admission;
            row.Support = support;
            row.TransferAttempt = attempt;
            row.OfferAccepted = true;
            row.LastProgressAt = Time.realtimeSinceStartup;
            NoteClientPartyCheckpointOffer(row, support.Reference);
            // The optional convergence observer may log and run observers. A
            // callback can replace this transfer, support, session or attempt;
            // queueing the reservation afterwards must still belong to this exact
            // accepted Offer row.
            bool exactAfterPartyOffer =
                ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                !row.Retired && ReferenceEquals(row.Request, request) &&
                ReferenceEquals(row.Attempt, request.Attempt) &&
                ReferenceEquals(row.Session, request.Session) &&
                ReferenceEquals(row.Support, support) &&
                ReferenceEquals(row.Admission, admission) &&
                ReferenceEquals(row.TransferAttempt, attempt) &&
                support.IsBoundTo(admission) && row.IsCurrent() &&
                row.IsPassiveCurrent() &&
                ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                !row.Retired && ReferenceEquals(row.Request, request) &&
                ReferenceEquals(row.Attempt, request.Attempt) &&
                ReferenceEquals(row.Session, request.Session) &&
                ReferenceEquals(row.Support, support) &&
                ReferenceEquals(row.Admission, admission) &&
                ReferenceEquals(row.TransferAttempt, attempt) &&
                ReferenceEquals(row.Transport, SteamP2PManager.Instance) &&
                ReferenceEquals(row.Transport?.ActiveWorldEntryAttempt, row.Attempt) &&
                ReferenceEquals(row.Transport?.WorldEntryAdmissionSession, row.Session) &&
                support.IsBoundTo(admission);
            if (!exactAfterPartyOffer) return;
            row.ReservationQueued = true;
            if (!CheckpointTransferWorker.TryQueueReceiverReservation(
                    row.TransferId, attempt, support))
            {
                row.ReservationQueued = false;
                attempt.TryCancel();
                attempt.TryAcknowledgeNoWorker();
                row.Admission = null;
                row.Support = null;
                row.TransferAttempt = null;
                SendCheckpointPassiveResult(row,
                    CheckpointTransferPassiveResult.Refused);
            }
        }

        private static void HandleCheckpointTransferChunk(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (!TryGetCurrentCheckpointTransfer(sender, frame,
                    out PendingCheckpointTransferRequest row)) return;
            if (row.ExactReplicaAvailable || row.Reservation == null ||
                row.Reservation.Spool == null ||
                row.Reservation.Preparation != CheckpointTransferPreparation.Receive ||
                row.EndReceived || row.PassiveInstalled || row.AppendsInFlight >= 4)
            {
                if (row.ExactReplicaAvailable)
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.ProtocolViolation);
                return;
            }

            byte[] chunk = frame.GetChunkBytes();
            if (chunk == null || chunk.Length == 0 || frame.Offset > long.MaxValue)
            {
                FailCheckpointTransfer(row, CheckpointTransferCancelReason.ProtocolViolation);
                return;
            }
            long offset = (long)frame.Offset;
            long next;
            try { next = checked(offset + chunk.Length); }
            catch (OverflowException)
            {
                FailCheckpointTransfer(row, CheckpointTransferCancelReason.ProtocolViolation);
                return;
            }
            if (offset != row.NextChunkOffset || next > row.GrantedThrough ||
                next > row.Support.ContainerLength)
            {
                FailCheckpointTransfer(row, CheckpointTransferCancelReason.ProtocolViolation);
                return;
            }

            row.NextChunkOffset = next;
            row.AppendsInFlight++;
            if (!CheckpointTransferWorker.TryQueueReceiverAppend(row.TransferId,
                    row.TransferAttempt, row.Reservation, row.Support, offset, chunk))
            {
                row.NextChunkOffset = offset;
                row.AppendsInFlight--;
                FailCheckpointTransfer(row,
                    CheckpointTransferCancelReason.CapacityUnavailable);
            }
        }

        private static void HandleCheckpointTransferEnd(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            // An ID alone is never enough to mutate the active row. A stale or
            // wrong-peer End is ignored after exact sender/session/attempt
            // authentication fails; it cannot cancel a same-ID successor.
            if (!TryGetCurrentCheckpointTransfer(sender, frame,
                    out PendingCheckpointTransferRequest row)) return;
            if (row.Support == null ||
                frame.TotalBytes != (ulong)row.Support.ContainerLength ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(
                    frame.GetDigest(), row.Support.GetContainerDigest()))
            {
                if (row.IsPassiveCurrent())
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.ProtocolViolation);
                return;
            }
            if (row.EndReceived)
            {
                if (!ReceivedCheckpointIdentitySupport.BytesEqual(
                        row.EndDigest, frame.GetDigest()))
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.ProtocolViolation);
                else if (row.PassiveInstalled)
                    SendCheckpointPassiveResult(row,
                        CheckpointTransferPassiveResult.PassiveReplicaInstalled);
                return;
            }
            row.EndReceived = true;
            row.EndDigest = frame.GetDigest();
            row.LastProgressAt = Time.realtimeSinceStartup;
            if (row.ExactReplicaAvailable)
            {
                CheckpointReplicaInstallReceipt receipt =
                    row.Reservation?.CompletedReceipt;
                if (receipt == null ||
                    row.Reservation.Preparation != CheckpointTransferPreparation.ExactInstalled &&
                    row.Reservation.Preparation != CheckpointTransferPreparation.RecoveredExactInstall ||
                    !IsExactPassiveInstallReceipt(row, receipt) ||
                    !TryAcceptCheckpointTransferCompletion(row, row.Reservation, receipt))
                {
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.ProtocolViolation);
                    return;
                }
                row.PassiveInstallReceipt = receipt;
                row.PassiveInstalled = true;
                row.SelectionAgreementDeadlineAt = Time.realtimeSinceStartup +
                    ModernCheckpointSelectionAgreementWaitSeconds;
                row.LastProgressAt = Time.realtimeSinceStartup;
                SendCheckpointPassiveResult(row,
                    CheckpointTransferPassiveResult.PassiveReplicaInstalled);
                TryBeginReplicaAckReport(row);
                return;
            }
            TryQueueCheckpointTransferInstall(row);
        }

        private static bool TryGetCurrentCheckpointTransfer(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame,
            out PendingCheckpointTransferRequest row)
        {
            row = pendingCheckpointTransferRequest;
            if (row == null || frame == null || sender == CSteamID.Nil ||
                row.TransferId != frame.TransferId || row.Request.Host != sender ||
                !row.IsCurrent() || frame.LobbyId != row.Attempt.LobbyId ||
                frame.HostSteamId != row.Attempt.HostSteamId ||
                frame.SessionEpoch != row.Attempt.SessionEpoch ||
                frame.WorldGenerationId != row.Attempt.WorldGenerationId ||
                frame.LoadId != row.Attempt.LoadId ||
                frame.ReceiverSteamId != row.Request.Actor.m_SteamID ||
                frame.Reference != null || !row.IsPassiveCurrent())
            {
                row = null;
                return false;
            }
            return true;
        }

        internal static void HandleCheckpointTransferWorkerCompletion(
            CheckpointTransferWorker.Completion result)
        {
            if (result == null) return;
            if (result.Kind == CheckpointTransferWorkKind.BuildReceiverAckEvidence)
            {
                HandleReplicaAckEvidenceCompletion(result);
                return;
            }
            if (result.Kind == CheckpointTransferWorkKind.CaptureReceivedSelectionBaseline)
            {
                HandleReceivedSelectionBaselineCompletion(result);
                return;
            }
            if (result.Kind == CheckpointTransferWorkKind.MaterializeReceivedEntry)
            {
                HandleReceivedEntryMaterializationCompletion(result);
                return;
            }
            if (result.Kind == CheckpointTransferWorkKind.OpenReceivedEntrySnapshot ||
                result.Kind == CheckpointTransferWorkKind.ReadReceivedEntryComponent ||
                result.Kind == CheckpointTransferWorkKind.DisposeReceivedEntrySnapshot)
            {
                HandleReceivedEntryWorkerCompletion(result);
                return;
            }
            if (result.Kind == CheckpointTransferWorkKind.CleanupReceiverReservation)
                return;

            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            bool phaseMatches = row != null && (result.Kind == CheckpointTransferWorkKind.ReserveReceiver
                ? row.ReservationQueued && row.Reservation == null &&
                    (result.Reservation == null ||
                        ReferenceEquals(result.Reservation.Attempt, row.TransferAttempt))
                : (result.Kind == CheckpointTransferWorkKind.AppendReceiverChunk ||
                    result.Kind == CheckpointTransferWorkKind.InstallReceiverReplica) &&
                    ReferenceEquals(row.Reservation, result.Reservation));
            bool current = row != null && !row.Retired && phaseMatches &&
                row.TransferId == result.TransferId &&
                ReferenceEquals(row.TransferAttempt, result.Attempt) &&
                ReferenceEquals(row.Support, result.Support) &&
                row.Support != null && row.Support.IsBoundTo(row.Admission) &&
                row.IsCurrent() && row.IsPassiveCurrent();
            if (!current)
            {
                if (result.Reservation != null)
                    ScheduleCheckpointTransferCleanup(result.TransferId,
                        result.Attempt, result.Reservation);
                return;
            }

            if (result.Kind == CheckpointTransferWorkKind.ReserveReceiver)
            {
                row.ReservationQueued = false;
                if (result.Failure != CheckpointTransferWorkFailure.None ||
                    result.Reservation == null)
                {
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.StorageFailure);
                    return;
                }
                row.Reservation = result.Reservation;
                row.LastProgressAt = Time.realtimeSinceStartup;
                if (row.Reservation.Preparation == CheckpointTransferPreparation.ExactInstalled ||
                    row.Reservation.Preparation == CheckpointTransferPreparation.RecoveredExactInstall)
                {
                    if (row.Reservation.CompletedReceipt == null)
                    {
                        FailCheckpointTransfer(row,
                            CheckpointTransferCancelReason.StorageFailure);
                        return;
                    }
                    row.ExactReplicaAvailable = true;
                    if (!SendCheckpointPassiveResult(row,
                            CheckpointTransferPassiveResult.ExactReplicaAvailable))
                        FailCheckpointTransfer(row,
                            CheckpointTransferCancelReason.CapacityUnavailable);
                    return;
                }
                row.GrantedThrough = Math.Min(row.Support.ContainerLength,
                    4L * CheckpointTransferMessageCodec.MaximumChunkBytes);
                SendCheckpointCredit(row, row.GrantedThrough);
                return;
            }

            if (result.Kind == CheckpointTransferWorkKind.AppendReceiverChunk)
            {
                if (row.AppendsInFlight > 0) row.AppendsInFlight--;
                if (result.Failure != CheckpointTransferWorkFailure.None ||
                    result.PersistedThrough <= 0 ||
                    result.PersistedThrough > row.NextChunkOffset)
                {
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.StorageFailure);
                    return;
                }
                if (result.PersistedThrough > row.LastCompletedBytes)
                {
                    row.LastCompletedBytes = result.PersistedThrough;
                    row.LastProgressAt = Time.realtimeSinceStartup;
                    if (row.Request.Bootstrap != null && row.Support.ContainerLength > 0)
                        row.Request.Bootstrap.ReportTransferProgress(
                            (float)((double)result.PersistedThrough /
                                row.Support.ContainerLength));
                }
                long granted = Math.Min(row.Support.ContainerLength,
                    checked(result.PersistedThrough +
                        4L * CheckpointTransferMessageCodec.MaximumChunkBytes));
                if (granted > row.GrantedThrough) row.GrantedThrough = granted;
                SendCheckpointCredit(row, row.GrantedThrough);
                TryQueueCheckpointTransferInstall(row);
                return;
            }

            if (result.Kind == CheckpointTransferWorkKind.InstallReceiverReplica)
            {
                row.InstallQueued = false;
                if (result.Failure != CheckpointTransferWorkFailure.None ||
                    result.InstallReceipt == null)
                {
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.StorageFailure);
                    return;
                }
                if (!IsExactPassiveInstallReceipt(row, result.InstallReceipt))
                {
                    FailCheckpointTransfer(row,
                        CheckpointTransferCancelReason.StorageFailure);
                    return;
                }
                if (!TryAcceptCheckpointTransferCompletion(row,
                        result.Reservation, result.InstallReceipt)) return;
                row.PassiveInstallReceipt = result.InstallReceipt;
                row.PassiveInstalled = true;
                row.SelectionAgreementDeadlineAt = Time.realtimeSinceStartup +
                    ModernCheckpointSelectionAgreementWaitSeconds;
                row.LastProgressAt = Time.realtimeSinceStartup;
                SendCheckpointPassiveResult(row,
                    CheckpointTransferPassiveResult.PassiveReplicaInstalled);
                TryBeginReplicaAckReport(row);
            }
        }

        /// <summary>
        /// Called once the passive install is verified. When the offer froze a
        /// replica ACK context, queues the one worker rebuild of the evidence from the
        /// installed replica. Idempotent, bounded and silent when there is nothing to
        /// report; the report grants the host nothing and moves no head.
        /// </summary>
        private static void TryBeginReplicaAckReport(PendingCheckpointTransferRequest row)
        {
            if (row == null || row.Retired || row.AckSettled || row.AckReport != null ||
                row.AckEvidenceTicket != null || !row.PassiveInstalled ||
                row.Admission?.AckContext == null || row.Reservation == null ||
                row.Request == null || !row.IsPassiveCurrent()) return;
            if (row.AckBuildAttempts >= MaximumReplicaAckBuildAttempts)
            {
                row.AckSettled = true;
                return;
            }
            var ticket = new CheckpointTransferWorkTicket();
            row.AckBuildAttempts++;
            row.AckEvidenceTicket = ticket;
            if (CheckpointTransferWorker.TryQueueReceiverAckEvidence(row,
                    row.Reservation.ManagedRoot, row.Reservation.StoreId,
                    row.Request.Actor.m_SteamID, row.Admission.AckContext,
                    row.Reservation.Files, ticket)) return;
            ticket.Cancel();
            if (ReferenceEquals(row.AckEvidenceTicket, ticket)) row.AckEvidenceTicket = null;
            row.NextAckBuildAt = Time.realtimeSinceStartup + ReplicaAckBuildRetrySeconds;
        }

        // The worker rebuilt (or refused to rebuild) the evidence. A report is built
        // only from evidence that names this row's offered checkpoint, the offered ACK
        // session and the local actor; a busy store is retried a bounded number of
        // times and any other refusal ends the report quietly: the roster stays pending.
        private static void HandleReplicaAckEvidenceCompletion(
            CheckpointTransferWorker.Completion result)
        {
            PendingCheckpointTransferRequest row =
                result?.OwnerTicket as PendingCheckpointTransferRequest;
            CheckpointTransferWorkTicket ticket = result?.EntryReadTicket;
            if (row == null || ticket == null ||
                !ReferenceEquals(row.AckEvidenceTicket, ticket)) return;
            row.AckEvidenceTicket = null;
            if (row.Retired || !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !row.PassiveInstalled || row.AckReport != null || row.Admission == null ||
                row.Admission.AckContext == null || row.Request == null ||
                !row.IsPassiveCurrent()) return;

            CheckpointReplicaAckEvidence evidence = result.AckEvidence;
            if (result.Failure == CheckpointTransferWorkFailure.None && evidence != null)
            {
                CheckpointReplicaAckOfferContext offered = row.Admission.AckContext;
                if (evidence.SteamId != row.Request.Actor.m_SteamID ||
                    !evidence.Reference.Equals(offered.Reference) ||
                    evidence.SessionId != offered.SessionId ||
                    !CheckpointTransferMessageCodec.Frame.TryCreateDurableReplicaAck(
                        row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                        row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                        row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                        evidence.Reference, evidence.SessionId,
                        evidence.GetInstalledContainerDigest(),
                        evidence.GetRevisionIndexDigest(),
                        out CheckpointTransferMessageCodec.Frame report))
                {
                    row.AckSettled = true;
                    return;
                }
                row.AckReport = report;
                SendReplicaAckReport(row);
                return;
            }

            bool transient = result.Failure == CheckpointTransferWorkFailure.Storage;
            if (transient && row.AckBuildAttempts < MaximumReplicaAckBuildAttempts)
            {
                row.NextAckBuildAt = Time.realtimeSinceStartup + ReplicaAckBuildRetrySeconds;
                return;
            }
            row.AckSettled = true;
            if (result.Failure != CheckpointTransferWorkFailure.Cancelled)
                CoopMod.Logger.LogWarning("[ReplicaAck] The installed replica could not be " +
                    "re-verified for the host's replica report (" + result.AckBuildFailure +
                    "); the report is not sent.");
        }

        // Sends the finished report. The attempt is counted first, so a reentrant
        // callback cannot send more than the bound.
        private static bool SendReplicaAckReport(PendingCheckpointTransferRequest row)
        {
            if (row == null || row.AckReport == null || row.AckSends >= MaximumReplicaAckSends)
                return false;
            row.AckSends++;
            row.NextAckSendAt = Time.realtimeSinceStartup + ReplicaAckResendSeconds;
            if (row.AckSends >= MaximumReplicaAckSends) row.AckSettled = true;
            return SendCheckpointClientFrame(row, row.AckReport);
        }

        // The per-frame upkeep of the report: a busy rebuild is retried after its
        // delay and a finished report is repeated after its own, both within bounds.
        private static void UpdateReplicaAckReport(PendingCheckpointTransferRequest row,
            float now)
        {
            if (row == null || row.Retired || !row.PassiveInstalled ||
                row.Admission?.AckContext == null) return;
            if (row.AckReport != null)
            {
                if (row.AckSends < MaximumReplicaAckSends && now >= row.NextAckSendAt)
                    SendReplicaAckReport(row);
                return;
            }
            if (!row.AckSettled && row.AckEvidenceTicket == null &&
                row.AckBuildAttempts > 0 && now >= row.NextAckBuildAt)
                TryBeginReplicaAckReport(row);
        }

        internal static bool UpdateCheckpointTransferRetry()
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row == null) return false;
            if (!row.IsCurrent())
            {
                RetireCheckpointTransferRequest(row.Request, sendCancel: false);
                return true;
            }

            ReceivedCheckpointEntryOwner entryOwner = row.EntryOwner;
            if (entryOwner != null)
            {
                if (!entryOwner.IsTransferPreparationCurrent())
                {
                    RejectModernCheckpointTransfer(row,
                        "The exact received checkpoint source no longer belongs to the active attempt.");
                    if (ReferenceEquals(row.EntryOwner, entryOwner))
                        entryOwner.RetireExact();
                    return true;
                }
                entryOwner.TryQueueNextSourceWork();
            }

            UpdateReplicaAckReport(row, Time.realtimeSinceStartup);
            float now = Time.realtimeSinceStartup;
            if (row.ReturningGate != null && entryOwner != null)
                entryOwner.TickReturningDecision(row, now);
            if (row.PassiveInstalled)
            {
                AuthenticatedCheckpointSelectionAgreement agreement =
                    row.SelectionAgreement;
                if (agreement != null)
                {
                    if (!agreement.IsPassiveCurrent())
                        RetireCheckpointTransferRequest(row.Request, sendCancel: false);
                    return true;
                }
                if (row.SelectionAgreementDeadlineAt <= 0f ||
                    now >= row.SelectionAgreementDeadlineAt)
                    RejectModernCheckpointTransfer(row,
                        "The passive checkpoint was installed, but the host did not confirm the accepted load attempt.");
                return true;
            }
            if (!row.OfferAccepted)
            {
                if (now >= row.RequestDeadlineAt)
                {
                    RejectModernCheckpointTransfer(row,
                        "The authenticated checkpoint transfer did not receive an Offer before its deadline.");
                    return true;
                }
                if (now >= row.NextRequestRetryAt)
                {
                    row.NextRequestRetryAt = now + ModernCheckpointRequestRetrySeconds;
                    row.RequestRetryCount++;
                    if (!TrySendCheckpointRequest(row))
                    {
                        // Queue pressure is bounded by the fixed request deadline;
                        // duplicate retry traffic never moves that deadline.
                        row.NextRequestRetryAt = now + 1f;
                    }
                }
                return true;
            }

            float idleLimit = row.ReservationQueued || row.InstallQueued ||
                row.AppendsInFlight > 0
                ? ModernCheckpointWorkerWaitSeconds
                : ModernCheckpointTransferIdleSeconds;
            if (now - row.LastProgressAt >= idleLimit)
                RejectModernCheckpointTransfer(row,
                    "The authenticated checkpoint transfer stopped making progress.");
            return true;
        }

        private static bool TryAcceptCheckpointTransferCompletion(
            PendingCheckpointTransferRequest row,
            CheckpointTransferReservation reservation,
            CheckpointReplicaInstallReceipt receipt)
        {
            if (row == null || reservation == null || receipt == null ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) || row.Retired ||
                !ReferenceEquals(row.TransferAttempt, reservation.Attempt) ||
                !ReferenceEquals(row.Reservation, reservation) ||
                !ReferenceEquals(row.Support, reservation.Attempt.Support) ||
                row.Support == null || !row.Support.IsBoundTo(row.Admission) ||
                !row.IsCurrent() || !row.IsPassiveCurrent() ||
                !reservation.Attempt.CanAcceptCompletion)
                return false;
            if (!reservation.Attempt.TryAcceptCompletion()) return false;
            // No callback-capable queries follow the sticky completion claim.
            // These exact identity reads catch main-thread replacement before the
            // passive result is published, while cancellation after the claim can
            // no longer rewrite an accepted terminal completion.
            return ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                !row.Retired && ReferenceEquals(row.TransferAttempt, reservation.Attempt) &&
                ReferenceEquals(row.Reservation, reservation) &&
                ReferenceEquals(row.Support, reservation.Attempt.Support) &&
                row.Support.IsBoundTo(row.Admission) && row.IsPassiveCurrent();
        }

        internal static void PumpCheckpointTransferCleanup()
        {
            for (int index = retiredCheckpointTransferCleanups.Count - 1;
                 index >= 0; index--)
            {
                RetiredCheckpointTransferCleanup cleanup =
                    retiredCheckpointTransferCleanups[index];
                if (CheckpointTransferWorker.TryQueueReceiverCleanup(
                        cleanup.TransferId, cleanup.Attempt, cleanup.Reservation))
                    retiredCheckpointTransferCleanups.RemoveAt(index);
            }
        }

        internal static void QueueCheckpointTransferShutdownCleanup()
        {
            for (int index = retiredCheckpointTransferCleanups.Count - 1;
                 index >= 0; index--)
            {
                RetiredCheckpointTransferCleanup cleanup =
                    retiredCheckpointTransferCleanups[index];
                if (CheckpointTransferWorker.TryQueueShutdownReceiverCleanup(
                        cleanup.Attempt, cleanup.Reservation))
                    retiredCheckpointTransferCleanups.RemoveAt(index);
            }
        }

        private static void TryQueueCheckpointTransferInstall(
            PendingCheckpointTransferRequest row)
        {
            if (row == null || !row.EndReceived || row.InstallQueued ||
                row.PassiveInstalled || row.AppendsInFlight != 0 ||
                row.Support == null || row.Reservation == null ||
                row.NextChunkOffset != row.Support.ContainerLength ||
                !row.IsCurrent()) return;
            row.InstallQueued = true;
            if (!CheckpointTransferWorker.TryQueueReceiverInstall(row.TransferId,
                    row.TransferAttempt, row.Reservation, row.Support))
            {
                row.InstallQueued = false;
                FailCheckpointTransfer(row,
                    CheckpointTransferCancelReason.CapacityUnavailable);
            }
        }

        private static bool SendCheckpointCredit(
            PendingCheckpointTransferRequest row, long creditThrough)
        {
            if (row == null || row.Support == null || creditThrough <= 0 ||
                creditThrough > row.Support.ContainerLength ||
                !CheckpointTransferMessageCodec.Frame.TryCreateCredit(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                    (ulong)creditThrough,
                    out CheckpointTransferMessageCodec.Frame frame)) return false;
            return SendCheckpointClientFrame(row, frame);
        }

        private static bool SendCheckpointPassiveResult(
            PendingCheckpointTransferRequest row,
            CheckpointTransferPassiveResult result)
        {
            if (row == null || !CheckpointTransferMessageCodec.Frame.TryCreatePassiveResult(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID, result,
                    out CheckpointTransferMessageCodec.Frame frame)) return false;
            return SendCheckpointClientFrame(row, frame);
        }

        private static bool SendCheckpointClientFrame(
            PendingCheckpointTransferRequest row,
            CheckpointTransferMessageCodec.Frame frame)
        {
            return row != null && row.IsCurrent() &&
                CheckpointTransferMessageCodec.TryEncode(frame, out byte[] bytes) &&
                row.Transport.SendBinary(row.Request.Host, bytes,
                    EP2PSend.k_EP2PSendReliable, 0, row.IsCurrent);
        }

        private static void FailCheckpointTransfer(
            PendingCheckpointTransferRequest row,
            CheckpointTransferCancelReason reason)
        {
            if (row == null || row.Retired) return;
            if (row.IsCurrent() && CheckpointTransferMessageCodec.Frame.TryCreateCancel(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID, reason,
                    out CheckpointTransferMessageCodec.Frame cancel))
                SendCheckpointClientFrame(row, cancel);
            SendCheckpointPassiveResult(row, CheckpointTransferPassiveResult.Refused);
            RetireCheckpointTransferRequest(row.Request, sendCancel: false);
            ReportBootstrapTransferEnded(row,
                "the transfer of the host's new world failed (" + reason + ")");
        }

        // An entrant's H2 row ends only through its route. Explicit failures
        // tell the route why at once; a row that lapses with its session is
        // found by the route's own owner check.
        private static void ReportBootstrapTransferEnded(
            PendingCheckpointTransferRequest row, string reason)
        {
            INativeBootstrapEntrantH2Binding binding = row?.Request?.Bootstrap;
            if (binding == null) return;
            try { binding.ReportTransferFailure(reason); }
            catch (Exception) { }
        }

        private static void RejectModernCheckpointTransfer(
            PendingCheckpointTransferRequest row, string error)
        {
            if (row == null || row.Retired ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !row.IsCurrent() || row.Retired ||
                !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                !row.IsPassiveCurrent()) return;
            RetireCheckpointTransferRequest(row.Request, sendCancel: false);
            receivedSaveLoadGeneration++;
            if (ReferenceEquals(receivedSaveRequestContext, row.Request))
                receivedSaveRequestContext = null;
            RevokeReceivedSaveEvidence(revokeCacheClaim: true);
            ClearReceiveBuffer();
            pendingSlotData = null;
            pendingSenderHost = CSteamID.Nil;
            pendingSaveFilename = null;
            pendingHostSlotFilename = null;
            pendingWorldSeed = -1;
            pendingCoopPositionsReceived = false;
            pendingCoopPositionsJson = null;
            receiveStarted = false;
            transferCompletionReceived = false;
            awaitingFullTransferAfterCacheRefusal = false;
            ClearPendingSaveRequest();
            if (row.Request.Bootstrap != null)
            {
                // The entrant route, not the lobby UI, owns this load's failure.
                row.Request.Bootstrap.ReportTransferFailure(string.IsNullOrEmpty(error)
                    ? "the new-game world transfer was refused" : error);
                return;
            }
            if (!string.IsNullOrEmpty(error)) OnTransferError?.Invoke(error);
        }

        private static void RetireCheckpointTransferAttempt(
            PendingCheckpointTransferRequest row)
        {
            if (row == null) return;
            row.EntryOwner?.ReleaseReturningWaitForRetiredRow(row);
            RetireReceivedEntryOwnerForRow(row);
            row.SelectionBaselineTicket?.Cancel();
            row.SelectionBaselineTicket = null;
            row.EntryMaterializationTicket?.Cancel();
            row.EntryMaterializationTicket = null;
            row.SelectionMaterializationQueued = false;
            row.AckEvidenceTicket?.Cancel();
            row.AckEvidenceTicket = null;
            row.AckReport = null;
            CheckpointTransferAttempt attempt = row.TransferAttempt;
            CheckpointTransferReservation reservation = row.Reservation;
            bool workerMayOwnReservation = row.ReservationQueued ||
                row.AppendsInFlight != 0 || row.InstallQueued;
            row.TransferAttempt = null;
            row.Admission = null;
            row.Support = null;
            row.Reservation = null;
            row.NextChunkOffset = 0;
            row.GrantedThrough = 0;
            row.AppendsInFlight = 0;
            row.ReservationQueued = false;
            row.InstallQueued = false;
            row.EndReceived = false;
            row.EndDigest = null;
            row.PassiveInstalled = false;
            row.PassiveInstallReceipt = null;
            row.SelectionAgreement = null;
            row.SelectionAgreementDeadlineAt = 0f;
            if (attempt == null) return;
            attempt.TryCancel();
            if (reservation == null && !workerMayOwnReservation)
            {
                attempt.TryAcknowledgeNoWorker();
                return;
            }
            ScheduleCheckpointTransferCleanup(row.TransferId, attempt, reservation);
        }

        private static void ScheduleCheckpointTransferCleanup(Guid transferId,
            CheckpointTransferAttempt attempt,
            CheckpointTransferReservation reservation)
        {
            if (attempt == null) return;
            attempt.TryCancel();
            if (reservation == null && attempt.IsSettled) return;
            if (CheckpointTransferWorker.TryQueueReceiverCleanup(
                    transferId, attempt, reservation)) return;
            foreach (RetiredCheckpointTransferCleanup cleanup in
                retiredCheckpointTransferCleanups)
                if (ReferenceEquals(cleanup.Attempt, attempt)) return;
            retiredCheckpointTransferCleanups.Add(
                new RetiredCheckpointTransferCleanup(transferId, attempt, reservation));
        }

        internal static void RetireCheckpointTransferForPeer(CSteamID peer)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row != null && (row.Request.Host == peer || row.Request.Actor == peer))
                RetireCheckpointTransferRequest(row.Request, sendCancel: false);
        }

        internal static void RetireCheckpointTransferForSession(
            ActorOperationSessionBinding session)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row != null && ReferenceEquals(row.Session, session))
                RetireCheckpointTransferRequest(row.Request, sendCancel: false);
        }

        private static bool TryCreateModernCheckpointTransferRequest(
            ReceivedSaveRequestContext request, out bool handled)
        {
            handled = false;
            SteamP2PManager.CheckpointSlotMarker marker =
                SteamP2PManager.ClassifyCheckpointSlot(request?.Attempt?.SaveSlotName);
            if (marker == SteamP2PManager.CheckpointSlotMarker.Legacy) return false;
            handled = true;
            if (marker != SteamP2PManager.CheckpointSlotMarker.Modern || request == null ||
                !IsReceivedSaveRequestContextCurrent(request) ||
                !SteamP2PManager.TryGetCheckpointCampaignId(
                    request.Attempt.SaveSlotName, out Guid campaignId)) return false;

            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row != null && ReferenceEquals(row.Request, request) && row.IsCurrent())
            {
                if (row.PassiveInstalled) return true;
                return TrySendCheckpointRequest(row);
            }
            return TryStartCheckpointTransferRow(request, campaignId);
        }

        private static bool TryStartCheckpointTransferRow(
            ReceivedSaveRequestContext request, Guid campaignId)
        {
            ReliableTransport reliable = request.Transport?.Reliable;
            PendingCheckpointTransferRequest row;
            if (reliable == null ||
                !reliable.TryGetLocalSession(out CSteamID transportLobby,
                    out ulong localNonce) || transportLobby != request.LobbyId ||
                !reliable.TryCaptureRemoteNonceLifetime(request.Host,
                    out ulong hostNonce, out object hostNonceLifetime)) return false;

            // Capture only the native path string here. Resolving, normalizing,
            // probing, or creating the catalog happens later on the worker.
            string nativeSaveFolder;
            try { nativeSaveFolder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(nativeSaveFolder) || nativeSaveFolder.Length > 4096 ||
                !IsReceivedSaveRequestContextCurrent(request) ||
                !ReferenceEquals(receivedSaveRequestContext, request) ||
                request.Generation != receivedSaveLoadGeneration ||
                !ReferenceEquals(request.Transport, SteamP2PManager.Instance) ||
                !ReferenceEquals(request.Attempt,
                    request.Transport.ActiveWorldEntryAttempt)) return false;

            row = new PendingCheckpointTransferRequest(request,
                Guid.NewGuid(), campaignId, reliable, localNonce,
                hostNonce, hostNonceLifetime, nativeSaveFolder);
            PendingCheckpointTransferRequest previous = pendingCheckpointTransferRequest;
            if (previous != null)
                RetireCheckpointTransferRequest(previous.Request, sendCancel: false);
            pendingCheckpointTransferRequest = row;
            var selectionBaselineTicket = new CheckpointTransferWorkTicket();
            row.SelectionBaselineTicket = selectionBaselineTicket;
            if (!CheckpointTransferWorker.TryQueueReceivedSelectionBaseline(row,
                    nativeSaveFolder, campaignId,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    selectionBaselineTicket))
            {
                selectionBaselineTicket.Cancel();
                row.SelectionBaselineTicket = null;
                row.Retired = true;
                if (ReferenceEquals(pendingCheckpointTransferRequest, row))
                    pendingCheckpointTransferRequest = null;
                return false;
            }
            if (!TrySendCheckpointRequest(row))
            {
                selectionBaselineTicket.Cancel();
                row.Retired = true;
                if (ReferenceEquals(pendingCheckpointTransferRequest, row))
                    pendingCheckpointTransferRequest = null;
                return false;
            }
            DisarmPendingSaveRequest();
            return true;
        }

        /// <summary>
        /// Entrant: the modern request for exactly the announced H2 of the
        /// bound enrollment. Its campaign comes from that announced reference;
        /// a new-game attempt has no slot marker.
        /// </summary>
        private static bool TryCreateBootstrapCheckpointTransferRequest(
            ReceivedSaveRequestContext request)
        {
            INativeBootstrapEntrantH2Binding binding = request?.Bootstrap;
            CampaignRevisionReference h2 = binding?.H2Reference;
            if (binding == null || h2 == null || h2.CampaignId == Guid.Empty ||
                !IsReceivedSaveRequestContextCurrent(request)) return false;

            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row != null && ReferenceEquals(row.Request, request) && row.IsCurrent())
            {
                if (row.PassiveInstalled) return true;
                return TrySendCheckpointRequest(row);
            }
            return TryStartCheckpointTransferRow(request, h2.CampaignId);
        }

        private static bool TrySendCheckpointRequest(
            PendingCheckpointTransferRequest row)
        {
            return row != null && row.IsCurrent() &&
                CheckpointTransferMessageCodec.Frame.TryCreateRequest(row.TransferId,
                    row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                    out CheckpointTransferMessageCodec.Frame frame) &&
                CheckpointTransferMessageCodec.TryEncode(frame, out byte[] bytes) &&
                row.Transport.SendBinary(row.Request.Host, bytes,
                    EP2PSend.k_EP2PSendReliable, 0, row.IsCurrent);
        }

        private static bool IsCurrentCheckpointTransferRequest(
            ReceivedSaveRequestContext request) =>
            pendingCheckpointTransferRequest != null &&
            ReferenceEquals(pendingCheckpointTransferRequest.Request, request) &&
            pendingCheckpointTransferRequest.IsCurrent();

        private static bool IsLegacyCheckpointRequest(WorldEntryLoadAttempt attempt) =>
            SteamP2PManager.ClassifyCheckpointSlot(attempt?.SaveSlotName) ==
                SteamP2PManager.CheckpointSlotMarker.Legacy;

        private static void RetireCheckpointTransferRequest(
            ReceivedSaveRequestContext request, bool sendCancel = true)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            if (row == null || request != null &&
                !ReferenceEquals(row.Request, request)) return;
            if (sendCancel && row.IsCurrent() &&
                CheckpointTransferMessageCodec.Frame.TryCreateCancel(
                    row.TransferId, row.Attempt.LobbyId, row.Attempt.HostSteamId,
                    row.Attempt.SessionEpoch, row.Attempt.WorldGenerationId,
                    row.Attempt.LoadId, row.Request.Actor.m_SteamID,
                    CheckpointTransferCancelReason.Superseded,
                    out CheckpointTransferMessageCodec.Frame cancel))
                SendCheckpointClientFrame(row, cancel);
            row.Retired = true;
            RetireCheckpointTransferAttempt(row);
            if (ReferenceEquals(pendingCheckpointTransferRequest, row))
                pendingCheckpointTransferRequest = null;
        }
    }
}
