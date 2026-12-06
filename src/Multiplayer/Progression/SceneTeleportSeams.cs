using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Seams between the remote cutscene presentation (decisions 87-88) and the scene-teleport glue. The presentation
    // code calls these with plain values; the product installs the hooks (CutsceneSyncPatches.SceneTeleport.cs). A
    // portable suite that compiles the presentation code leaves them null, which keeps the old behaviour: every
    // start is admitted and no join or end is recorded. Nothing here reads or writes game state.
    internal static class SceneTeleportSeams
    {
        /// <summary>
        /// Whether a remote cutscene start may be admitted. Arguments: the script, whether the runner sent a position,
        /// whether the cutscene is mirrored locally, whether the runner's live position is known, and the distance from
        /// this machine to that live position (infinity when unknown).
        /// </summary>
        internal static Func<string, bool, bool, bool, float, bool> AdmitsRemoteStartHook;

        /// <summary>A player of this machine has just become a participant of the remote scene whose runner is given.</summary>
        internal static Action<ulong> ParticipantJoinedHook;

        /// <summary>The remote scene whose runner is given has ended on this machine.</summary>
        internal static Action<ulong> SceneEndedHook;

        internal static bool AdmitsRemoteStart(string scriptName, bool hasScope, bool mirrored, bool runnerKnown,
            float distanceToRunner)
        {
            Func<string, bool, bool, bool, float, bool> hook = AdmitsRemoteStartHook;
            return hook == null || hook(scriptName, hasScope, mirrored, runnerKnown, distanceToRunner);
        }

        internal static void NotifyParticipantJoined(ulong runner)
        {
            Action<ulong> hook = ParticipantJoinedHook;
            if (hook != null) hook(runner);
        }

        internal static void NotifySceneEnded(ulong runner)
        {
            Action<ulong> hook = SceneEndedHook;
            if (hook != null) hook(runner);
        }
    }
}
