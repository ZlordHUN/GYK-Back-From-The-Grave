using System;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Main-thread step of the client log relay (see <see cref="ClientLogRelay"/>).
        /// A fault only skips this frame's batch.
        /// </summary>
        private void TickClientLogRelay()
        {
            try { ClientLogRelay.Tick(this); }
            catch (Exception) { }
        }

        /// <summary>
        /// The host a client may send its log lines to right now: the current lobby's
        /// owner, compatibility-checked and not released, with this game's reliable
        /// session live in that lobby. The lobby and the session nonce name the
        /// connection, so a reconnect starts a new stream.
        /// </summary>
        internal bool TryGetLogRelayHost(out CSteamID host, out ulong lobbyId, out ulong nonce)
        {
            host = CSteamID.Nil;
            lobbyId = 0UL;
            nonce = 0UL;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (!SteamManager.Initialized || lobby == null || !lobby.IsInLobby || lobby.IsHost)
                return false;
            CSteamID currentLobby = lobby.CurrentLobbyID;
            if (currentLobby == CSteamID.Nil)
                return false;
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(currentLobby);
            if (owner == CSteamID.Nil || owner == SteamUser.GetSteamID() ||
                peerReleases.IsReleased(owner.m_SteamID) ||
                !lobby.IsPeerCompatibilityValidated(owner))
                return false;
            ReliableTransport transport = Reliable;
            if (transport == null ||
                !transport.TryGetLocalSession(out CSteamID sessionLobby, out ulong sessionNonce) ||
                sessionLobby != currentLobby)
                return false;
            host = owner;
            lobbyId = currentLobby.m_SteamID;
            nonce = sessionNonce;
            return true;
        }

        /// <summary>Client -> host: one batch of this game's log lines.</summary>
        internal bool SendClientLogBatch(byte[] frame)
        {
            if (frame == null || frame.Length < 1 || frame.Length > ClientLogRelay.MaxFrameBytes ||
                frame[0] != (byte)Op.ClientLogRelay)
                return false;
            return SendToHost(frame, EP2PSend.k_EP2PSendReliable);
        }

        /// <summary>
        /// Host: one client's batch of log lines. The admission gate already
        /// checked the direction, the session and the rate; the sender must also be
        /// a compatibility-checked member of this host's lobby.
        /// </summary>
        private void HandleClientLogRelay(CSteamID senderID, ref MsgReader reader)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                lobby.CurrentLobbyID == CSteamID.Nil ||
                !IsCurrentLobbyMember(senderID) ||
                !lobby.IsPeerCompatibilityValidated(senderID))
                return;
            if (!ClientLogRelay.TryReadFrame(ref reader, out byte flags, out uint dropped,
                    out System.Collections.Generic.List<string> entries))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            ClientLogRelay.WriteRelayedBatch(senderID, lobby.CurrentLobbyID.m_SteamID,
                flags, dropped, entries);
        }
    }
}
