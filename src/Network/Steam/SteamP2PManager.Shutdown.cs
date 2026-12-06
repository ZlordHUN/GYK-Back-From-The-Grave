namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Unregisters the Steam callbacks this manager registered, at plugin
        /// shutdown. Nothing is sent and no session is closed: Steam ends them
        /// when the process exits. Safe to call more than once.
        /// </summary>
        internal void ReleaseSteamCallbacks()
        {
            p2pSessionRequestCallback?.Dispose();
            p2pSessionRequestCallback = null;
            p2pSessionConnectFailCallback?.Dispose();
            p2pSessionConnectFailCallback = null;
        }

        /// <summary>
        /// Releases the callbacks of the manager if one was created; a manager is
        /// never created just to be shut down.
        /// </summary>
        internal static void ReleaseSteamCallbacksIfCreated() => _instance?.ReleaseSteamCallbacks();
    }
}
