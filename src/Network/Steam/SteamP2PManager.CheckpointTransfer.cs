using System;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Host-side proof, minted only by the native bootstrap coordinator, that
    /// an authenticated peer is an admitted entrant of the exact published
    /// enrollment for this new-game attempt. The attempt-wide checks bind the
    /// released host world and its published H2; the peer checks add the
    /// entrant's admitted, unrefused slot. It carries no install, selection,
    /// or gameplay capability.
    /// </summary>
    internal interface INativeBootstrapCheckpointTransferAdmission
    {
        CampaignRevisionReference H2Reference { get; }
        bool IsPeerCurrent();
        bool IsPeerPassiveCurrent();
        bool IsAttemptCurrent();
        bool IsAttemptPassiveCurrent();
        bool HasSameAttemptSource(INativeBootstrapCheckpointTransferAdmission other);
        bool TryGetReleasedStorage(out string catalogRoot, out Guid campaignId,
            out Guid storeId, out ulong selectionGeneration);
        bool AcknowledgePublished();
    }

    public partial class SteamP2PManager
    {
        internal enum CheckpointSlotMarker
        {
            Legacy,
            Modern,
            InvalidReserved
        }

        /// <summary>
        /// Exact host-side proof that one authenticated peer is the recipient of
        /// the current accepted initial/running-join attempt. This token carries
        /// no selected-store, export, replica, or gameplay capability.
        /// </summary>
        internal sealed class AcceptedCheckpointTransferRequest
        {
            private readonly SteamP2PManager owner;
            private readonly CSteamID peer;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly object admission;
            private readonly AcceptedRunningGameJoin runningJoin;
            private readonly ReliableTransport reliable;
            private readonly CSteamID transportLobby;
            private readonly ulong localNonce;
            private readonly object localNonceLifetime;
            private readonly ulong remoteNonce;
            private readonly object remoteNonceLifetime;
            private readonly INativeBootstrapCheckpointTransferAdmission nativeBootstrap;

            internal AcceptedCheckpointTransferRequest(SteamP2PManager owner,
                CSteamID peer, ActorOperationSessionBinding session,
                WorldEntryLoadAttempt attempt, object admission,
                ReliableTransport reliable,
                CSteamID transportLobby, ulong localNonce,
                object localNonceLifetime, ulong remoteNonce,
                object remoteNonceLifetime,
                INativeBootstrapCheckpointTransferAdmission nativeBootstrap = null)
            {
                this.nativeBootstrap = nativeBootstrap;
                this.owner = owner;
                this.peer = peer;
                this.session = session;
                this.attempt = attempt;
                this.admission = admission;
                this.runningJoin = admission as AcceptedRunningGameJoin;
                this.reliable = reliable;
                this.transportLobby = transportLobby;
                this.localNonce = localNonce;
                this.localNonceLifetime = localNonceLifetime;
                this.remoteNonce = remoteNonce;
                this.remoteNonceLifetime = remoteNonceLifetime;
            }

            internal SteamP2PManager Owner => owner;
            internal CSteamID Peer => peer;
            internal ActorOperationSessionBinding Session => session;
            internal WorldEntryLoadAttempt Attempt => attempt;
            internal bool IsRunningJoin => runningJoin != null;
            internal object Admission => admission;
            internal ReliableTransport Reliable => reliable;
            internal CSteamID TransportLobby => transportLobby;
            internal ulong LocalNonce => localNonce;
            internal object LocalNonceLifetime => localNonceLifetime;
            /// <summary>
            /// Non-null only for an admitted entrant of a released native
            /// new-game attempt; such a request serves only that attempt's H2.
            /// </summary>
            internal INativeBootstrapCheckpointTransferAdmission NativeBootstrapAdmission =>
                nativeBootstrap;

            /// <summary>
            /// Mints an attempt-wide lifetime from this genuine current peer
            /// request, then drops the request and its remote nonce entirely.
            /// </summary>
            internal bool TryCreateAttemptSourceAdmission(
                out AcceptedCheckpointTransferAttemptAdmission attemptAdmission) =>
                AcceptedCheckpointTransferAttemptAdmission.TryCreateFromCurrentRequest(
                    this, out attemptAdmission);

            internal bool IsCurrent()
            {
                if (!IsPassiveCurrent() || owner == null ||
                    !owner.IsCurrentHostSaveRequestAdmission(peer, admission) ||
                    (nativeBootstrap != null && !nativeBootstrap.IsPeerCurrent()))
                    return false;
                return IsPassiveCurrent();
            }

            private bool IsTransportLifetimeCurrent()
            {
                return owner != null && reliable != null &&
                    ReferenceEquals(owner.Reliable, reliable) &&
                    transportLobby != CSteamID.Nil && localNonce != 0 &&
                    localNonceLifetime != null && remoteNonce != 0 &&
                    remoteNonceLifetime != null &&
                    reliable.IsLocalNonceLifetimeCurrent(transportLobby, localNonce,
                        localNonceLifetime) &&
                    reliable.IsRemoteNonceLifetimeCurrent(peer, remoteNonce,
                        remoteNonceLifetime);
            }

            private bool IsAdmissionIdentityCurrent()
            {
                if (runningJoin != null)
                {
                    return ReferenceEquals(admission, runningJoin) &&
                        runningJoin.Peer.m_SteamID == peer.m_SteamID &&
                        ReferenceEquals(runningJoin.Session, session) &&
                        ReferenceEquals(runningJoin.Attempt, attempt) &&
                        Time.realtimeSinceStartup < runningJoin.ExpiresAt &&
                        owner.acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                            out AcceptedRunningGameJoin current) &&
                        ReferenceEquals(current, runningJoin);
                }

                return ReferenceEquals(admission, attempt) &&
                    ReferenceEquals(owner.activeWorldEntryAttempt, attempt);
            }

            /// <summary>Identity-only close after callback-capable admission.</summary>
            internal bool IsPassiveCurrent()
            {
                if (owner == null || attempt == null || session == null ||
                    peer == CSteamID.Nil || peer.m_SteamID == session.HostSteamId ||
                    !ReferenceEquals(SteamP2PManager.Instance, owner) ||
                    !ReferenceEquals(owner.worldEntrySession, session) ||
                    session.Role != ActorOperationSessionRole.Host ||
                    attempt.LobbyId != session.LobbyId ||
                    attempt.HostSteamId != session.HostSteamId ||
                    attempt.SessionEpoch != session.Epoch ||
                    !attempt.Contains(peer.m_SteamID) ||
                    !IsTransportLifetimeCurrent())
                    return false;

                bool admissionCurrent;
                if (runningJoin != null)
                {
                    admissionCurrent = IsAcceptedRunningJoinHostSaveCurrent(runningJoin);
                }
                else
                {
                    admissionCurrent = true;
                }

                // The host admission observer above can reenter session/transport
                // setup. Finish by closing the exact original admission and nonce
                // lifetimes without another callback-bearing query.
                return admissionCurrent && IsAdmissionIdentityCurrent() &&
                    IsNativeBootstrapShapeCurrent() &&
                    ReferenceEquals(owner.worldEntrySession, session) &&
                    ReferenceEquals(SteamP2PManager.Instance, owner) &&
                    IsTransportLifetimeCurrent();
            }

            // An ordinary request is a Modern-slot load; a bootstrap request
            // is an initial new-game load with its admitted entrant token.
            private bool IsNativeBootstrapShapeCurrent() => nativeBootstrap == null
                ? !attempt.IsNewGame
                : attempt.IsNewGame && string.IsNullOrEmpty(attempt.SaveSlotName) &&
                  runningJoin == null && nativeBootstrap.IsPeerPassiveCurrent();
        }

        /// <summary>
        /// Request-free admission for one host world-entry attempt. It retains
        /// the original accepted attempt incarnation and the local reliable
        /// transport lifetime, but no recipient or remote peer nonce.
        /// </summary>
        internal sealed class AcceptedCheckpointTransferAttemptAdmission
        {
            private readonly SteamP2PManager owner;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly ActorOperationSessionBinding session;
            private readonly object admission;
            private readonly ReliableTransport reliable;
            private readonly CSteamID lobby;
            private readonly ulong localNonce;
            private readonly object localNonceLifetime;

            private AcceptedCheckpointTransferAttemptAdmission(
                SteamP2PManager capturedOwner, WorldEntryLoadAttempt capturedAttempt,
                ActorOperationSessionBinding capturedSession,
                object capturedAdmission, ReliableTransport capturedReliable,
                CSteamID capturedLobby, ulong capturedLocalNonce,
                object capturedLocalLifetime)
            {
                owner = capturedOwner;
                attempt = capturedAttempt;
                session = capturedSession;
                admission = capturedAdmission;
                reliable = capturedReliable;
                lobby = capturedLobby;
                localNonce = capturedLocalNonce;
                localNonceLifetime = capturedLocalLifetime;
            }

            internal static bool TryCreateFromCurrentRequest(
                AcceptedCheckpointTransferRequest request,
                out AcceptedCheckpointTransferAttemptAdmission attemptAdmission)
            {
                attemptAdmission = null;
                if (request == null || !request.IsCurrent() || request.Reliable == null ||
                    !ReferenceEquals(request.Owner?.Reliable, request.Reliable) ||
                    request.Attempt == null || request.Session == null ||
                    request.Admission == null || request.TransportLobby == CSteamID.Nil ||
                    request.LocalNonce == 0 || request.LocalNonceLifetime == null)
                    return false;
                var candidate = new AcceptedCheckpointTransferAttemptAdmission(
                    request.Owner, request.Attempt, request.Session, request.Admission,
                    request.Reliable, request.TransportLobby, request.LocalNonce,
                    request.LocalNonceLifetime);
                if (!candidate.IsPassiveCurrent()) return false;
                attemptAdmission = candidate;
                return true;
            }

            internal WorldEntryLoadAttempt Attempt => attempt;
            internal ActorOperationSessionBinding Session => session;
            internal ReliableTransport Reliable => reliable;
            internal CSteamID Lobby => lobby;
            internal ulong LocalNonce => localNonce;
            internal object LocalNonceLifetime => localNonceLifetime;

            internal bool IsCurrent()
            {
                if (!IsPassiveCurrent()) return false;
                bool admissionCurrent = admission is AcceptedRunningGameJoin runningJoin
                    ? IsAcceptedRunningJoinHostSaveCurrent(runningJoin)
                    : ReferenceEquals(admission, attempt) &&
                      owner.IsCurrentWorldEntryAttempt(attempt);
                return admissionCurrent && IsPassiveCurrent();
            }

            internal bool IsPassiveCurrent()
            {
                if (owner == null || attempt == null || session == null ||
                    session.Role != ActorOperationSessionRole.Host ||
                    !attempt.MatchesSession(session) ||
                    !ReferenceEquals(SteamP2PManager.Instance, owner) ||
                    !ReferenceEquals(owner.worldEntrySession, session) ||
                    reliable == null || !ReferenceEquals(owner.Reliable, reliable) ||
                    lobby == CSteamID.Nil || lobby.m_SteamID != attempt.LobbyId ||
                    localNonce == 0 || localNonceLifetime == null ||
                    !reliable.IsLocalNonceLifetimeCurrent(lobby, localNonce,
                        localNonceLifetime)) return false;

                if (admission is AcceptedRunningGameJoin runningJoin)
                    return ReferenceEquals(runningJoin.Attempt, attempt) &&
                        ReferenceEquals(runningJoin.Session, session) &&
                        Time.realtimeSinceStartup < runningJoin.ExpiresAt &&
                        owner.acceptedRunningGameJoins.TryGetValue(
                            runningJoin.Peer.m_SteamID,
                            out AcceptedRunningGameJoin current) &&
                        ReferenceEquals(current, runningJoin) &&
                        ReferenceEquals(owner.worldEntrySession, session);

                return ReferenceEquals(admission, attempt) &&
                    ReferenceEquals(owner.activeWorldEntryAttempt, attempt) &&
                    ReferenceEquals(owner.worldEntrySession, session);
            }

            internal bool HasSameAttemptSourceIdentity(
                AcceptedCheckpointTransferAttemptAdmission other) => other != null &&
                ReferenceEquals(owner, other.owner) &&
                ReferenceEquals(attempt, other.attempt) &&
                ReferenceEquals(session, other.session) &&
                ReferenceEquals(admission, other.admission) &&
                ReferenceEquals(reliable, other.reliable) && lobby == other.lobby &&
                localNonce == other.localNonce &&
                ReferenceEquals(localNonceLifetime, other.localNonceLifetime);
        }

        // Implemented with the native bootstrap host. Suites that link this
        // file without it refuse every new-game checkpoint request.
        partial void TryCaptureNativeBootstrapCheckpointTransferAdmission(
            CSteamID peer, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            ref INativeBootstrapCheckpointTransferAdmission admission);

        /// <summary>
        /// Binds the decoded request identity to the current real transport
        /// admission. The frame itself is never accepted as authority.
        /// </summary>
        internal bool TryCaptureHostCheckpointTransferRequest(CSteamID peer,
            ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
            out AcceptedCheckpointTransferRequest request)
        {
            request = null;
            if (peer == CSteamID.Nil || peer.m_SteamID != receiverSteamId)
                return false;

            SteamP2PManager owner = this;
            ActorOperationSessionBinding session = worldEntrySession;
            ReliableTransport reliable = Reliable;
            if (session?.Role != ActorOperationSessionRole.Host || reliable == null ||
                !reliable.TryCaptureLocalNonceLifetime(out CSteamID transportLobby,
                    out ulong localNonce, out object localNonceLifetime) ||
                transportLobby.m_SteamID != lobbyId || localNonce == 0 ||
                !reliable.TryCaptureRemoteNonceLifetime(peer, out ulong remoteNonce,
                    out object remoteNonceLifetime) ||
                !TryCaptureHostSaveRequestAdmission(peer, out object admission))
                return false;

            AcceptedRunningGameJoin runningJoin = admission as AcceptedRunningGameJoin;
            WorldEntryLoadAttempt attempt = runningJoin?.Attempt ??
                admission as WorldEntryLoadAttempt;
            if (session?.Role != ActorOperationSessionRole.Host || attempt == null ||
                attempt.LobbyId != lobbyId ||
                attempt.HostSteamId != hostSteamId ||
                attempt.SessionEpoch != sessionEpoch ||
                attempt.WorldGenerationId != worldGenerationId ||
                attempt.LoadId != loadId || session.LobbyId != lobbyId ||
                session.HostSteamId != hostSteamId || session.Epoch != sessionEpoch ||
                !attempt.Contains(receiverSteamId) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamP2PManager.Instance, this))
                return false;

            // A new-game attempt has no Modern slot: its only checkpoint source
            // is the released bootstrap H2, served solely to admitted entrants
            // of the initial attempt.
            INativeBootstrapCheckpointTransferAdmission nativeBootstrap = null;
            if (attempt.IsNewGame)
            {
                if (runningJoin != null || !string.IsNullOrEmpty(attempt.SaveSlotName))
                    return false;
                TryCaptureNativeBootstrapCheckpointTransferAdmission(peer, session,
                    attempt, ref nativeBootstrap);
                if (nativeBootstrap == null ||
                    !ReferenceEquals(worldEntrySession, session) ||
                    !ReferenceEquals(SteamP2PManager.Instance, this))
                    return false;
            }
            else if (ClassifyCheckpointSlot(attempt.SaveSlotName) !=
                CheckpointSlotMarker.Modern)
                return false;

            var candidate = new AcceptedCheckpointTransferRequest(owner, peer,
                session, attempt, admission, reliable, transportLobby,
                localNonce, localNonceLifetime, remoteNonce, remoteNonceLifetime,
                nativeBootstrap);
            if (!candidate.IsCurrent() || !ReferenceEquals(Reliable, reliable) ||
                !ReferenceEquals(worldEntrySession, session)) return false;
            request = candidate;
            return candidate.IsPassiveCurrent();
        }

        /// <summary>
        /// A lexical, disk-free classifier for the existing reserved basename
        /// namespace. Other coop_* names remain legacy names. Within the exact
        /// reserved shape, only canonical lowercase nonempty GUIDs are modern.
        /// </summary>
        internal static CheckpointSlotMarker ClassifyCheckpointSlot(string slot)
        {
            if (!CheckpointNativeMaterializationCodec.IsReservedBasename(slot))
                return CheckpointSlotMarker.Legacy;

            if (!slot.StartsWith("coop_", StringComparison.Ordinal) || slot.Length != 37)
                return CheckpointSlotMarker.InvalidReserved;
            bool anyNonZero = false;
            for (int index = 5; index < slot.Length; index++)
            {
                char value = slot[index];
                if (!(value >= '0' && value <= '9') &&
                    !(value >= 'a' && value <= 'f'))
                    return CheckpointSlotMarker.InvalidReserved;
                anyNonZero |= value != '0';
            }
            return anyNonZero ? CheckpointSlotMarker.Modern :
                CheckpointSlotMarker.InvalidReserved;
        }

        internal static bool TryGetCheckpointCampaignId(string slot,
            out Guid campaignId)
        {
            campaignId = Guid.Empty;
            return ClassifyCheckpointSlot(slot) == CheckpointSlotMarker.Modern &&
                Guid.TryParseExact(slot.Substring(5), "N", out campaignId) &&
                campaignId != Guid.Empty;
        }
    }
}
