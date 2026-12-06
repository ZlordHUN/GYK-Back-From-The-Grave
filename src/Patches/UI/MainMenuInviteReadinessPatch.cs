using GraveyardKeeperCoop.Network;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Records that the game's main menu has opened, so an invite held while the game was loading
    /// can be shown even when the player has since moved on to a screen that hides the main menu
    /// (the join screen or the lobby). See <see cref="SteamLobbyManager.IsInviteUiReady"/>.
    /// </summary>
    [HarmonyPatch(typeof(MainMenuGUI), nameof(MainMenuGUI.Open))]
    internal static class MainMenuInviteReadinessPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            SteamLobbyManager.NoteMainMenuShown();
        }
    }
}
