namespace GraveyardKeeperCoop.UI
{
    // The title scene behind the lobby screen. The game's loading screen hides
    // it when it fades in (LoadingGUI.Show); a client load that fails back to
    // the lobby must show it again, or the lobby sits on black.
    public partial class LobbyGUI
    {
        partial void RestoreTitleBackdropAfterFailedLoad()
        {
            try
            {
                if (MainGame.game_started || TitleScreen.me == null ||
                    TitleScreen.me.gameObject.activeSelf) return;
                TitleScreen.Show();
                CoopMod.Logger.LogInfo("[LobbyGUI] Title backdrop shown again after the failed load");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning("[LobbyGUI] Could not show the title backdrop: " + ex.Message);
            }
        }
    }
}
