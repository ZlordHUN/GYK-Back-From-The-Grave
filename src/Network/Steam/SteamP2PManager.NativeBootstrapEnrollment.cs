using System;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Production transport for opcode 127. Sends are reliable on the ordered
    /// gameplay channel and fenced by the caller's exact enrollment owner.
    /// </summary>
    internal sealed class SteamNativeBootstrapEnrollmentTransport :
        INativeBootstrapEnrollmentTransport
    {
        private readonly SteamP2PManager manager;
        private readonly ActorOperationSessionBinding session;

        internal SteamNativeBootstrapEnrollmentTransport(SteamP2PManager ownedManager,
            ActorOperationSessionBinding ownedSession)
        {
            manager = ownedManager;
            session = ownedSession;
        }

        public bool TrySendEnrollment(ulong recipientSteamId, byte[] frame,
            Func<bool> stillCurrent)
        {
            if (manager == null || session == null || recipientSteamId == 0UL ||
                frame == null || frame.Length == 0 ||
                !ReferenceEquals(SteamP2PManager.Instance, manager))
                return false;
            return manager.SendBinary(new CSteamID(recipientSteamId), frame,
                EP2PSend.k_EP2PSendReliable, 0,
                () => ReferenceEquals(SteamP2PManager.Instance, manager) &&
                    manager.IsCurrentNativeBootstrapEnrollmentSession(session) &&
                    (stillCurrent == null || stillCurrent()));
        }
    }

    public partial class SteamP2PManager
    {
        internal bool IsCurrentNativeBootstrapEnrollmentSession(
            ActorOperationSessionBinding session) =>
            session != null && ReferenceEquals(worldEntrySession, session) &&
            SteamLobbyManager.Instance?.IsInLobby == true;

        internal INativeBootstrapEnrollmentTransport CreateNativeBootstrapEnrollmentTransport(
            ActorOperationSessionBinding session) =>
            IsCurrentNativeBootstrapEnrollmentSession(session)
                ? new SteamNativeBootstrapEnrollmentTransport(this, session) : null;

        /// <summary>
        /// Opcode-127 receive boundary. It captures the exact world-entry
        /// session and lobby facts and hands the raw bytes to the receive
        /// gate, which checks the header, session tuple, role, sender, and
        /// enrollment expectation before decoding the body; the coordinator
        /// then compares the complete attempt tuple and enrollment identity.
        /// </summary>
        partial void HandleNativeBootstrapEnrollmentMessage(CSteamID sender,
            byte[] data, int length)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ActorOperationSessionBinding session = worldEntrySession;
            if (sender == CSteamID.Nil || lobby == null || session == null) return;

            var context = new NativeBootstrapEnrollmentReceiveContext(lobby.IsInLobby,
                session.Role == ActorOperationSessionRole.Host,
                session.Role == ActorOperationSessionRole.Client,
                session.LobbyId, session.HostSteamId, session.Epoch,
                session.LocalActorSteamId,
                peer => IsCurrentLobbyMember(new CSteamID(peer)),
                peer => lobby.IsPeerCompatibilityValidated(new CSteamID(peer)),
                peer => IsExactCurrentLobbyOwner(new CSteamID(peer)),
                () => ReferenceEquals(worldEntrySession, session) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby);
            // A newcomer prepare arrives before this client has any enrollment,
            // in the lobby or for its running join; the newcomer responder
            // admits and routes it itself.
            if (context.LocalIsClient &&
                CampaignNewcomerEntrant.TryAcceptPrepare(this, lobby, session,
                    sender.m_SteamID, data, length, context))
                return;
            if (NativeBootstrapEnrollmentReceiveGate.TryAdmit(sender.m_SteamID, data,
                    length, context, out NativeBootstrapEnrollmentCodec.Frame frame) !=
                    NativeBootstrapEnrollmentReceiveResult.Routed ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby))
                return;
            NativeBootstrapEnrollmentCoordinator.HandleFrame(sender.m_SteamID, frame,
                context.LocalIsHost, Time.realtimeSinceStartup);
        }

        partial void TryCaptureNativeBootstrapCheckpointTransferAdmission(
            CSteamID peer, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            ref INativeBootstrapCheckpointTransferAdmission admission)
        {
            admission = NativeCampaignBootstrapCoordinator
                .TryCaptureH2CheckpointTransferAdmission(this, peer.m_SteamID, session,
                    attempt, out INativeBootstrapCheckpointTransferAdmission captured)
                ? captured : null;
        }

        partial void ConfirmRunningJoinNewcomerPublication(ulong newcomer,
            WorldEntryInstalledReceipt installed)
        {
            if (newcomer != 0UL && installed != null && installed.HasCampaign)
                NativeBootstrapEnrollmentCoordinator.TryConfirmPublishedInstalled(newcomer,
                    installed.CampaignId, installed.Revision);
        }

        partial void PumpNativeBootstrapEnrollment()
        {
            NativeBootstrapEnrollmentCoordinator.Pump(Time.realtimeSinceStartup);
            CampaignNewcomerRunningJoinEnrollment.PumpCurrent();
            CampaignNewcomerEntrant.PumpRefusedHostStartLeave(this);
            NativeBootstrapEntrantRoute.PumpCurrent(this);
        }

        partial void RetireNativeBootstrapEnrollmentForSession(
            ActorOperationSessionBinding session)
        {
            if (session == null) return;
            NativeBootstrapEnrollmentCoordinator.ResetForSessionTeardown();
            CampaignNewcomerHostEnrollment.RetireForSessionTeardown();
            CampaignNewcomerRunningJoinEnrollment.RetireForSessionTeardown();
            CampaignNewcomerEntrant.RetireForSession(session);
            NativeCampaignBootstrapCoordinator.RetireReleasedHostWorld(session);
            NativeBootstrapEntrantRoute.RetireForSession(this, session);
        }
    }
}
