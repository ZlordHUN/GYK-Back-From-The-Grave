using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The product's released-world source of a running join: a session that
    /// started a new game serves its running joiners the released world's
    /// campaign. Its saves continue that campaign (the released slot is linked
    /// to it), so the head is the last save, or the one the game began with
    /// before the first save (or a newcomer's enrollment of it); the joiner gets
    /// that and then the live world as the usual starting data. Its character is
    /// the one that head holds.
    /// </summary>
    internal static partial class LocalHostNativeReadCoordinator
    {
        private static WorldEntryLoadAttempt lastReleasedWorldRunningJoinNoted;

        static partial void TryCaptureReleasedWorldRunningJoinSource(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            ulong generationId, Guid campaignId,
            ref IReleasedWorldRunningJoinSource source)
        {
            source = NativeCampaignBootstrapCoordinator.TryCaptureReleasedWorldRunningJoinSource(
                    transport, session, generationId, campaignId,
                    out IReleasedWorldRunningJoinSource captured)
                ? captured : null;
        }

        static partial void NoteReleasedWorldRunningJoinServed(
            SteamP2PManager.AcceptedCheckpointTransferRequest request, bool newcomer)
        {
            WorldEntryLoadAttempt attempt = request?.Attempt;
            if (attempt == null ||
                ReferenceEquals(lastReleasedWorldRunningJoinNoted, attempt))
                return;
            lastReleasedWorldRunningJoinNoted = attempt;
            try
            {
                CoopMod.Logger.LogInfo("[RunningJoin] Serving player " +
                    request.Peer.m_SteamID + " this new game's campaign at its last save (" +
                    (newcomer ? "with a new keeper" : "their character as last saved") +
                    "); the live world follows as the usual starting data");
                if (newcomer) return;
                string name = null;
                try { name = SteamFriends.GetFriendPersonaName(request.Peer); }
                catch (Exception) { name = null; }
                if (string.IsNullOrEmpty(name)) name = "Player " + request.Peer.m_SteamID;
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + name +
                    " is rejoining with their character from the last save. Items and " +
                    "skills gained since that save are not restored.");
            }
            catch (Exception)
            {
                // The notice never decides the join.
            }
        }
    }
}
