using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Product only. Footprints and footstep sounds of the other players.
    ///
    /// The game draws each character's footprints and plays its footstep sound
    /// from one trail update. The sound is plain and non-positional, so remote
    /// avatars have that update switched off (OnlineCoopManager): otherwise a
    /// player walking indoors elsewhere was heard at full volume over this
    /// player's own steps. That also left remote players without footprints and
    /// silent (live 12-06: "I couldn't see Barney's footsteps in my game").
    ///
    /// Footprints: each frame this runs the game's own trail update for every
    /// remote avatar, so their prints look, space, fade and wash off in rain
    /// exactly like this player's. Just before each run the update is told the
    /// last step sound was played where the avatar stands, so it never plays its
    /// global sound.
    ///
    /// Sound: the step sound for the ground under each remote player is played
    /// at the game's stride with the game's own distance volume (Sounds.PlaySound
    /// with a position: full within a few tiles of the camera, silent beyond
    /// about nine).
    /// </summary>
    internal static class RemoteFootsteps
    {
        // The game plays a step each time a character has moved this far (squared).
        private const float StepDistanceSquared = 7000f;
        // A longer jump between two checks is a teleport or a respawn, not walking.
        private const float JumpDistanceSquared = 400f * 400f;
        private const float CheckIntervalSeconds = 0.08f;

        private static readonly FieldInfo TrailDefinitionField =
            AccessTools.Field(typeof(LeaveTrailComponent), "_trail_definition");
        // Where the trail update last played a step sound; set to the avatar's
        // position before each run so the update never plays its global sound.
        private static AccessTools.FieldRef<LeaveTrailComponent, Vector2> lastSoundPosition;

        private static readonly Dictionary<ulong, Vector2> lastStepAt = new Dictionary<ulong, Vector2>();
        private static readonly List<ulong> seen = new List<ulong>();
        private static readonly List<ulong> gone = new List<ulong>();
        private static float nextCheckAt;
        private static bool failed;

        internal static void Tick()
        {
            if (failed)
                return;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !MainGame.game_started ||
                MainGame.paused || MainGame.me?.player == null)
            {
                lastStepAt.Clear();
                return;
            }
            try
            {
                List<KeyValuePair<CSteamID, PlayerComponent>> remotes = online.GetRemotePlayersSnapshot();
                DrawFootprints(remotes);

                float now = Time.realtimeSinceStartup;
                if (now < nextCheckAt)
                    return;
                nextCheckAt = now + CheckIntervalSeconds;
                Step(remotes);
            }
            catch (Exception ex)
            {
                failed = true;
                lastStepAt.Clear();
                CoopMod.Logger.LogWarning("[RemoteFootsteps] Turned off after an error: " + ex.Message);
            }
        }

        /// <summary>
        /// Runs the game's trail update for each remote avatar, as the game does for
        /// its own player every frame, with the step sound marked as already played.
        /// The update stays switched off between runs, so the game's own call still
        /// does nothing for these avatars.
        /// </summary>
        private static void DrawFootprints(List<KeyValuePair<CSteamID, PlayerComponent>> remotes)
        {
            if (remotes.Count == 0)
                return;
            if (lastSoundPosition == null)
                lastSoundPosition = AccessTools.FieldRefAccess<LeaveTrailComponent, Vector2>("_prev_pos_sound");
            for (int i = 0; i < remotes.Count; i++)
            {
                PlayerComponent player = remotes[i].Value;
                WorldGameObject wgo = player?.wgo;
                LeaveTrailComponent trail = player?.Trail;
                if (trail == null || wgo == null || !wgo.gameObject.activeInHierarchy)
                    continue;
                lastSoundPosition(trail) = (Vector2)wgo.transform.position;
                trail.UpdateTrails = true;
                try
                {
                    trail.CustomUpdate();
                }
                finally
                {
                    trail.UpdateTrails = false;
                }
            }
        }

        private static void Step(List<KeyValuePair<CSteamID, PlayerComponent>> remotes)
        {
            seen.Clear();
            for (int i = 0; i < remotes.Count; i++)
            {
                ulong id = remotes[i].Key.m_SteamID;
                PlayerComponent player = remotes[i].Value;
                WorldGameObject wgo = player?.wgo;
                if (id == 0UL || wgo == null || !wgo.gameObject.activeInHierarchy)
                    continue;
                seen.Add(id);

                Vector2 position = wgo.transform.position;
                if (!lastStepAt.TryGetValue(id, out Vector2 last))
                {
                    lastStepAt[id] = position;
                    continue;
                }
                float moved = (last - position).sqrMagnitude;
                if (moved > JumpDistanceSquared)
                {
                    lastStepAt[id] = position;
                    continue;
                }
                if (moved <= StepDistanceSquared)
                    continue;
                lastStepAt[id] = position;
                PlayStep(player, position);
            }

            gone.Clear();
            foreach (ulong id in lastStepAt.Keys)
                if (!seen.Contains(id))
                    gone.Add(id);
            for (int i = 0; i < gone.Count; i++)
                lastStepAt.Remove(gone[i]);
        }

        private static void PlayStep(PlayerComponent player, Vector2 position)
        {
            LeaveTrailComponent trail = player.Trail;
            if (trail == null || TrailDefinitionField == null)
                return;
            TrailDefinition definition = TrailDefinitionField.GetValue(trail) as TrailDefinition;
            if (definition == null)
                return;
            TrailTypeDefinition step = definition.GetByType(WorldMap.GetGroundType(position));
            if (step == null || string.IsNullOrEmpty(step.sound) || step.sound == "[None]")
                return;
            Sounds.PlaySound(step.sound, position, false, 0f);
        }
    }
}
