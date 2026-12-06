using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The scene-teleport lane, opcode 136 (protocol 66, decisions 87-88). A cutscene's runner broadcasts one
    /// <see cref="SceneTeleportFrame"/> body when a story cutscene teleports the runner's own player. The frame names
    /// the scene, the session epoch, the runner, the origin and the destination; the receiver decides what to do with
    /// it (see the native glue in CutsceneSyncPatches.SceneTeleport.cs). This partial moves bytes and nothing else.
    /// </summary>
    public partial class SteamP2PManager
    {
        public event Action<CSteamID, byte[]> OnSceneTeleportReceived;

        // Body: one SceneTeleportFrame, at most SceneTeleportFrame.MaxBodyBytes. Reliable, to every member.
        public bool SendSceneTeleport(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > SceneTeleportFrame.MaxBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.SceneTeleport, body.Length + 8))
            {
                writer.WriteBytes(body, 0, body.Length); // raw: the receiver reads the rest of the message as the frame
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// The epoch of the bound session, for the scene-teleport lane. It reads the same actor operation session
        /// binding as the kill lane's accessor, which stays as it is. False when no bound session exists.
        /// </summary>
        public bool TryGetSessionEpoch(out ulong epoch)
        {
            epoch = 0UL;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID == CSteamID.Nil)
                return false;

            if (!ActorOperationSession.TryGetCurrent(
                    lobby.CurrentLobbyID.m_SteamID,
                    SteamUser.GetSteamID().m_SteamID,
                    lobby.GetLobbyOwner().m_SteamID,
                    out ActorOperationSessionBinding binding,
                    out ActorOperationSessionFailure _) ||
                binding == null || binding.Epoch == 0UL)
            {
                return false;
            }

            epoch = binding.Epoch;
            return true;
        }

        private void HandleSceneTeleportMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.SceneTeleport || reader.Remaining <= 0 ||
                reader.Remaining > SceneTeleportFrame.MaxBodyBytes)
                return;
            OnSceneTeleportReceived?.Invoke(senderID, reader.ReadRawBytes(reader.Remaining));
        }
    }
}
