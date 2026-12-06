using System;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Validates the detached local lifetime pinned by a presentation token.
    /// It intentionally does not depend on mutable remote-session or movement
    /// presentation registration, which may already have been cleared while a
    /// native camera call unwinds.
    /// </summary>
    internal static class ObserverCameraLocalRestoreAuthority
    {
        internal static bool Matches(
            ObserverCameraPresentationToken token,
            object onlineSession,
            bool localSessionActive,
            bool allowEndedCapturedGeneration,
            ulong localSessionGeneration,
            object worldGenerationTransport,
            object activeWorldGenerationNamespace,
            ulong activeWorldGenerationId,
            object worldEntryAdmissionSession,
            object activeWorldEntryAttempt,
            object gameInstance,
            object saveIdentity,
            object saveSlotIdentity,
            object worldIdentity,
            object worldRoot,
            object localAvatar,
            object localCharacter,
            object cameraController)
        {
            bool activeWorldMatches = token != null &&
                ReferenceEquals(worldGenerationTransport,
                    token.WorldGenerationTransport) &&
                token.WorldGenerationNamespace != null &&
                token.WorldGenerationId != 0UL &&
                ReferenceEquals(activeWorldGenerationNamespace,
                    token.WorldGenerationNamespace) &&
                activeWorldGenerationId == token.WorldGenerationId &&
                ReferenceEquals(worldEntryAdmissionSession,
                    token.WorldGenerationNamespace) &&
                activeWorldEntryAttempt == null;
            bool endedWorldMatches = token != null &&
                allowEndedCapturedGeneration &&
                ReferenceEquals(worldGenerationTransport,
                    token.WorldGenerationTransport) &&
                activeWorldGenerationNamespace == null &&
                activeWorldGenerationId == 0UL &&
                worldEntryAdmissionSession == null &&
                activeWorldEntryAttempt == null;

            return token != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.WorldGenerationTransport) &&
                   ObserverCameraPresentationAuthority.IsAlive(worldGenerationTransport) &&
                   onlineSession != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.OnlineSession) &&
                   ObserverCameraPresentationAuthority.IsAlive(onlineSession) &&
                   (localSessionActive ? activeWorldMatches : endedWorldMatches) &&
                   localSessionGeneration != 0UL &&
                   localSessionGeneration == token.LocalSessionGeneration &&
                   gameInstance != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.GameInstance) &&
                   ObserverCameraPresentationAuthority.IsAlive(gameInstance) &&
                   saveIdentity != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.SaveIdentity) &&
                   ObserverCameraPresentationAuthority.IsAlive(saveIdentity) &&
                   saveSlotIdentity != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.SaveSlotIdentity) &&
                   ObserverCameraPresentationAuthority.IsAlive(saveSlotIdentity) &&
                   worldIdentity != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.WorldIdentity) &&
                   ObserverCameraPresentationAuthority.IsAlive(worldIdentity) &&
                   worldRoot != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.WorldRoot) &&
                   ObserverCameraPresentationAuthority.IsAlive(worldRoot) &&
                   localAvatar != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.LocalAvatar) &&
                   ObserverCameraPresentationAuthority.IsAlive(localAvatar) &&
                   localCharacter != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.LocalCharacter) &&
                   ObserverCameraPresentationAuthority.IsAlive(localCharacter) &&
                   cameraController != null &&
                   ObserverCameraPresentationAuthority.IsAlive(token.CameraController) &&
                   ObserverCameraPresentationAuthority.IsAlive(cameraController) &&
                   ReferenceEquals(onlineSession, token.OnlineSession) &&
                   ReferenceEquals(gameInstance, token.GameInstance) &&
                   ReferenceEquals(saveIdentity, token.SaveIdentity) &&
                   ReferenceEquals(saveSlotIdentity, token.SaveSlotIdentity) &&
                   ReferenceEquals(worldIdentity, token.WorldIdentity) &&
                   ReferenceEquals(worldRoot, token.WorldRoot) &&
                   ReferenceEquals(localAvatar, token.LocalAvatar) &&
                   ReferenceEquals(localCharacter, token.LocalCharacter) &&
                   ReferenceEquals(cameraController, token.CameraController);
        }
    }
}
