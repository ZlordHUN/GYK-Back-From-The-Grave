using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class NpcInteractionSyncPatches
    {
        // Some NPC interactions are only a line of speech: the talking skull's
        // "Go and talk to the donkey" never takes the player's control and never
        // opens a dialogue, so neither GS.SetPlayerEnable(true) nor a dialogue
        // end ever requests completion. The interaction then held the shared
        // presentation lane for the full animation window (120 s), and nobody
        // could talk to any NPC (the Donkey included) meanwhile.
        //
        // Such an interaction is over once the NPC's and the player's lines have
        // closed, the player kept control and no game window is open. It then
        // ends through the ordinary completion path (actor settle, final pose,
        // dialogue end, completion to the other players).
        //
        // The Donkey is included: its "Not now." while it is on its way is only a
        // line, and it held both players' NPC talk for 120 s. Its intro takes the
        // player's control at once, so this never ends the intro early, and a
        // Donkey still walking its route finishes on its own (the completion path
        // releases actors still moving once the player has control).
        private const float SpeechOnlyMinimumSeconds = 1f;
        private const float SpeechOnlyIdleSeconds = 1.5f;

        private static WorldGameObject localNpcInteractionNpc;
        private static float localSpeechOnlyIdleSince;

        private static void RememberLocalNpcInteractionNpc(WorldGameObject npc)
        {
            localNpcInteractionNpc = npc;
            localSpeechOnlyIdleSince = 0f;
        }

        private static void ForgetLocalNpcInteractionNpc()
        {
            localNpcInteractionNpc = null;
            localSpeechOnlyIdleSince = 0f;
        }

        private static void TickSpeechOnlyLocalInteraction()
        {
            if (!isLocalNpcInteractionActive || localCompletionRequestedAt > 0f)
            {
                localSpeechOnlyIdleSince = 0f;
                return;
            }

            float now = Time.realtimeSinceStartup;
            WorldGameObject npc = localNpcInteractionNpc;
            WorldGameObject player = MainGame.me?.player;
            if (npc == null || player == null ||
                now - localNpcInteractionStartedAt < SpeechOnlyMinimumSeconds ||
                MainGame.me.player_char?.control_enabled != true ||
                !BaseGUI.all_guis_closed ||
                HasOpenSpeechBubble(npc) || HasOpenSpeechBubble(player))
            {
                localSpeechOnlyIdleSince = 0f;
                return;
            }

            if (localSpeechOnlyIdleSince <= 0f)
            {
                localSpeechOnlyIdleSince = now;
                return;
            }
            if (now - localSpeechOnlyIdleSince < SpeechOnlyIdleSeconds)
                return;

            localSpeechOnlyIdleSince = 0f;
            RequestLocalInteractionCompletion(
                "its lines closed while the player kept control");
        }

        private static bool HasOpenSpeechBubble(WorldGameObject speaker)
        {
            if (speaker == null) return false;
            return SpeechBubbleGUI.all.TryGetValue(speaker.unique_id,
                       out SpeechBubbleGUI bubble) &&
                   bubble != null;
        }
    }
}
