using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync
    {
        // The game's TutorialGUI.Open sets "tut_shown_<id>" on the player who
        // sees the window, so a set mark read before the open means it was shown
        // before. The mark is shared campaign state and a reloaded save can
        // carry it from a run the players never kept, so a tutorial that opens
        // inside a scene this player started and shares is always shown to
        // everyone; only a re-trigger outside such a scene (talking to Gerry
        // again) stays with this player.
        partial void ClassifyTutorialReplay(string tutorialId, ref bool replay)
        {
            try
            {
                WorldGameObject player = MainGame.me?.player;
                replay = player != null &&
                    player.GetParam("tut_shown_" + tutorialId, 0f) > 0f &&
                    !Patches.CutsceneSyncPatches.IsRunningOwnSharedCutscene();
            }
            catch (Exception)
            {
                replay = false;
            }
        }
    }
}
