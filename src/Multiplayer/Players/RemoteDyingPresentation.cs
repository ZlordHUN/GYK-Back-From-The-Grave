using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Product only. Another player's death plays its dying animation here.
    ///
    /// The game starts a player's death with the animator trigger "do_dying"
    /// and the Dying pose (WorldGameObject.DoPreZeroHPActivity). The pose
    /// reaches the other players with the rest of the avatar's pose, but the
    /// trigger does not, so the avatar stood still until it was moved to the
    /// respawn point (live 12-06). When an avatar enters the Dying pose here,
    /// this fires the same trigger once.
    ///
    /// The end of that animation runs the avatar's zero-HP handling, as for
    /// the dying player itself. For a player object that only hands the death
    /// to PlayerDeathTransition.Dispatch, which ignores any victim that is not
    /// this game's own player, so nothing happens to anyone here.
    /// </summary>
    internal static class RemoteDyingPresentation
    {
        private const string DyingTrigger = "do_dying";

        private static readonly HashSet<ulong> dying = new HashSet<ulong>();
        private static readonly List<ulong> left = new List<ulong>();
        private static bool failed;

        internal static void Tick()
        {
            if (failed)
                return;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !MainGame.game_started)
            {
                dying.Clear();
                return;
            }

            try
            {
                List<KeyValuePair<CSteamID, PlayerComponent>> remotes = online.GetRemotePlayersSnapshot();
                left.Clear();
                left.AddRange(dying);
                for (int i = 0; i < remotes.Count; i++)
                {
                    ulong id = remotes[i].Key.m_SteamID;
                    WorldGameObject wgo = remotes[i].Value?.wgo;
                    BaseCharacterComponent character = wgo?.components?.character;
                    if (id == 0UL || character == null || !wgo.is_player)
                        continue;
                    left.Remove(id);
                    if (character.anim_state != CharAnimState.Dying)
                    {
                        dying.Remove(id);
                        continue;
                    }
                    if (!dying.Add(id))
                        continue;
                    CustomNetworkAnimatorSync animator = wgo.components.animator;
                    if (animator == null || !wgo.gameObject.activeInHierarchy || !HasTrigger(animator, DyingTrigger))
                        continue;
                    animator.SetTrigger(DyingTrigger);
                    CoopMod.Logger.LogInfo("[RemotePlayers] Played " +
                        SteamFriends.GetFriendPersonaName(remotes[i].Key) + "'s dying animation");
                }
                for (int i = 0; i < left.Count; i++)
                    dying.Remove(left[i]);
            }
            catch (Exception ex)
            {
                failed = true;
                dying.Clear();
                CoopMod.Logger.LogWarning("[RemotePlayers] Dying animations turned off after an error: " + ex.Message);
            }
        }

        private static bool HasTrigger(CustomNetworkAnimatorSync animator, string name)
        {
            AnimatorControllerParameter[] parameters = animator.parameters;
            if (parameters == null)
                return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].type == AnimatorControllerParameterType.Trigger &&
                    string.Equals(parameters[i].name, name, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
