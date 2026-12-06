using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        // Product only; the harnesses leave the partial unimplemented.
        //
        // A new game's host marks itself as in the world from inside the opening
        // intro's native callback (GameLoadSync.FreshHostPresentation.cs). The
        // party loading hold can move that callback, and the staged mark is then
        // dropped without a trace: the host played the whole session while its
        // own presentation membership still said "not entered", so every running
        // join was refused as "host still loading" (live 12-06).
        // When the opening intro has ended, the world is running and nothing is
        // still staged, give the host the same mark a normal load gets.
        /// <summary>Product only: a new game's own in-the-world mark is still staged.</summary>
        internal bool IsHostWorldEntryStaged => freshHostWorldEntryPromotionStage != null;

        partial void PromoteMissedHostWorldEntry(string source)
        {
            if (isWaitingForSync || isInIntroPhase || !MainGame.game_started ||
                freshHostWorldEntryPromotionStage != null)
                return;
            SteamP2PManager.Instance?.TryPromoteMissedHostWorldEntry(source);
        }
    }
}
