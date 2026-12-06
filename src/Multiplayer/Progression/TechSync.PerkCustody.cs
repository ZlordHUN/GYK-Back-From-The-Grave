using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync
    {
        /// <summary>
        /// The host's snapshot installed a new perk list. The local character's
        /// stat custody is pinned to the old list; hand it the new one, as a
        /// local perk unlock does. Otherwise every later stats capture and
        /// apply on this player fails for the rest of the session.
        /// </summary>
        partial void RebindCharacterCustodyAfterPerkReplacement()
        {
            if (IsHost) return;
            if (LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority, out _) !=
                    LivePersonalMutationResolution.Authorized || authority == null)
                return;
            if (!MixedCharacterLiveCustody.TryRebindCampaignPerkMembership(
                    authority, out _, out string error))
                WarnSnapshot("The character stats could not take the host's new perk list: " + error);
        }
    }
}
