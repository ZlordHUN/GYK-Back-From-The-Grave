namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Dependency-free rule for the local identification name tag. Only a host
    /// that is currently alone in its lobby shows its own tag; a normal session
    /// keeps the established remote-tag-only view, and an unassigned or
    /// pre-spawn character never shows one.
    /// </summary>
    internal static class PlayerIdentificationPresencePolicy
    {
        public static bool ShouldShowSelfTag(
            bool inLobby,
            bool isHost,
            int admittedRosterCount,
            bool gameStarted,
            bool hasLocalColor)
        {
            return inLobby && isHost && admittedRosterCount <= 1 &&
                gameStarted && hasLocalColor;
        }
    }
}
