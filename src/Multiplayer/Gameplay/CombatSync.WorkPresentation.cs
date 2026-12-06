using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private static bool otherPlayersWorkFailed;

        /// <summary>
        /// Product only (the harnesses that compile CombatSync.SharedWork.cs
        /// leave this body out). When another player's work lowers an object's
        /// HP here, the object plays the game's own work reaction, as for this
        /// player's hits: a tree shakes. The remote player saw a tree stand
        /// still while the host chopped it (live 12-06). An object this game
        /// keeps switched off is left off: the game's reaction would switch it on.
        /// </summary>
        partial void ShowOtherPlayersWork(WorldGameObject wgo, float hpBefore, float hpAfter)
        {
            if (otherPlayersWorkFailed || wgo == null || hpAfter >= hpBefore - 0.001f)
                return;
            try
            {
                if (wgo.is_removed || !wgo.gameObject.activeInHierarchy)
                    return;
                wgo.OnWorkAction();
                wgo.DoAnimAction();
            }
            catch (Exception ex)
            {
                otherPlayersWorkFailed = true;
                CoopMod.Logger.LogWarning(
                    "[CombatSync] Stopped showing other players' hits on objects after an error: " + ex.Message);
            }
        }
    }
}
