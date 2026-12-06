using System;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>Send a binary message to one peer.</summary>
        public bool SendBinary(CSteamID recipientID, byte[] data,
            EP2PSend sendType = EP2PSend.k_EP2PSendReliable, int channel = 0) =>
            SendBinaryGuarded(recipientID, data, sendType, channel, null);

        internal bool SendBinary(CSteamID recipientID, byte[] data,
            EP2PSend sendType, int channel, Func<bool> isStillCurrent) =>
            SendBinaryGuarded(recipientID, data, sendType, channel,
                isStillCurrent);

        private bool SendBinaryGuarded(CSteamID recipientID, byte[] data,
            EP2PSend sendType, int channel, Func<bool> isStillCurrent) =>
            SendBinaryGuarded(recipientID, data, sendType, channel,
                isStillCurrent, alreadyPrepared: false);

        private bool SendPreparedBinaryGuarded(CSteamID recipientID,
            byte[] preparedData, EP2PSend sendType, int channel,
            Func<bool> isStillCurrent) =>
            SendBinaryGuarded(recipientID, preparedData, sendType, channel,
                isStillCurrent, alreadyPrepared: true);

        private bool SendBinaryGuarded(CSteamID recipientID, byte[] data,
            EP2PSend sendType, int channel, Func<bool> isStillCurrent,
            bool alreadyPrepared)
        {
            if (!SteamManager.Initialized) return false;
            if (recipientID == CSteamID.Nil || data == null || data.Length == 0)
                return false;
            // A released peer may be sent only the host's kick, decided below on
            // the frozen copy; anything else is refused before any work.
            if (IsPeerReleased(recipientID) && data[0] != (byte)Op.LobbyKick)
                return false;

            // Freeze the exact source bytes and current generation before any
            // caller predicate or callback-capable membership query can replace
            // the session. A delayed callback may refuse this frame, but it can
            // never cause old bytes to acquire a successor generation.
            ActorOperationSessionBinding preparedSession = worldEntrySession;
            byte[] preparedData;
            if (alreadyPrepared)
            {
                preparedData = data;
                if (!IsPreparedWorldApplicationPayloadCurrent(preparedData))
                    return false;
            }
            else
            {
                byte[] owned = (byte[])data.Clone();
                if (!TryPrepareWorldApplicationPayload(owned,
                        out preparedData) || preparedData == null ||
                    preparedData.Length == 0)
                    return false;
            }

            if (!ReferenceEquals(worldEntrySession, preparedSession) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                (isStillCurrent != null && !isStillCurrent()) ||
                !ReferenceEquals(worldEntrySession, preparedSession) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData))
                return false;

            bool currentLobbyMember = IsCurrentLobbyMember(recipientID);
            if (IsPeerReleased(recipientID) &&
                !IsHostKickForListedMember(preparedData, currentLobbyMember))
                return false;
            if ((isStillCurrent != null && !isStillCurrent()) ||
                !IsCurrentLobbyOutboundPacketAllowed(
                    recipientID, preparedData, currentLobbyMember))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Blocked send to unvalidated lobby member " +
                    recipientID);
                return false;
            }

            if (!ReferenceEquals(worldEntrySession, preparedSession) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;

            bool isLobbyKick = preparedData[0] == (byte)Op.LobbyKick;
            if (currentLobbyMember && isLobbyKick &&
                !SteamLobbyManager.Instance.IsPeerCompatibilityValidated(
                    recipientID))
            {
                return SendReliableWithBackpressure(recipientID, preparedData,
                    channel, isStillCurrent);
            }

            bool oversizedUnreliable = IsUnreliableSend(sendType) &&
                preparedData.Length > MaxUnreliablePacketBytes;
            if ((IsReliableSend(sendType) || oversizedUnreliable) &&
                Reliable != null && IsCurrentLobbyMember(recipientID))
            {
                ReliableSendDisposition disposition = Reliable.RouteSend(
                    recipientID, preparedData, channel, isStillCurrent, out _);
                if (disposition == ReliableSendDisposition.Handled)
                    return true;
                if (disposition == ReliableSendDisposition.Rejected)
                    return false;
            }

            if (!ReferenceEquals(worldEntrySession, preparedSession) ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;

            if (oversizedUnreliable)
            {
                RecordOversizedUnreliableFallback(recipientID, preparedData,
                    sendType, channel);
                return SendReliableWithBackpressure(recipientID, preparedData,
                    channel, isStillCurrent);
            }

            if (IsReliableSend(sendType))
                return SendReliableWithBackpressure(recipientID, preparedData,
                    channel, isStillCurrent);

            return (isStillCurrent == null || isStillCurrent()) &&
                ReferenceEquals(worldEntrySession, preparedSession) &&
                IsPreparedWorldApplicationPayloadCurrent(preparedData) &&
                SendBinaryImmediate(recipientID, preparedData, sendType, channel);
        }

        /// <summary>
        /// A release quarantines a peer's session, but it must not stop the host
        /// from telling a member that Steam still lists to leave: a member whose
        /// admission was rolled back and whose deferral then expired has no other
        /// way out, and a lost member Steam still lists can only be removed by a
        /// kick. So the one frame a released peer may still be sent is a native
        /// LobbyKick from the host that owns the lobby to a current member. It is
        /// decided on the frozen copy, with the membership already read.
        /// </summary>
        private static bool IsHostKickForListedMember(byte[] preparedData, bool currentLobbyMember)
        {
            return preparedData[0] == (byte)Op.LobbyKick && currentLobbyMember &&
                SteamLobbyManager.Instance?.IsHost == true &&
                IsExactCurrentLobbyOwner(SteamUser.GetSteamID());
        }
    }
}
