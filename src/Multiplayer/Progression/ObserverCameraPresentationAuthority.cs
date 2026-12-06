using System;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Immutable observation of the live presentation/session/local world
    /// gathered by CutsceneSync after actor admission. Kept as a shared
    /// production seam so the exact authority comparison can be exercised
    /// without constructing game or Steam runtime objects.
    /// </summary>
    internal sealed class ObserverCameraPresentationState
    {
        internal bool SessionParticipating;
        internal bool CameraOwnershipRevoked = false;
        internal bool MirrorsLocalExecution = false;
        internal bool ActorAdmitted;
        internal ulong SenderSteamId;
        internal bool LocalSessionActive;
        internal ulong LocalSessionGeneration;
        internal object CurrentSession;
        internal object SessionCameraToken;
        internal object MovementPresentation;
        internal object ActorAdmission;
        internal object WorldGenerationTransport;
        internal object WorldGenerationNamespace;
        internal ulong WorldGenerationId;
        internal object WorldEntryAdmissionSession;
        internal object ActiveWorldEntryAttempt;
        internal object OnlineSession;
        internal bool OnlineCoopEnabled;
        internal bool IsRemoteActor;
        internal object GameInstance;
        internal object SaveIdentity;
        internal object SaveSlotIdentity;
        internal object WorldIdentity;
        internal object WorldRoot;
        internal object LocalAvatar;
        internal object LocalCharacter;
        internal object RemoteAvatar;
        internal object CameraController;
    }

    internal static class ObserverCameraPresentationAuthority
    {
        internal static bool IsAlive(object value)
        {
            if (value == null)
                return false;
            return !(value is UnityEngine.Object unityObject) ||
                   unityObject != null;
        }

        internal static bool IsCurrent(
            ObserverCameraPresentationToken token,
            ObserverCameraPresentationState state)
        {
            return token != null &&
                   state != null &&
                   state.SessionParticipating &&
                   !state.CameraOwnershipRevoked &&
                   !state.MirrorsLocalExecution &&
                   state.ActorAdmitted &&
                   state.SenderSteamId == token.SenderSteamId &&
                   state.LocalSessionActive &&
                   state.LocalSessionGeneration != 0UL &&
                   state.LocalSessionGeneration == token.LocalSessionGeneration &&
                   ReferenceEquals(state.CurrentSession, token.PresentationSession) &&
                   ReferenceEquals(state.SessionCameraToken, token) &&
                   ReferenceEquals(state.MovementPresentation, token.Presentation) &&
                   ReferenceEquals(state.ActorAdmission, token.ActorAdmission) &&
                   ReferenceEquals(state.WorldGenerationTransport,
                       token.WorldGenerationTransport) &&
                   ReferenceEquals(state.WorldGenerationNamespace,
                       token.WorldGenerationNamespace) &&
                   state.WorldGenerationId == token.WorldGenerationId &&
                   ReferenceEquals(state.WorldEntryAdmissionSession,
                       token.WorldGenerationNamespace) &&
                   state.ActiveWorldEntryAttempt == null &&
                   IsAlive(token.WorldGenerationTransport) &&
                   IsAlive(state.WorldGenerationTransport) &&
                   IsAlive(token.OnlineSession) &&
                   IsAlive(state.OnlineSession) &&
                   ReferenceEquals(state.OnlineSession, token.OnlineSession) &&
                   state.OnlineCoopEnabled &&
                   state.IsRemoteActor &&
                   IsAlive(token.GameInstance) &&
                   IsAlive(state.GameInstance) &&
                   ReferenceEquals(state.GameInstance, token.GameInstance) &&
                   IsAlive(token.SaveIdentity) &&
                   IsAlive(state.SaveIdentity) &&
                   ReferenceEquals(state.SaveIdentity, token.SaveIdentity) &&
                   IsAlive(token.SaveSlotIdentity) &&
                   IsAlive(state.SaveSlotIdentity) &&
                   ReferenceEquals(state.SaveSlotIdentity, token.SaveSlotIdentity) &&
                   IsAlive(token.WorldIdentity) &&
                   IsAlive(state.WorldIdentity) &&
                   ReferenceEquals(state.WorldIdentity, token.WorldIdentity) &&
                   IsAlive(token.WorldRoot) &&
                   IsAlive(state.WorldRoot) &&
                   ReferenceEquals(state.WorldRoot, token.WorldRoot) &&
                   IsAlive(token.LocalAvatar) &&
                   IsAlive(state.LocalAvatar) &&
                   ReferenceEquals(state.LocalAvatar, token.LocalAvatar) &&
                   IsAlive(token.LocalCharacter) &&
                   IsAlive(state.LocalCharacter) &&
                   ReferenceEquals(state.LocalCharacter, token.LocalCharacter) &&
                   IsAlive(token.RemoteAvatar) &&
                   IsAlive(state.RemoteAvatar) &&
                   ReferenceEquals(state.RemoteAvatar, token.RemoteAvatar) &&
                   IsAlive(token.CameraController) &&
                   IsAlive(state.CameraController) &&
                   ReferenceEquals(state.CameraController, token.CameraController);
        }
    }
}
