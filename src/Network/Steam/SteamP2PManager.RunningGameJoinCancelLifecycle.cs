using System;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        partial void RetirePendingRunningGameJoinCancels()
        {
            pendingRunningGameJoinCancels.Clear();
        }
    }
}
