using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        // A new-game startup is admissible only for the entrant whose route
        // handed this exact attempt's announced H2 to native entry.
        partial void ResolveNativeBootstrapEntrantH2(WorldEntryLoadAttempt attempt,
            ref CampaignRevisionReference reference)
        {
            reference = NativeBootstrapEntrantRoute.TryGetNativeStartupH2(attempt,
                out CampaignRevisionReference h2) ? h2 : null;
        }
    }
}
