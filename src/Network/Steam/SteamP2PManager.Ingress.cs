using System;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // The log for frames dropped before dispatch: a player outside the lobby
        // on either native channel, an empty or oversized lobby-lane read, and a
        // packet that faulted on the way in. One line per sender and first byte
        // while its entry is held, from a bounded table, and at most 64 per
        // 30-second window, so a sender cannot turn dropped frames into a log
        // flood. Cleared with the warning throttles at both session boundaries.
        private readonly ReceiveFaultThrottle ingressDropLog = new ReceiveFaultThrottle(
            ReceiveFaultThrottle.DefaultMaxEntries, ReceiveFaultThrottle.DefaultIntervalSeconds);

        // Packets that faulted on the way in, each dropped on its own.
        private int containedPacketFaults;

        internal int ContainedPacketFaults => containedPacketFaults;

        /// <summary>
        /// The packet boundary of the channel-0 receive loop. Every parser and
        /// handler a packet reaches is meant to refuse what it cannot read, and
        /// the dispatch funnel contains handler faults, but the RNET envelope and
        /// acknowledgement handling, the native fragments, the native admission,
        /// the pre-lobby policy, the NPC-visual deferral and the funnel's own
        /// admission stage run outside that catch. If any of them throws, only
        /// that packet is dropped: the rest of the frame's packets and the pumps
        /// after the receive loop still run, so a sender cannot stall them with
        /// one malformed packet per frame.
        /// </summary>
        private void HandleIncomingPacketContained(CSteamID senderID, byte[] data, int length)
        {
            try
            {
                HandleIncomingPacket(senderID, data, length);
            }
            catch (Exception ex)
            {
                DropFaultedPacket(senderID, data, length, "channel 0", ex);
            }
        }

        /// <summary>
        /// The same boundary for the native lobby lane, which the chat channel's
        /// read loop feeds: its membership, compatibility and native admission
        /// gates and the lobby-lane dispatch run outside the funnel's catch too.
        /// </summary>
        internal void DispatchNativeLobbyLaneMessageContained(CSteamID senderID, byte[] data, int length)
        {
            try
            {
                DispatchNativeLobbyLaneMessage(senderID, data, length);
            }
            catch (Exception ex)
            {
                DropFaultedPacket(senderID, data, length, "lobby lane", ex);
            }
        }

        /// <summary>
        /// Counts a packet that faulted on the way in and logs it with its stack
        /// trace through the bounded drop log, keyed by its first byte. The line
        /// carries the running count, so faults the throttle held back still show.
        /// </summary>
        private void DropFaultedPacket(CSteamID senderID, byte[] data, int length, string route, Exception ex)
        {
            containedPacketFaults++;
            byte first = data != null && length > 0 && length <= data.Length ? data[0] : (byte)0;
            if (ingressDropLog.ShouldLog(first, senderID.m_SteamID, UnityEngine.Time.realtimeSinceStartup))
            {
                CoopMod.Logger.LogError(
                    $"[P2P] Dropped a packet from {senderID} ({route}, op=0x{first:X2}, {length} bytes) that " +
                    $"faulted on the way in ({containedPacketFaults} so far): {ex}");
            }
        }

        private void HandleIncomingPacket(CSteamID senderID, byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length) return;
            // Refuse before compatibility/native/RNET processing can recreate any
            // state for a peer already released during this lobby membership.
            if (peerReleases.IsReleased(senderID.m_SteamID)) return;

            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            bool isCurrentLobbyMember = IsCurrentLobbyMember(senderID);
            bool isCompatibilityValidated = isCurrentLobbyMember &&
                lobbyManager.IsPeerCompatibilityValidated(senderID);
            if (isCurrentLobbyMember && !isCompatibilityValidated)
            {
                // This gate intentionally precedes Reliable.HandleRawIncoming:
                // raw Steam P2P acceptance and a structural character handle are
                // not application admission and must not create RNET peer state.
                if (lobbyManager.IsHost)
                {
                    if (HandleCompatibilityHelloPacket(senderID, data, length))
                        return;
                }
                else if (IsExactCurrentLobbyOwner(senderID) &&
                         IsNativeLobbyKickPacket(data, length))
                {
                    DispatchApplicationMessage(senderID, data, length);
                    return;
                }

                if (loggedUnvalidatedPeerPackets.Add(senderID.m_SteamID))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropping traffic from unvalidated lobby member " +
                        senderID);
                }
                return;
            }

            // Compatibility bootstrap always travels natively, including a late
            // Hello after metadata has already admitted the peer. It is never
            // evidence that the negotiated application route should be native.
            if (isCurrentLobbyMember && data[0] == (byte)Op.Hello)
            {
                if (lobbyManager.IsHost) HandleCompatibilityHelloPacket(senderID, data, length);
                return;
            }

            if (Reliable != null && Reliable.HandleRawIncoming(senderID, data, length))
                return;

            bool isLobbyMember = IsCurrentLobbyMember(senderID);
            if (!isLobbyMember)
            {
                PreLobbyVerdict verdict = JudgePreLobbyPacket(senderID, data, length);
                if (verdict != PreLobbyVerdict.Admit)
                {
                    WarnDroppedNonMemberPacket(senderID, data, verdict);
                    return;
                }
            }
            else if (!IsKnownNativeUnreliablePacket(data, length) &&
                     Reliable != null &&
                     !Reliable.AcceptNativeInbound(senderID))
            {
                // Name the message: a native-reliable sender on a committed
                // channel loses this message (and the receiver its contents).
                if (length > 0 && ingressDropLog.ShouldLog(data[0], senderID.m_SteamID, UnityEngine.Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning("[RNET] Dropped native-reliable " + (Op)data[0] + " (" + length +
                        " bytes) from " + senderID.m_SteamID + " while the reliable channel is committed");
                return;
            }
            if (TryDeferNpcVisualPacket(senderID, data, length))
                return;

            DispatchApplicationMessage(senderID, data, length);
        }

        private void WarnDroppedNonMemberPacket(CSteamID senderID, byte[] data, PreLobbyVerdict verdict)
        {
            if (ingressDropLog.ShouldLog(data[0], senderID.m_SteamID, UnityEngine.Time.realtimeSinceStartup))
                CoopMod.Logger.LogWarning($"[P2P] Dropped application packet from non-member {senderID} ({verdict})");
        }

        /// <summary>An empty or oversized lobby-lane read, logged through the bounded drop log.</summary>
        internal void WarnInvalidLobbyLaneRead(CSteamID senderID, uint bytesRead)
        {
            if (ingressDropLog.ShouldLog(0, senderID.m_SteamID, UnityEngine.Time.realtimeSinceStartup))
                CoopMod.Logger.LogWarning(
                    $"[ChatSync] Dropped invalid native lobby message ({bytesRead} bytes) from {senderID}");
        }

        private static bool IsNativeLobbyKickPacket(byte[] data, int length)
        {
            return BinaryProtocolExtensions.IsBinaryMessage(data, length) &&
                   data[0] == (byte)Op.LobbyKick;
        }

        private static bool HandleCompatibilityHelloPacket(
            CSteamID senderID,
            byte[] data,
            int length)
        {
            if (SteamLobbyManager.Instance?.IsHost != true ||
                data == null || length < 2 || data[0] != (byte)Op.Hello)
            {
                return false;
            }

            try
            {
                var reader = new MsgReader(data, length);
                string version = reader.ReadString();
                string protocolRevision = reader.ReadString();
                string gameBuild = reader.ReadString();
                string authorityConfig = reader.ReadString();
                if (reader.Remaining != 0 || version.Length > 64 ||
                    protocolRevision.Length > 16 ||
                    !GameBuildIdentity.TryNormalize(gameBuild, out _) ||
                    !AuthorityConfigIdentity.TryNormalize(authorityConfig, out _))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped malformed compatibility hello from {senderID}");
                    return true;
                }

                SteamLobbyManager.Instance.HandleCompatibilityHello(
                    senderID,
                    version,
                    protocolRevision,
                    gameBuild,
                    authorityConfig);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped malformed compatibility hello from {senderID}: " +
                    ex.Message);
            }

            return true;
        }
    }
}
