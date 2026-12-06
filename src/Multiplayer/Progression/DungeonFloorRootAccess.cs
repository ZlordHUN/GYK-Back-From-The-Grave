namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Access to the native floor root is valid only after the game has started.
    /// MainGame.get_dungeon_root caches even its first null lookup for the
    /// lifetime of MainGame, so menu and transition ticks must leave it alone.
    /// </summary>
    internal static class DungeonFloorRootAccess
    {
        internal static bool TryGetCurrentRoot(out MainGame game, out TextureDrawer floor)
        {
            game = MainGame.me;
            return TryGetCurrentRoot(game, out floor);
        }

        internal static bool TryGetCurrentRoot(MainGame expectedGame, out TextureDrawer floor)
        {
            floor = null;
            if (!MainGame.game_started || expectedGame == null ||
                !ReferenceEquals(MainGame.me, expectedGame)) return false;
            TextureDrawer candidate = expectedGame.dungeon_root;
            if (!MainGame.game_started || !ReferenceEquals(MainGame.me, expectedGame) || candidate == null)
                return false;
            floor = candidate;
            return true;
        }
    }
}
