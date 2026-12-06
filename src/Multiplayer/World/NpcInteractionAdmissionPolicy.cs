namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who may drive a mirrored NPC interaction, as a pure table. The sender
    /// must be a remote player; it must name an owner; and that owner must be
    /// the sender itself, except that the current host may relay an
    /// interaction on the owner's behalf. A frame that names nobody, or names
    /// someone other than its sender without a host relay, is refused before
    /// the interaction starts. A completion names no owner and is judged apart:
    /// it is taken only from an online remote player, whatever it names.
    /// </summary>
    internal static class NpcInteractionAdmissionPolicy
    {
        internal static bool Admits(
            bool onlineCoopEnabled,
            bool senderIsRemotePlayer,
            ulong senderSteamId,
            ulong interactionOwnerSteamId,
            bool senderIsCurrentHost) =>
            onlineCoopEnabled &&
            senderIsRemotePlayer &&
            senderSteamId != 0UL &&
            interactionOwnerSteamId != 0UL &&
            (interactionOwnerSteamId == senderSteamId || senderIsCurrentHost);

        /// <summary>
        /// Whether a completion frame may even be matched against the
        /// observation held for its sender: the session is online, the sender is
        /// a remote player (never this machine, never a stranger) and has a
        /// nonzero id. A frame that fails this changes nothing, so a nil or
        /// unknown sender can never retire another player's retained target.
        /// </summary>
        internal static bool AdmitsCompletion(
            bool onlineCoopEnabled,
            bool senderIsRemotePlayer,
            ulong senderSteamId) =>
            onlineCoopEnabled &&
            senderIsRemotePlayer &&
            senderSteamId != 0UL;
    }
}
