using System;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The scene-facing lane, opcode 139 (protocol 66, unreleased). A cutscene's runner broadcasts one
    /// <see cref="SceneFacingFrame"/> body when the scene turns the runner's own player. The frame names the scene,
    /// the session epoch, the runner and the turn; the receiver decides what to do with it (see the native glue in
    /// CutsceneSyncPatches.SceneFacing.cs). This partial moves bytes and nothing else.
    /// </summary>
    public partial class SteamP2PManager
    {
        public event Action<CSteamID, byte[]> OnSceneFacingReceived;

        // Body: one SceneFacingFrame, at most SceneFacingFrame.MaxBodyBytes. Reliable, to every member.
        public bool SendSceneFacing(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > SceneFacingFrame.MaxBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.SceneFacing, body.Length + 8))
            {
                writer.WriteBytes(body, 0, body.Length); // raw: the receiver reads the rest of the message as the frame
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleSceneFacingMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.SceneFacing || reader.Remaining <= 0 ||
                reader.Remaining > SceneFacingFrame.MaxBodyBytes)
                return;
            OnSceneFacingReceived?.Invoke(senderID, reader.ReadRawBytes(reader.Remaining));
        }
    }
}
