namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Decides whether the native <c>GameLogics</c> timer table advances on this
    /// peer. A member of an online session with sync enabled is held back, so
    /// the host's timers fire once for the campaign. The host, offline play and
    /// any state without an active synced session run the native update.
    /// </summary>
    internal static class GameLogicsFiringPolicy
    {
        internal static bool ShouldRunTimers(bool online, bool syncEnabled, bool host)
        {
            if (!online || !syncEnabled)
                return true;
            return host;
        }
    }
}
