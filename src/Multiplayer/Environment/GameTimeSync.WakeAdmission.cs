using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameTimeSync
    {
        private const byte SleepMessageWakeAll = 2;

        /// <summary>
        /// Admits the outer WakeAll frame from the already accepted client session
        /// before reading its cycle. This lookup is callback-free; the clock lane
        /// then captures native roots before it performs live Steam identity queries.
        /// </summary>
        private void HandleWakeAllMessageAdmission(CSteamID senderID, ref MsgReader reader)
        {
            if (!SleepSyncAdmissionPolicy.AdmitsWakeAll(
                    IsHost, IsAcceptedHostSession(senderID), reader.Remaining))
                return;

            uint cycle = reader.ReadUInt32();
            TryHandleClockedWake(senderID, cycle, ref reader);
        }

        private bool IsAcceptedHostSession(CSteamID senderID)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (senderID == CSteamID.Nil || lobby == null || !lobby.IsInLobby)
                return false;

            ulong lobbyId = lobby.CurrentLobbyID.m_SteamID;
            return lobbyId != 0UL &&
                ActorOperationSession.TryGetLobbyBinding(lobbyId,
                    out ActorOperationSessionBinding binding) &&
                binding.Role == ActorOperationSessionRole.Client &&
                binding.HostSteamId == senderID.m_SteamID;
        }
    }
}
