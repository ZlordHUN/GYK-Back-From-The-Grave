using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The one definition of "this keeper is still joining and may be neither
    /// targeted nor hurt". A joining player is held on a loading overlay until its
    /// starting data is applied (see <c>GameLoadSync.BeginStateBaselineHold</c>);
    /// the protection lasts exactly as long as that hold and uses no new message.
    ///
    /// Damage is applied by the victim's own game, so the joiner protects itself
    /// from its own hold state. Targeting is chosen by the host, so the host keeps
    /// a joining peer out of its candidates from its per-peer join state, the
    /// enrolled request that the baseline coordinator already tracks. A target
    /// message that still names the held keeper is dropped by the joiner's gate.
    /// </summary>
    internal static class JoinHoldProtection
    {
        /// <summary>
        /// This game's own keeper while its hold for the starting data is showing.
        /// False for every other keeper, for a host and once the hold has ended
        /// for any reason: release, failed load, reset or a new load attempt.
        /// </summary>
        internal static bool IsLocalKeeperHeld(WorldGameObject keeper) =>
            keeper != null && keeper.is_player &&
            GameLoadSync.Instance?.IsHoldingForStateBaselines == true &&
            ReferenceEquals(keeper, MainGame.me?.player);

        /// <summary>
        /// Host: whether this remote peer's keeper is still joining. Always false
        /// on a client, which has no per-peer join state to ask.
        /// </summary>
        internal static bool IsRemoteKeeperHeld(ulong peer) =>
            peer != 0UL && OnlineCoopManager.Instance?.IsPeerJoinHeld(peer) == true;
    }
}
