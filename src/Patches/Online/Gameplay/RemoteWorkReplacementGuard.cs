using System;
using System.Reflection;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    internal static class RemoteWorkReplacementGuard
    {
        private static readonly FieldInfo Target = typeof(ToolComponent).GetField("_target_obj", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo WasUsing = typeof(ToolComponent).GetField("_was_using_tool", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static void StopLocalWorkForReplacement(WorldGameObject replaced)
        {
            if (replaced == null || OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                return;
            WorldGameObject player = MainGame.me?.player;
            ToolComponent tool = player?.components?.tool;
            if (tool == null || Target == null || WasUsing == null)
                return;

            WorldGameObject currentTarget = Target.GetValue(tool) as WorldGameObject;
            bool exactTarget = ReferenceEquals(currentTarget, replaced);
            // Item-loop callbacks briefly clear _target_obj while Work remains
            // held. Only the same nearby target plus retained tool intent counts;
            // standing near a replacement cannot cancel an unrelated action.
            bool betweenLoops = currentTarget == null &&
                ReferenceEquals(player.components?.interaction?.nearest, replaced) &&
                ((bool)WasUsing.GetValue(tool) || player.temp_do_work);
            if (!exactTarget && !betweenLoops)
                return;

            player.temp_do_work = false;
            // Native StopUsingTool clears the old animation callback/target and
            // action timestamp; dont_work_anymore requires release before rework.
            // Run before Restore so OnWorkFinished still sees the OLD operation.
            tool.StopUsingTool(false, true, false);
            tool.ResetLastActionTime();
            var character = player.components?.character;
            if (character?.anim_state == CharAnimState.Tool)
                character.SetAnimationState(CharAnimState.Idle, ItemDefinition.ItemType.None);
        }
    }
}
