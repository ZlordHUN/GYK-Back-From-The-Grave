using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The host's check, before it accepts a running join, that the slot it
    /// would hand the joiner can be served in this session at all.
    /// </summary>
    public partial class SteamP2PManager
    {
        partial void CheckRunningJoinCampaignSlot(ActorOperationSessionBinding session,
            ulong generationId, string slot, ref bool servable)
        {
            servable = LocalHostNativeReadCoordinator.CanServeRunningJoinFromSlot(
                session, this, generationId, slot);
        }
    }
}
