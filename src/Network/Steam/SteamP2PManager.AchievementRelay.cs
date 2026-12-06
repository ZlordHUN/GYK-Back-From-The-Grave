using System;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The platform achievement relay, opcode 137 (protocol 66, decision 114). The host sends one
    /// <see cref="AchievementRelayFrame"/> body per unlock only to members admitted at the earning event. The
    /// receiver decides what to do with it (see the native glue in
    /// Patches/Online/Progression/AchievementRelayPatches.cs). This partial moves bytes and nothing else.
    /// </summary>
    public partial class SteamP2PManager
    {
        public event Action<CSteamID, byte[]> OnAchievementRelayReceived;

        // Body: one AchievementRelayFrame, at most AchievementRelayFrame.MaxBodyBytes. Reliable, to one
        // peer frozen into the earning event's eligibility set. The central send rechecks current admission.
        public bool SendAchievementRelayToPeer(CSteamID peer, byte[] body)
        {
            if (peer == CSteamID.Nil || body == null || body.Length == 0 ||
                body.Length > AchievementRelayFrame.MaxBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.AchievementRelay, body.Length + 8))
            {
                writer.WriteBytes(body, 0, body.Length); // raw: the receiver reads the rest of the message as the frame
                return TrySendBinaryToAdmittedPeer(peer, writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleAchievementRelayMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.AchievementRelay || reader.Remaining <= 0 ||
                reader.Remaining > AchievementRelayFrame.MaxBodyBytes)
                return;
            OnAchievementRelayReceived?.Invoke(senderID, reader.ReadRawBytes(reader.Remaining));
        }
    }
}
