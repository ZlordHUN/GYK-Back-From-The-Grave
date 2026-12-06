namespace GraveyardKeeperCoop.LocalCoop
{
    /// <summary>
    /// The entry points that would combine local split-screen co-op with online
    /// players. Each one asks <see cref="LocalCoopOnlineMixPolicy.Allows"/> before
    /// it acts.
    /// </summary>
    internal enum LocalCoopOnlineEntry : byte
    {
        /// <summary>Gamepad add of a local Player 2 in the lobby list.</summary>
        AddLocalPlayer2 = 0,

        /// <summary>Turning local co-op on, in settings or at game load.</summary>
        EnableLocalCoop = 1,

        /// <summary>Creating an online Steam lobby.</summary>
        CreateOnlineLobby = 2,

        /// <summary>Joining an online Steam lobby, by browser, id or invite.</summary>
        JoinOnlineLobby = 3,

        /// <summary>Accepting a Steam invite.</summary>
        AcceptOnlineInvite = 4
    }

    /// <summary>
    /// The facts the policy reads. Local: the local co-op setting, a local Player 2
    /// and local co-op active in game. Online: an online lobby or session present,
    /// and online members present.
    /// </summary>
    internal readonly struct LocalCoopOnlineMixState
    {
        public LocalCoopOnlineMixState(
            bool localCoopSetting,
            bool player2Present,
            bool localCoopActive,
            bool onlineLobbyOrSession,
            bool onlineMembersPresent)
        {
            LocalCoopSetting = localCoopSetting;
            Player2Present = player2Present;
            LocalCoopActive = localCoopActive;
            OnlineLobbyOrSession = onlineLobbyOrSession;
            OnlineMembersPresent = onlineMembersPresent;
        }

        public bool LocalCoopSetting { get; }
        public bool Player2Present { get; }
        public bool LocalCoopActive { get; }
        public bool OnlineLobbyOrSession { get; }
        public bool OnlineMembersPresent { get; }

        public bool LocalSideActive => LocalCoopSetting || Player2Present || LocalCoopActive;

        public bool OnlineSideActive => OnlineLobbyOrSession || OnlineMembersPresent;
    }

    /// <summary>
    /// Owner decision 71: local split-screen co-op combined with online players is
    /// refused with one clear message until it is designed and tested. Purely local
    /// play and purely online play are both allowed. Pure: no engine or Steam type,
    /// so every entry point, and the tests, decide the same way.
    /// </summary>
    internal static class LocalCoopOnlineMixPolicy
    {
        /// <summary>The one line shown to the player for every refused entry.</summary>
        public const string RefusalMessage = "Local split-screen co-op can't be combined with online players yet.";

        /// <summary>
        /// Adding or turning on a local co-op player is refused while an online
        /// lobby, session or member exists. Creating, joining or accepting an online
        /// lobby is refused while local co-op is on, a Player 2 exists or local co-op
        /// is active. Any other entry value is refused.
        /// </summary>
        public static bool Allows(LocalCoopOnlineMixState state, LocalCoopOnlineEntry entry)
        {
            switch (entry)
            {
                case LocalCoopOnlineEntry.AddLocalPlayer2:
                case LocalCoopOnlineEntry.EnableLocalCoop:
                    return !state.OnlineSideActive;
                case LocalCoopOnlineEntry.CreateOnlineLobby:
                case LocalCoopOnlineEntry.JoinOnlineLobby:
                case LocalCoopOnlineEntry.AcceptOnlineInvite:
                    return !state.LocalSideActive;
                default:
                    return false;
            }
        }
    }
}
