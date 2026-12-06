namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What the lobby tells a player whose Ready -> Join Game request the host
    /// did not accept, by the host's response status.
    /// </summary>
    internal static class RunningGameJoinRefusal
    {
        internal const string ReadyNotSeenMessage =
            "The host has not seen your Ready state yet. Click Join Game to resend Ready and retry.";
        // A lobby starts its game once, so a refused player can only join a
        // new lobby the host opens after ending this session.
        internal const string CampaignUnavailableMessage =
            "This session can't take players mid-game: the host's world is not one it can " +
            "send. Ask the host to save, end the session and host again, then join the new " +
            "lobby before the game starts.";
        internal const string NotAcceptedMessage =
            "The host could not accept this join request. Please retry from the lobby.";

        internal static string Message(RunningGameJoinResponseStatus status)
        {
            switch (status)
            {
                case RunningGameJoinResponseStatus.HostLoading:
                    return RunningWorldJoinAdmission.HostLoadingMessage;
                case RunningGameJoinResponseStatus.NotReady:
                    return ReadyNotSeenMessage;
                case RunningGameJoinResponseStatus.CampaignUnavailable:
                    return CampaignUnavailableMessage;
                default:
                    return NotAcceptedMessage;
            }
        }
    }
}
