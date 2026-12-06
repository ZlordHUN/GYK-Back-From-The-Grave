using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private static CSteamID FindFirstRemoteLobbyMember()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (lobby == null || transport == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID == CSteamID.Nil)
            {
                return CSteamID.Nil;
            }

            CSteamID local = SteamUser.GetSteamID();
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby.CurrentLobbyID);
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i);
                // Silent loss can precede Steam's visible membership update. Never
                // immediately reselect the released primary from that stale roster.
                if (member != CSteamID.Nil && member != local &&
                    !transport.IsPeerReleased(member) && lobby.IsPeerCompatibilityValidated(member))
                    return member;
            }
            return CSteamID.Nil;
        }
    }
}
