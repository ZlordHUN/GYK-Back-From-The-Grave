using System;
using System.Collections.Generic;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CutsceneSyncPatches
    {
        private const float LateJoinCameraRetrySeconds = 10f;
        private const float LateJoinCameraRetryInterval = 0.5f;
        // The first check that refused the observer camera, for one log line.
        private static string observerCameraRefusal;

        /// <summary>
        /// Re-applies the sender's latest camera target for a short window
        /// after this player joins the scene. The join can land while a native
        /// teleport is still finishing, and the teleport puts the camera back
        /// on the local player afterwards (live 12-03: the late joiner's camera
        /// stayed on themselves in the morgue).
        /// </summary>
        private static void TickRemoteCutsceneCameraRetry(RemoteCutsceneSession session)
        {
            if (session == null || !session.IsParticipating ||
                session.MirrorsLocalExecution)
                return;
            float now = Time.realtimeSinceStartup;
            if (session.CameraRetryUntil <= 0f)
                session.CameraRetryUntil = now + LateJoinCameraRetrySeconds;
            if (session.CameraOwnershipRevoked)
            {
                // A native camera reset right after the join (the join's own
                // teleport finishing) revokes the lease. Take it back once
                // inside the window; a later local camera change still wins.
                if (session.CameraRetakeUsed || now > session.CameraRetryUntil)
                    return;
                session.CameraRetakeUsed = true;
                session.CameraOwnershipRevoked = false;
                session.CameraToken = null;
            }
            CutsceneCameraState state = session.CameraState;
            if (now > session.CameraRetryUntil || now < session.NextCameraRetryAt ||
                !IsValidRemoteCameraState(state) || state.FlyBack ||
                observerCameraLeaseOwner.HoldsNativeLease(session.SenderID.m_SteamID))
                return;
            session.NextCameraRetryAt = now + LateJoinCameraRetryInterval;
            if (!TryEnterRemoteCutsceneActor(
                    session,
                    "remote camera join retry",
                    out CharacterActorScope actorScope))
                return;
            using (actorScope)
            {
                ApplyRemoteCutsceneCamera(session, state);
            }
        }

        private static bool ApplyRemoteCutsceneCamera(
            RemoteCutsceneSession session,
            CutsceneCameraState state)
        {
            if (!IsValidRemoteCameraState(state) ||
                session == null ||
                session.CameraOwnershipRevoked ||
                !session.IsParticipating ||
                session.MirrorsLocalExecution ||
                !object.ReferenceEquals(remoteCutsceneSession, session))
            {
                return false;
            }

            observerCameraRefusal = null;
            if (!TryGetObserverCameraToken(
                    session,
                    out ObserverCameraPresentationToken token))
            {
                if (!session.CameraRefusalLogged)
                {
                    session.CameraRefusalLogged = true;
                    CoopMod.Logger.LogInfo(
                        "[CutsceneSync] Remote camera target not applied yet: " +
                        (observerCameraRefusal ?? "unknown"));
                }
                return false;
            }

            if (state.FlyBack)
            {
                RestoreRemoteCutsceneCamera(session, "remote camera flyback");
                return true;
            }

            Transform target = ResolveRemoteCameraTarget(state);
            if (!observerCameraLeaseOwner.TryApply(
                    token,
                    target,
                    state.TargetPosition,
                    state.Duration,
                    () => IsObserverCameraTokenCurrent(session, token),
                    () => CanRestoreObserverCameraToken(token),
                    () => OnObserverCameraOwnershipRevoked(session, token),
                    out string error))
            {
                if (!session.CameraRefusalLogged)
                {
                    session.CameraRefusalLogged = true;
                    CoopMod.Logger.LogWarning(
                        "[CutsceneSync] Remote observer camera lease refused: " +
                        error);
                }
                return false;
            }

            CoopMod.Logger.LogInfo(
                $"[CutsceneSync] Applied remote camera target " +
                $"'{state.TargetObjId}'/'{state.TargetName}' " +
                $"(uid={state.TargetUniqueId})");
            return true;
        }

        private static bool TryGetObserverCameraToken(
            RemoteCutsceneSession session,
            out ObserverCameraPresentationToken token)
        {
            token = null;
            if (!observerCameraLeaseOwner.IsReady ||
                session == null ||
                session.CameraOwnershipRevoked ||
                !session.IsParticipating ||
                session.MirrorsLocalExecution ||
                session.MovementPresentation == null ||
                !object.ReferenceEquals(remoteCutsceneSession, session))
            {
                observerCameraRefusal = !observerCameraLeaseOwner.IsReady
                    ? "camera hooks not ready"
                    : session?.MovementPresentation == null
                        ? "no observed movement presentation"
                        : "session not current";
                return false;
            }

            if (session.CameraToken != null)
            {
                if (IsObserverCameraTokenCurrent(session, session.CameraToken))
                {
                    token = session.CameraToken;
                    return true;
                }
                observerCameraRefusal = "camera token expired";
                return false;
            }

            if (!TryEnterRemoteCutsceneActor(
                    session,
                    "remote camera lease acquisition",
                    out CharacterActorScope actorScope))
            {
                observerCameraRefusal = "actor scope";
                return false;
            }

            using (actorScope)
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                MainGame game = MainGame.me;
                ulong localSessionGeneration =
                    SteamIdCharacterResolver.SessionGeneration;
                SteamP2PManager worldTransport = SteamP2PManager.Instance;
                if (worldTransport == null ||
                    worldTransport.LoadingWorldEntryAttempt != null ||
                    !worldTransport.TryGetActiveWorldGenerationNamespace(
                        out object worldGenerationNamespace,
                        out ulong worldGenerationId) ||
                    worldGenerationId == 0UL ||
                    !object.ReferenceEquals(
                        worldTransport.WorldEntryAdmissionSession,
                        worldGenerationNamespace))
                {
                    observerCameraRefusal = worldTransport?.LoadingWorldEntryAttempt != null
                        ? "world entry in progress"
                        : "world generation";
                    return false;
                }
                WorldGameObject remoteAvatar =
                    online?.GetRemotePlayer(session.SenderID);
                if (online == null ||
                    !online.IsOnlineCoopEnabled ||
                    !online.IsRemotePlayer(session.SenderID) ||
                    !SteamIdCharacterResolver.IsSessionActive ||
                    localSessionGeneration == 0UL ||
                    game == null ||
                    game.save == null ||
                    game.save_slot == null ||
                    WorldMap.objs == null ||
                    game.world_root == null ||
                    game.player == null ||
                    game.player_char == null ||
                    remoteAvatar == null ||
                    !object.ReferenceEquals(remoteCutsceneSession, session) ||
                    !observerCameraLeaseOwner.TryCaptureNativeController(
                        out object cameraController))
                {
                    observerCameraRefusal = remoteAvatar == null
                        ? "sender avatar missing"
                        : game?.player == null || game?.player_char == null
                            ? "local player missing"
                            : "native camera state unavailable";
                    return false;
                }

                token = new ObserverCameraPresentationToken(
                    session.MovementPresentation,
                    session.Actor,
                    session.SenderID.m_SteamID,
                    session,
                    online,
                    game,
                    game.save,
                    game.save_slot,
                    localSessionGeneration,
                    worldTransport,
                    worldGenerationNamespace,
                    worldGenerationId,
                    WorldMap.objs,
                    game.world_root,
                    game.player,
                    game.player_char,
                    remoteAvatar,
                    cameraController);
                session.CameraToken = token;
                return true;
            }
        }

        private static bool IsObserverCameraTokenCurrent(
            RemoteCutsceneSession session,
            ObserverCameraPresentationToken token)
        {
            if (session == null || token == null ||
                !TryEnterRemoteCutsceneActor(
                    session,
                    "remote camera lease validation",
                    out CharacterActorScope actorScope))
            {
                return false;
            }

            using (actorScope)
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                MainGame game = MainGame.me;
                SteamP2PManager worldTransport = SteamP2PManager.Instance;
                if (worldTransport == null)
                    return false;
                object worldGenerationNamespace = null;
                ulong worldGenerationId = 0UL;
                bool hasWorldGeneration =
                    worldTransport.LoadingWorldEntryAttempt == null &&
                    worldTransport.TryGetActiveWorldGenerationNamespace(
                        out worldGenerationNamespace,
                        out worldGenerationId);
                observerCameraLeaseOwner.TryCaptureNativeController(
                    out object cameraController);
                var state = new ObserverCameraPresentationState
                {
                    SessionParticipating = session.IsParticipating,
                    CameraOwnershipRevoked = session.CameraOwnershipRevoked,
                    MirrorsLocalExecution = session.MirrorsLocalExecution,
                    ActorAdmitted = true,
                    SenderSteamId = session.SenderID.m_SteamID,
                    LocalSessionActive = SteamIdCharacterResolver.IsSessionActive,
                    LocalSessionGeneration = SteamIdCharacterResolver.SessionGeneration,
                    CurrentSession = remoteCutsceneSession,
                    SessionCameraToken = session.CameraToken,
                    MovementPresentation = session.MovementPresentation,
                    ActorAdmission = session.Actor,
                    WorldGenerationTransport = worldTransport,
                    WorldGenerationNamespace = hasWorldGeneration
                        ? worldGenerationNamespace
                        : null,
                    WorldGenerationId = hasWorldGeneration ? worldGenerationId : 0UL,
                    WorldEntryAdmissionSession = worldTransport.WorldEntryAdmissionSession,
                    ActiveWorldEntryAttempt = worldTransport.LoadingWorldEntryAttempt,
                    OnlineSession = online,
                    OnlineCoopEnabled = online != null && online.IsOnlineCoopEnabled,
                    IsRemoteActor = online != null && online.IsRemotePlayer(session.SenderID),
                    GameInstance = game,
                    SaveIdentity = game?.save,
                    SaveSlotIdentity = game?.save_slot,
                    WorldIdentity = WorldMap.objs,
                    WorldRoot = game?.world_root,
                    LocalAvatar = game?.player,
                    LocalCharacter = game?.player_char,
                    RemoteAvatar = online?.GetRemotePlayer(session.SenderID),
                    CameraController = cameraController
                };
                return ObserverCameraPresentationAuthority.IsCurrent(token, state);
            }
        }

        private static bool CanRestoreObserverCameraToken(
            ObserverCameraPresentationToken token)
        {
            if (token == null)
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            MainGame game = MainGame.me;
            SteamP2PManager worldTransport = SteamP2PManager.Instance;
            if (worldTransport == null ||
                !object.ReferenceEquals(
                    worldTransport,
                    token.WorldGenerationTransport))
            {
                return false;
            }

            bool localSessionActive = SteamIdCharacterResolver.IsSessionActive;
            object worldGenerationNamespace = null;
            ulong worldGenerationId = 0UL;
            bool hasActiveWorld =
                worldTransport.LoadingWorldEntryAttempt == null &&
                worldTransport.TryGetActiveWorldGenerationNamespace(
                    out worldGenerationNamespace,
                    out worldGenerationId);
            if (localSessionActive && !hasActiveWorld)
                return false;
            if (!localSessionActive && hasActiveWorld)
                return false;
            if (!observerCameraLeaseOwner.TryCaptureNativeController(
                    out object cameraController))
            {
                return false;
            }

            return ObserverCameraLocalRestoreAuthority.Matches(
                token,
                online,
                localSessionActive,
                true,
                SteamIdCharacterResolver.SessionGeneration,
                worldTransport,
                worldGenerationNamespace,
                worldGenerationId,
                worldTransport.WorldEntryAdmissionSession,
                worldTransport.LoadingWorldEntryAttempt,
                game,
                game?.save,
                game?.save_slot,
                WorldMap.objs,
                game?.world_root,
                game?.player,
                game?.player_char,
                cameraController);
        }

        private static void OnObserverCameraOwnershipRevoked(
            RemoteCutsceneSession session,
            ObserverCameraPresentationToken token)
        {
            if (session != null && token != null &&
                object.ReferenceEquals(session.CameraToken, token))
            {
                session.CameraOwnershipRevoked = true;
            }
        }

        private static bool IsValidRemoteCameraState(
            CutsceneCameraState state)
        {
            if (state == null ||
                float.IsNaN(state.Duration) ||
                float.IsInfinity(state.Duration) ||
                state.Duration < 0f ||
                state.Duration > 30f)
            {
                return false;
            }
            if (state.FlyBack)
                return true;

            const float maximumCoordinate = 1000000f;
            Vector3 position = state.TargetPosition;
            return IsFiniteBoundedCoordinate(position.x, maximumCoordinate) &&
                   IsFiniteBoundedCoordinate(position.y, maximumCoordinate) &&
                   IsFiniteBoundedCoordinate(position.z, maximumCoordinate);
        }

        private static bool IsFiniteBoundedCoordinate(
            float value,
            float maximumMagnitude)
        {
            return !float.IsNaN(value) &&
                   !float.IsInfinity(value) &&
                   Math.Abs((double)value) <= maximumMagnitude;
        }

        private static Transform ResolveRemoteCameraTarget(
            CutsceneCameraState state)
        {
            WorldGameObject targetWgo = null;
            if (state.TargetUniqueId != 0L)
            {
                targetWgo = WorldMap.GetWorldGameObjectByUniqueId(
                    state.TargetUniqueId,
                    false);
            }

            if (targetWgo == null &&
                !string.IsNullOrEmpty(state.TargetCustomTag))
            {
                targetWgo = WorldMap.GetWorldGameObjectByCustomTag(
                    state.TargetCustomTag,
                    true);
            }

            if (targetWgo == null &&
                !string.IsNullOrEmpty(state.TargetObjId))
            {
                targetWgo = WorldMap.GetWorldGameObjectByObjId(
                    state.TargetObjId,
                    true);
            }

            if (targetWgo != null)
            {
                if (!string.IsNullOrEmpty(state.TargetRelativePath))
                {
                    Transform child = targetWgo.transform.Find(
                        state.TargetRelativePath);
                    if (child != null)
                        return child;
                }
                return targetWgo.transform;
            }

            return null;
        }

        private static void RestoreRemoteCutsceneCamera(
            RemoteCutsceneSession session,
            string reason)
        {
            ObserverCameraPresentationToken token = session?.CameraToken;
            if (token == null)
                return;

            ObserverCameraSessionCleanup.ReleaseAndDetach(
                observerCameraLeaseOwner,
                token,
                () =>
                {
                    if (object.ReferenceEquals(session.CameraToken, token))
                        session.CameraToken = null;
                },
                () => CanRestoreObserverCameraToken(token),
                reason);
        }
    }
}
