using System;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Gives the local player back the speed a join walk or an observed follow
    /// lowered, when that walk or follow ended without restoring it. Kept in its
    /// own partial because the source-linked harnesses do not compile it.
    /// </summary>
    public partial class OnlineCoopManager
    {
        // MovementComponent.GoTo keeps "the speed before walking" in these two
        // fields and sets it back when its walk completes. A join walk that the
        // mod stops, or that a newer scene replaces, never completes, so the
        // lowered walk speed stayed stored and the game's next scripted walk
        // (walking to a grave to dig it) slowed the player down again.
        // Bound on first use, so a game build without these fields only skips
        // this repair instead of failing the type's static setup.
        private static AccessTools.FieldRef<MovementComponent, bool> nativeInStoredSpeedMode;
        private static AccessTools.FieldRef<MovementComponent, float> nativeStoredSpeed;
        private static bool nativeStoredSpeedFieldsTried;

        private static bool TryBindNativeStoredSpeedFields()
        {
            if (!nativeStoredSpeedFieldsTried)
            {
                nativeStoredSpeedFieldsTried = true;
                try
                {
                    nativeInStoredSpeedMode =
                        AccessTools.FieldRefAccess<MovementComponent, bool>("_in_stored_speed_mode");
                    nativeStoredSpeed =
                        AccessTools.FieldRefAccess<MovementComponent, float>("_stored_speed");
                }
                catch (Exception ex)
                {
                    nativeInStoredSpeedMode = null;
                    nativeStoredSpeed = null;
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneWalk] The game's stored walk speed cannot be read: {ex.Message}");
                }
            }

            return nativeInStoredSpeedMode != null && nativeStoredSpeed != null;
        }

        // The local player whose speed the mod lowered, and the speed it had
        // before (0 when only a lowered speed was seen).
        private WorldGameObject loweredSpeedPlayer;
        private float loweredSpeedBefore;

        partial void NoteLocalSpeedLowered(WorldGameObject player, float speedBefore)
        {
            if (ReferenceEquals(player, null))
                return;
            if (!ReferenceEquals(loweredSpeedPlayer, player))
            {
                loweredSpeedPlayer = player;
                loweredSpeedBefore = 0f;
            }

            // Keep the first speed from before the mod lowered it: a later walk
            // or follow may read a speed an earlier one left lowered.
            if (loweredSpeedBefore <= 0f && speedBefore > 0f && !IsModLoweredSpeed(speedBefore))
                loweredSpeedBefore = speedBefore;
        }

        private static bool IsModLoweredSpeed(float speed) =>
            Mathf.Abs(speed - CUTSCENE_WALK_SPEED) <= 0.01f ||
            Mathf.Abs(speed - OBSERVED_FOLLOW_CRUISE_SPEED) <= 0.01f ||
            Mathf.Abs(speed - OBSERVED_FOLLOW_CATCH_UP_SPEED) <= 0.01f;

        /// <summary>
        /// Runs every frame. Once no join walk or follow is running and the
        /// local player has control again, a speed the mod left lowered goes
        /// back to the speed from before, and so does a lowered speed the game
        /// stored for its next scripted walk. Then the note is cleared.
        /// </summary>
        private void RestoreLoweredLocalSpeedWhenFree()
        {
            WorldGameObject player = loweredSpeedPlayer;
            if (ReferenceEquals(player, null) || observedMovementPresentation != null)
                return;

            try
            {
                WorldGameObject local = MainGame.me?.player;
                BaseCharacterComponent character = MainGame.me?.player_char;
                if (player == null || local == null || !ReferenceEquals(local, player) ||
                    local.data == null || character == null)
                {
                    ClearLoweredSpeedNote();
                    return;
                }

                // A scene of this game still holds the player: wait for it.
                if (!character.control_enabled)
                    return;

                float restored = Mathf.Max(loweredSpeedBefore, LazyConsts.PLAYER_SPEED);
                float speedNow = local.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
                if (IsModLoweredSpeed(speedNow))
                {
                    local.data.SetParam("speed", restored);
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneWalk] Restored speed {restored:F2} that an interrupted join walk or follow left at {speedNow:F2}");
                }

                if (TryBindNativeStoredSpeedFields() &&
                    nativeInStoredSpeedMode(character) &&
                    IsModLoweredSpeed(nativeStoredSpeed(character)))
                {
                    float stored = nativeStoredSpeed(character);
                    nativeStoredSpeed(character) = restored;
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneWalk] Replaced the walk speed {stored:F2} the game kept for its next scripted walk with {restored:F2}");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneWalk] Could not restore the speed after a join walk: {ex.Message}");
            }

            ClearLoweredSpeedNote();
        }

        private void ClearLoweredSpeedNote()
        {
            loweredSpeedPlayer = null;
            loweredSpeedBefore = 0f;
        }
    }
}
