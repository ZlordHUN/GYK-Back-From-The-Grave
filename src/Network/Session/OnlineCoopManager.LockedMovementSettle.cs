using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    // Kept apart from OnlineCoopManager.ObservedMovement.cs so the
    // source-linked harnesses that compile that file need none of the game
    // members used here.
    public partial class OnlineCoopManager
    {
        /// <summary>
        /// A player locked by a scene while still walking keeps that walk's
        /// movement for a frame. The game's own player update then stops it
        /// (BaseCharacterComponent.UpdatePlayer while control is disabled), and
        /// that stop, arriving after the observer took the movement lease,
        /// counts as another script taking over: the walk-up and the follow
        /// ended at once, so a joining player never walked up or along. The
        /// same stop is made here, before the lease exists. A player moved by
        /// a script (player_controlled_by_script) is left alone.
        /// </summary>
        static partial void SettleLockedLocalMovement()
        {
            try
            {
                BaseCharacterComponent character = MainGame.me?.player_char;
                if (character == null || character.control_enabled ||
                    character.player_controlled_by_script)
                    return;
                if (character.movement_state == MovementComponent.MovementState.None &&
                    character.movement_dir.sqrMagnitude <= 0f)
                    return;
                character.StopMovement();
                character.movement_dir = Vector2.zero;
                CoopMod.Logger.LogInfo(
                    "[CutsceneFollow] Stopped the local player's walk from before the scene lock, " +
                    "so the game's own stop does not end the walk-up or the follow");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Could not stop the local player's earlier walk: {ex.Message}");
            }
        }

        /// <summary>
        /// Standing beside the scene's player, the follower faces the way that
        /// player faces: when the scene turns that player toward the speaking
        /// character (Gerry), the follower turns with them. Not while the
        /// join walk's own facing is still held, nor while either is moving.
        /// </summary>
        partial void MirrorObservedPlayerFacing(
            ObservedMovementPresentation record, WorldGameObject lp, WorldGameObject remote)
        {
            BaseCharacterComponent character = lp?.components?.character;
            if (character == null)
                return;
            if (walkFacingHoldUntil > 0f && Time.time < walkFacingHoldUntil)
                return;
            // In an NPC conversation the participant faces the NPC (ApplyWalkEndFacing) or
            // wherever the scene turned it (scene facing lane), not the starter's way.
            if (record != null && GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches
                    .IsObservedNpcInteractionParticipating(record.SenderID))
                return;
            BaseCharacterComponent remoteCharacter = remote?.components?.character;
            if (remoteCharacter == null ||
                character.movement_state != MovementComponent.MovementState.None ||
                remoteCharacter.movement_state != MovementComponent.MovementState.None)
                return;
            Direction remoteFacing = remoteCharacter.anim_direction;
            if (remoteFacing != Direction.Up && remoteFacing != Direction.Down &&
                remoteFacing != Direction.Left && remoteFacing != Direction.Right)
                return;
            if (character.anim_direction == remoteFacing)
                return;
            if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
                return;
            ApplyFacingToLocalPlayer((byte)remoteFacing);
        }
    }
}
