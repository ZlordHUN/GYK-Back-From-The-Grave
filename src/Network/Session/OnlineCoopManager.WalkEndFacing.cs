using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Patches;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        // The end of an observed walk-up (ObservedMovement.cs, ApplyWalkEndFacing). A participant in the sender's
        // NPC conversation faces that NPC from where it stands, so both players face the one they talk to.
        static partial void FaceObservedConversationNpc(ObservedMovementPresentation record, ref bool faced)
        {
            try
            {
                Vector2 npcPoint;
                WorldGameObject self = MainGame.me?.player;
                BaseCharacterComponent character = self?.components?.character;
                if (record == null || character == null ||
                    !NpcInteractionSyncPatches.TryGetObservedNpcInteractionPoint(record.SenderID, out npcPoint))
                    return;
                Vector2 direction = self.DirTo(npcPoint);
                if (direction.sqrMagnitude < 0.0001f) return;
                character.LookAt(direction);
                faced = true;
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneWalk] Failed to face the conversation's NPC: {ex.Message}");
            }
        }
    }
}
