using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Broadcast a binary message to all lobby members except self.
        /// </summary>
        public void BroadcastBinary(byte[] data,
            EP2PSend sendType = EP2PSend.k_EP2PSendReliable,
            CSteamID? except = null) => TryBroadcastBinary(data, sendType, except);

        internal bool BroadcastBinary(byte[] data, EP2PSend sendType,
            Func<bool> isStillCurrent, CSteamID? except = null) =>
            TryBroadcastBinary(data, sendType, except, isStillCurrent);

        /// <summary>
        /// Broadcast a binary message and report whether every eligible peer
        /// accepted it into the transport queue.
        /// </summary>
        private bool TryBroadcastBinary(byte[] data,
            EP2PSend sendType = EP2PSend.k_EP2PSendReliable,
            CSteamID? except = null) =>
            TryBroadcastBinary(data, sendType, except, null);

        private bool TryBroadcastBinary(byte[] data, EP2PSend sendType,
            CSteamID? except, Func<bool> isStillCurrent) =>
            TryBroadcastBinaryReport(data, sendType, except, isStillCurrent, null, null);

        // The broadcast of TryBroadcastBinary, with a per-peer record for a caller that retries. attempted
        // gets each peer the loop reached and refused each peer whose send was refused. A guard that ends
        // the loop early leaves the later peers unattempted, and the caller counts those as not delivered.
        private bool TryBroadcastBinaryReport(byte[] data, EP2PSend sendType,
            CSteamID? except, Func<bool> isStillCurrent, List<CSteamID> attempted, List<CSteamID> refused)
        {
            // Own and frame the application bytes before any membership or
            // caller-supplied query can replace the active world/session.
            if (!TryFreezeCentralSendFrame(data, out byte[] preparedData))
                return false;
            ActorOperationSessionBinding sessionPin = worldEntrySession;
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            var lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (!SteamManager.Initialized || lobbyID == CSteamID.Nil ||
                lobbyManager?.IsInLobby != true ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;

            CSteamID[] peers = GetCurrentAdmittedRemotePeers();
            if (!ReferenceEquals(SteamLobbyManager.Instance, lobbyManager) ||
                lobbyManager.CurrentLobbyID != lobbyID ||
                !ReferenceEquals(worldEntrySession, sessionPin) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;
            bool allAccepted = true;
            for (int i = 0; i < peers.Length; i++)
            {
                if (!ReferenceEquals(SteamLobbyManager.Instance, lobbyManager) ||
                    lobbyManager.CurrentLobbyID != lobbyID ||
                    !ReferenceEquals(worldEntrySession, sessionPin) ||
                    !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                    (isStillCurrent != null && !isStillCurrent()))
                    return false;
                CSteamID peer = peers[i];
                if (peer == except)
                    continue;
                attempted?.Add(peer);
                if (!SendPreparedBinaryGuarded(peer, preparedData, sendType,
                        0, isStillCurrent))
                {
                    allAccepted = false;
                    refused?.Add(peer);
                }
            }

            return allAccepted;
        }

        /// <summary>
        /// Broadcast one WGO state envelope to the admitted remote peers and report each peer's outcome.
        /// Returns true only when every admitted peer was attempted and accepted.
        /// </summary>
        public bool BroadcastWGOStateSyncReport(byte[] payload, List<CSteamID> attempted, List<CSteamID> refused)
        {
            using (var w = new MsgWriter(Op.WGOStateSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinaryReport(w.ToArray(), EP2PSend.k_EP2PSendReliable, null, null,
                    attempted, refused);
            }
        }

        /// <summary>
        /// Send one WGO state envelope to one peer. The peer must be an admitted remote peer at the moment of
        /// the send; any other target is refused.
        /// </summary>
        public bool SendWGOStateSyncToPeer(CSteamID peer, byte[] payload)
        {
            using (var w = new MsgWriter(Op.WGOStateSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TrySendBinaryToAdmittedPeer(peer, w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private bool TrySendBinaryToAdmittedPeer(CSteamID peer, byte[] data, EP2PSend sendType)
        {
            if (!TryFreezeCentralSendFrame(data, out byte[] preparedData))
                return false;
            ActorOperationSessionBinding sessionPin = worldEntrySession;
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            var lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (!SteamManager.Initialized || lobbyID == CSteamID.Nil || lobbyManager?.IsInLobby != true)
                return false;

            CSteamID[] peers = GetCurrentAdmittedRemotePeers();
            bool admitted = false;
            for (int i = 0; i < peers.Length; i++)
                if (peers[i] == peer) admitted = true;
            if (!admitted ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobbyManager) ||
                lobbyManager.CurrentLobbyID != lobbyID ||
                !ReferenceEquals(worldEntrySession, sessionPin) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData))
                return false;
            return SendPreparedBinaryGuarded(peer, preparedData, sendType, 0, null);
        }

        /// <summary>Send binary message to the lobby host.</summary>
        public bool SendToHost(byte[] data,
            EP2PSend sendType = EP2PSend.k_EP2PSendReliable)
        {
            if (!TryFreezeCentralSendFrame(data, out byte[] preparedData))
                return false;
            ActorOperationSessionBinding sessionPin = worldEntrySession;
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            var lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil) return false;

            CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyID);
            return ReferenceEquals(SteamLobbyManager.Instance, lobbyManager) &&
                lobbyManager.CurrentLobbyID == lobbyID &&
                ReferenceEquals(worldEntrySession, sessionPin) &&
                IsPreparedWorldApplicationPayloadCurrent(preparedData) &&
                SendPreparedBinaryGuarded(hostID, preparedData, sendType, 0, null);
        }

        internal bool SendToHost(byte[] data, EP2PSend sendType,
            Func<bool> isStillCurrent)
        {
            if (!TryFreezeCentralSendFrame(data, out byte[] preparedData))
                return false;
            ActorOperationSessionBinding sessionPin = worldEntrySession;
            if (isStillCurrent == null || !isStillCurrent()) return false;
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            var lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil) return false;
            CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyID);
            return ReferenceEquals(SteamLobbyManager.Instance, lobbyManager) &&
                lobbyManager.CurrentLobbyID == lobbyID &&
                ReferenceEquals(worldEntrySession, sessionPin) &&
                IsPreparedWorldApplicationPayloadCurrent(preparedData) &&
                isStillCurrent() && SendPreparedBinaryGuarded(hostID,
                    preparedData, sendType, 0, isStillCurrent);
        }

        private bool TryFreezeCentralSendFrame(byte[] data,
            out byte[] preparedData)
        {
            preparedData = null;
            if (data == null || data.Length == 0) return false;
            byte[] owned = (byte[])data.Clone();
            return TryPrepareWorldApplicationPayload(owned,
                    out preparedData) && preparedData != null &&
                preparedData.Length > 0 &&
                IsPreparedWorldApplicationPayloadCurrent(preparedData);
        }
    }
}
