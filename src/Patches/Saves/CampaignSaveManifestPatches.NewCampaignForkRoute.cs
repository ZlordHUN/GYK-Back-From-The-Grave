using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The product's side of "Save as new campaign": the save entry itself only knows the route
    /// interface, so a build or a test without this file has no route and no such option.
    /// </summary>
    public static partial class CampaignSaveManifestPatches
    {
        static partial void ResolveProductNewCampaignForkRoute(ref IManagedSlotNewCampaignFork route)
        {
            route = HostNewCampaignForkRoute.Shared;
        }
    }
}
