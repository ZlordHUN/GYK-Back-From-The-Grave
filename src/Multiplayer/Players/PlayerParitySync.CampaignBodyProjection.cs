using System;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class PlayerParitySync
    {
        /// <summary>
        /// Applies the authenticated host's canonical campaign body-capacity
        /// projection to this client's exact currently admitted local character.
        /// This is deliberately separate from host mutation authority.
        /// <paramref name="hostSteamId"/> is the snapshot's origin, already bound
        /// to the authenticated transport sender. In a typed session the install is
        /// bound to the accepted session, the enrollment's live head, that host and
        /// the exact local target before any callback-capable read or native write;
        /// a session with no typed campaign keeps the original route.
        /// </summary>
        internal bool TryApplyHostCampaignBodyCapacityProjection(
            WorldGameObject expectedPlayer,
            ulong hostSteamId,
            float campaignBodyCapacity,
            out string error)
        {
            error = string.Empty;
            if (hostSteamId == 0UL ||
                expectedPlayer == null ||
                !ReferenceEquals(expectedPlayer, MainGame.me?.player) ||
                !TryCaptureCurrentMixedCustody(
                    out LivePersonalMutationAuthority authority,
                    out MixedCharacterLiveCustody custody) ||
                !ReferenceEquals(authority.Player, expectedPlayer) ||
                MixedStatOperationBindings.TryCapture(
                    MixedStatOperationKind.CampaignBodyProjection, 0UL,
                    authority.Handle?.SteamId ?? 0UL, authority.Parameters,
                    authority.IsStillCurrentPassive, hostSteamId, null, null,
                    out MixedStatOperationBinding binding, out error) ==
                    MixedStatBindingStatus.Refused ||
                !PersonalBuffState.TryInstallCampaignBodyCapacityProjection(
                    authority, custody, campaignBodyCapacity,
                    authority.IsStillCurrentPassive, binding,
                    out _, out _, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "owner custody changed";
                return false;
            }

            return true;
        }
    }
}
