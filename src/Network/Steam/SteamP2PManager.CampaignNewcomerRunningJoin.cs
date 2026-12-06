using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Transport facts for the never-enrolled route of a running join: the
    /// host's hold on a newcomer's checkpoint request while its keeper is
    /// enrolled, and the client's exact running-join attempt that may accept
    /// the host's newcomer prepare.
    /// </summary>
    public partial class SteamP2PManager
    {
        partial void GetRunningJoinNewcomerSourceHold(
            AcceptedCheckpointTransferRequest request, ref bool held, ref bool refused)
        {
            held = CampaignNewcomerRunningJoinEnrollment.IsHoldingSourceFor(request);
            refused = CampaignNewcomerRunningJoinEnrollment.IsRefused(request);
        }

        /// <summary>
        /// Host: once a newcomer's continuation is committed, its exact
        /// accepted running join gets a fresh window for the transfer and
        /// load that follow, as any join has from acceptance.
        /// </summary>
        internal bool TryRefreshAcceptedRunningGameJoin(CSteamID peer,
            WorldEntryLoadAttempt attempt)
        {
            if (peer == CSteamID.Nil || attempt == null ||
                worldEntrySession?.Role != ActorOperationSessionRole.Host ||
                !acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin accepted) ||
                !ReferenceEquals(accepted.Attempt, attempt) ||
                !IsAcceptedRunningGameJoinCurrent(accepted) ||
                !acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, accepted))
                return false;
            accepted.ExpiresAt = Time.realtimeSinceStartup + RunningJoinAttemptTimeoutSeconds;
            return true;
        }

        /// <summary>
        /// Client, callback-free: <paramref name="attempt"/> is exactly this
        /// client's adopted running-join attempt in its current session.
        /// </summary>
        internal bool IsActiveClientRunningGameJoinAttempt(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            return attempt != null && session?.Role == ActorOperationSessionRole.Client &&
                ReferenceEquals(this, Instance) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(currentRunningGameJoinAttempt, attempt) &&
                !attempt.IsNewGame && attempt.MatchesSession(session) &&
                attempt.Contains(session.LocalActorSteamId) &&
                attempt.Contains(session.HostSteamId);
        }
    }
}
