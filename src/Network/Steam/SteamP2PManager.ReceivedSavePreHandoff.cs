using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Exact application-session retirement of an existing-save client's
        // pre-handoff owner; one already inside its cleanup finishes there.
        partial void RetireReceivedSavePreHandoffForSession(
            ActorOperationSessionBinding session)
        {
            ReceivedSavePreHandoffOwner.RetireForSession(this, session);
        }
    }
}
