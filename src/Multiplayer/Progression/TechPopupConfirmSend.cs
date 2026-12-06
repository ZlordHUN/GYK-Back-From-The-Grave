using System;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of technology.popup:confirm:v1 and the test of who
    /// may announce a confirmation. The host command path is the only route a
    /// confirmation travels, so this is the one place that reads it.
    /// </summary>
    internal static class TechPopupConfirmSend
    {
        /// <summary>
        /// True when the sender is the host of this session. Only the host
        /// announces a confirmed popup, so a frame from any other peer is refused.
        /// A machine with no member host command path open has no host to match.
        /// </summary>
        internal static bool IsAuthoritativeHost(CSteamID sender)
        {
            HostCommandClientSender client = HostCommandClientSender.Current;
            return client != null && client.HostSteamId != 0UL && sender.m_SteamID == client.HostSteamId;
        }

        /// <summary>
        /// Sends one confirmation of a closed shared popup to the host, with a
        /// fresh intent. Nothing is applied here: the host decides it and
        /// announces it. Returns false with the reason when no request was sent.
        /// </summary>
        internal static bool TrySendMemberConfirmation(string presentationKind, string popupId, out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!TechPopupConfirmCodec.TryEncodePayload(presentationKind, popupId, out byte[] payload) ||
                !TechPopupConfirmCodec.TryDeriveTrigger(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the popup id is not a confirmable popup";
                return false;
            }

            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }
    }
}
