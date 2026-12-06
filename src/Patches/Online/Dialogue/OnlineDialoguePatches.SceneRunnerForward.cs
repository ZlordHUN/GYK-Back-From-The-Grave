using GraveyardKeeperCoop.Multiplayer;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from OnlineDialoguePatches.SpeechBubbles.cs so the
    // source-linked harnesses that compile that file with their own dialogue
    // and cutscene stand-ins need none of the members used here.
    public partial class OnlineDialoguePatches
    {
        static partial void TryForwardClickToSceneRunner(
            SpeechBubbleGUI bubble,
            ref bool forwarded)
        {
            DialogueSync dialogue = DialogueSync.Instance;
            if (dialogue == null ||
                !CutsceneSyncPatches.TryGetJoinedSceneRunner(out CSteamID runner))
                return;
            forwarded = dialogue.RequestSceneRunnerAdvance(bubble, runner);
        }

        private static readonly System.Collections.Generic.HashSet<int> reportedClickBubbles =
            new System.Collections.Generic.HashSet<int>();

        static partial void ReportUnforwardedSharedClick(
            SpeechBubbleGUI bubble,
            bool actorOwned,
            bool forwardable,
            bool notJoined,
            bool relayedCopy)
        {
            DialogueSync dialogue = DialogueSync.Instance;
            bool hasRunner = CutsceneSyncPatches.TryGetJoinedSceneRunner(out CSteamID runner);
            bool mirror = CutsceneSyncPatches.IsRunningLocalMirrorCopy();
            // Only a click inside something shared is of interest; a player's
            // own solo dialogue goes to the game as always.
            if (dialogue == null ||
                !(dialogue.IsInSyncedDialogue || hasRunner || mirror || notJoined || relayedCopy))
                return;
            int id = bubble.GetInstanceID();
            if (reportedClickBubbles.Count >= 64) reportedClickBubbles.Clear();
            if (!reportedClickBubbles.Add(id)) return;
            CoopMod.Logger.LogInfo(
                "[OnlineDialogue] A click on a shared line went to the game's own bubble handling: " +
                $"actorOwned={actorOwned}, forwardable={forwardable}, notJoined={notJoined}, " +
                $"relayedCopy={relayedCopy}, localMirror={mirror}, sceneRunner={(hasRunner ? "yes" : "none")}, " +
                dialogue.DescribeClickRouting());
        }
    }
}
