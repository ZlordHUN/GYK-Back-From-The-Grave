namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who is a party to a trade, as a pure table. A trade has exactly two
    /// parties, its inviter and its invitee; only one of them may offer, ready,
    /// cancel or acknowledge it, and only the invitee may answer the
    /// invitation before the trade begins. A third member is never a party,
    /// whatever it sends.
    /// </summary>
    internal static class PlayerTradePartyPolicy
    {
        internal static bool MayInvite(ulong inviterSteamId, ulong inviteeSteamId) =>
            inviterSteamId != 0UL &&
            inviteeSteamId != 0UL &&
            inviterSteamId != inviteeSteamId;

        internal static bool IsParty(
            ulong senderSteamId, ulong inviterSteamId, ulong inviteeSteamId) =>
            senderSteamId != 0UL &&
            (senderSteamId == inviterSteamId ||
             senderSteamId == inviteeSteamId);

        internal static bool MayAnswer(
            ulong senderSteamId, ulong inviteeSteamId, bool begun) =>
            senderSteamId != 0UL &&
            senderSteamId == inviteeSteamId &&
            !begun;
    }
}
