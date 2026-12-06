using System;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private const float DropWithheldFeedbackSeconds = 4f;
        private float dropWithheldFeedbackAt = -DropWithheldFeedbackSeconds;

        // A drop the local player's own action made was kept off the network
        // because no producing operation could be attributed to it. The player
        // is told with the game's own floating bubble over the character plus
        // one short chat line, as for any other refused interaction. A run of
        // drops (a mob's loot) shares one notice within a few seconds. The
        // notice never decides anything and never throws.
        private void ReportDropWithheldToPlayer()
        {
            float now = Time.realtimeSinceStartup;
            if (now - dropWithheldFeedbackAt < DropWithheldFeedbackSeconds)
                return;
            dropWithheldFeedbackAt = now;

            try
            {
                WorldGameObject player = MainGame.me?.player;
                if (player != null)
                    EffectBubblesManager.ShowImmediately(
                        player.bubble_pos,
                        "Can't share that now",
                        EffectBubblesManager.BubbleColor.Red,
                        true,
                        -1f,
                        false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} The withheld-drop bubble could not be shown: {ex.Message}");
            }

            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] That item could not be shared with the other players yet. " +
                    "Try picking it up again in a moment.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} The withheld-drop chat line could not be shown: {ex.Message}");
            }
        }
    }
}
