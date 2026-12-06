using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Kept apart from JoinerProfileManager.ActiveCampaignEnrollment.cs so the
    // source-linked harnesses that compile that file need none of the members
    // used here.
    public partial class JoinerProfileManager
    {
        static partial void DescribeReceivedSourceLifetimeEnd(
            TypedCheckpointCustody head, ref string detail)
        {
            detail = head?.DescribeReceivedSourceLifetime(
                SaveTransferManager.DescribeReceivedEntrySourceLifetime);
        }
    }
}
