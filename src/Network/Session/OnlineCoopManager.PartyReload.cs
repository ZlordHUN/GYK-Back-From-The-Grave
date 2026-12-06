namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        /// <summary>
        /// Closes what a player may have open in the world before a reload for
        /// the whole party takes it to the loading screen: the game GUI, as a
        /// disconnect does, and the pause menu, as the game's own exit does.
        /// </summary>
        internal static void CloseOpenGameGuiForPartyReload()
        {
            CloseOpenGameGuiForDisconnect();
            try
            {
                InGameMenuGUI menu = GUIElements.me?.ingame_menu;
                if (menu != null && menu.is_shown)
                {
                    menu.OnClosePressed();
                    CoopMod.Logger.LogInfo("[PartyReload] Closed the pause menu");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning("[PartyReload] Could not close the pause menu: " + ex.Message);
            }
        }
    }
}
