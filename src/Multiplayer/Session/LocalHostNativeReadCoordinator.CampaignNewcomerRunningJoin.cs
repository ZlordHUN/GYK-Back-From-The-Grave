using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// The typed source of a running join asks the newcomer route first: a
        /// joiner with a keeper is served the current head, a newcomer only
        /// exactly its committed enrollment continuation.
        /// </summary>
        static partial void DecideRunningJoinSource(
            SteamP2PManager.AcceptedCheckpointTransferRequest request,
            ref RunningJoinSourceDecision decision,
            ref CampaignRevisionReference expectedContinuation)
        {
            switch (CampaignNewcomerRunningJoinEnrollment.Consult(request,
                out CampaignRevisionReference committed))
            {
                case CampaignNewcomerRunningJoinDecisions.Decision.NotNewcomer:
                    decision = RunningJoinSourceDecision.ServeCurrentHead;
                    expectedContinuation = null;
                    break;
                case CampaignNewcomerRunningJoinDecisions.Decision.Ready
                    when committed != null:
                    decision = RunningJoinSourceDecision.ServeExactContinuation;
                    expectedContinuation = committed;
                    break;
                default:
                    decision = RunningJoinSourceDecision.NoSourceYet;
                    expectedContinuation = null;
                    break;
            }
        }
    }
}
