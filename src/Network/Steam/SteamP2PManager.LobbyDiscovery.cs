namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Retire the presence-to-lobby lookup when the user cancels, so a late
        /// reply to it, even from the same host, can no longer start a join.
        /// Do not instantiate networking just because a browser is being hidden.
        /// </summary>
        public static void CancelPendingLobbyLookup()
        {
            if (_instance != null)
                _instance.lobbyLookup.Cancel();
        }
    }
}
