using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CampaignSaveManifestPatches
    {
        internal static bool IsOnlineBoundary()
        {
            return SteamLobbyManager.Instance?.IsInLobby == true ||
                   OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
        }

        internal static bool CanUseSave(GameSave save)
        {
            return !IsOnlineBoundary() || (CampaignSaveFieldBoundary.EnsureCoverage(save) &&
                CampaignMapStateBoundary.TryValidate(save.map, out _) &&
                CampaignNestedStateBoundary.TryValidate(save, out _) &&
                NativeFullSaveGraphBoundary.TryValidate(save, out _));
        }
    }
}
