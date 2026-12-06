using GraveyardKeeperCoop.Multiplayer;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        /// <summary>
        /// Applies the visual animation for the exact remote presentation
        /// record. Native callbacks are fenced before any subsequent visual
        /// write so a nested presentation cannot continue stale work.
        /// </summary>
        private void ApplyRemoteAnimationState()
        {
            SecondaryRemotePeer presentationRecord =
                activeRemotePresentationRecord ?? CompatibilityRemotePeerRecord;
            PlayerComponent capturedPlayer = presentationRecord?.Player;
            WorldGameObject capturedWorldObject = capturedPlayer?.wgo;
            object capturedComponents = capturedWorldObject?.components;
            BaseCharacterComponent character =
                capturedWorldObject?.components?.character;
            bool hasPresentationLease = activeRemotePresentationRecord != null;
            if (character == null ||
                (hasPresentationLease &&
                 !IsRemotePeerPresentationTargetCurrent(
                     presentationRecord,
                     capturedPlayer,
                     capturedWorldObject,
                     capturedComponents,
                     character)))
            {
                return;
            }

            if (IsRedEyeFormationPresentationPlayer(capturedPlayer) ||
                FishingPresentationSync.Instance?.IsRemoteFishing(
                    presentationRecord.SteamID) == true)
            {
                return;
            }

            if (TryReplayOrderedPlayerPose(capturedPlayer))
            {
                if (hasPresentationLease)
                {
                    IsRemotePeerPresentationTargetCurrent(
                        presentationRecord,
                        capturedPlayer,
                        capturedWorldObject,
                        capturedComponents,
                        character);
                }
                return;
            }

            if (hasPresentationLease &&
                !IsRemotePeerPresentationTargetCurrent(
                    presentationRecord,
                    capturedPlayer,
                    capturedWorldObject,
                    capturedComponents,
                    character))
            {
                return;
            }

            CharAnimState animation = presentationRecord.Animation;
            ItemDefinition.ItemType itemType = presentationRecord.ItemType;

            // SetAnimationState internally updates the animator's global state.
            character.SetAnimationState(animation, itemType);

            // Native callbacks may replace the actor or start a newer
            // presentation; do not continue into stale tool-graphics writes.
            if (hasPresentationLease &&
                !IsRemotePeerPresentationTargetCurrent(
                    presentationRecord,
                    capturedPlayer,
                    capturedWorldObject,
                    capturedComponents,
                    character))
            {
                return;
            }

            if (animation == CharAnimState.Tool)
            {
                character.SetToolGraphics((int)itemType);
            }
            else if (animation == CharAnimState.Idle)
            {
                ClearRemoteToolGraphics(character);
            }

            CoopMod.Logger.LogDebug(
                $"[OnlineCoopManager] Applied remote animation: " +
                $"state={animation}, itemType={itemType}, " +
                $"toolActive={presentationRecord.ToolAnimationActive}");
        }
    }
}
