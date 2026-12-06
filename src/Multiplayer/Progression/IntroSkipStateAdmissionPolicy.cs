namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who may send each intro-skip phase, as a pure table. A hold is a host
    /// decision taken only from the player that names itself as the owner; a
    /// grant or a release is the host's announcement and is taken only from the
    /// lobby owner; progress is the owner's own report and is taken only while
    /// that exact attempt is the active one.
    /// </summary>
    internal static class IntroSkipStateAdmissionPolicy
    {
        internal static bool AdmitsRequestOrCancel(
            bool localIsHost, ulong senderSteamId, ulong ownerSteamId) =>
            localIsHost && senderSteamId != 0UL && senderSteamId == ownerSteamId;

        internal static bool AdmitsGrantOrRelease(bool senderIsHost) =>
            senderIsHost;

        internal static bool AdmitsProgress(
            ulong senderSteamId,
            ulong ownerSteamId,
            ulong activeOwnerSteamId,
            uint attemptId,
            uint activeAttemptId) =>
            senderSteamId != 0UL &&
            senderSteamId == ownerSteamId &&
            activeOwnerSteamId == ownerSteamId &&
            attemptId != 0U &&
            attemptId == activeAttemptId;
    }
}
