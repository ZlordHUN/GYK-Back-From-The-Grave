namespace GraveyardKeeperCoop.Network
{
    public partial class SteamLobbyManager
    {
        /// <summary>
        /// Unregisters the Steam callbacks this manager registered, at plugin
        /// shutdown. The lobby is not left here: Steam ends the membership when
        /// the process exits. Safe to call more than once.
        /// </summary>
        internal void ReleaseSteamCallbacks()
        {
            lobbyCreatedCallback?.Dispose();
            lobbyCreatedCallback = null;
            lobbyEnterCallback?.Dispose();
            lobbyEnterCallback = null;
            joinRequestCallback?.Dispose();
            joinRequestCallback = null;
            lobbyChatUpdateCallback?.Dispose();
            lobbyChatUpdateCallback = null;
            lobbyDataUpdateCallback?.Dispose();
            lobbyDataUpdateCallback = null;
        }

        /// <summary>
        /// Releases the callbacks of the manager if one was created; a manager is
        /// never created just to be shut down.
        /// </summary>
        internal static void ReleaseSteamCallbacksIfCreated() => _instance?.ReleaseSteamCallbacks();
    }
}
