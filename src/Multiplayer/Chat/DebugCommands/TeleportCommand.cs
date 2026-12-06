using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        private static void ExecuteTeleportCommand(
            List<string> args,
            Action<string> respond)
        {
            if (args.Count != 2)
            {
                respond("Usage: /tp <player>");
                return;
            }

            if (!DebugCommandTargeting.TryCaptureLocal(
                    out DebugCommandTargetReceipt issuer,
                    out string captureFailure))
            {
                respond(captureFailure);
                return;
            }

            string requestedName = args[1];
            if (!DebugCommandTargeting.TryResolvePlayer(
                    issuer,
                    requestedName,
                    out DebugCommandTargetReceipt target,
                    out DebugCommandTargetResolution _,
                    out string resolveFailure))
            {
                respond(resolveFailure);
                return;
            }

            var camera = CameraTools.pro_cam;
            object cinematics = CameraTools.cinematics;
            if (!DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out string unavailable))
            {
                respond(unavailable);
                return;
            }

            WorldGameObject localPlayer = issuer.LocalPlayer;
            BaseCharacterComponent localCharacter = issuer.LocalCharacter;
            Transform localTransform = issuer.LocalTransform;
            Transform targetTransform = target.TargetTransform;
            ChunkedGameObject chunk = localPlayer.GetComponent<ChunkedGameObject>();
            var questState = issuer.Save.quests;
            if (targetTransform == null || localTransform == null || chunk == null ||
                camera == null || cinematics == null || questState == null ||
                !target.IsCurrent())
            {
                respond("Teleport is unavailable because a player, chunk, quest state, or camera is not ready.");
                return;
            }

            Vector3 targetPosition = targetTransform.position;
            Vector2 destination = new Vector2(targetPosition.x, targetPosition.y);
            if (!Finite(destination.x) || !Finite(destination.y))
            {
                respond("Teleport refused: the target position is invalid.");
                return;
            }

            if (!DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out unavailable) ||
                !ReferenceEquals(localPlayer.GetComponent<ChunkedGameObject>(), chunk) ||
                !ReferenceEquals(CameraTools.pro_cam, camera) ||
                !ReferenceEquals(CameraTools.cinematics, cinematics) ||
                !ReferenceEquals(issuer.Save.quests, questState))
            {
                respond(unavailable ?? "Teleport is unavailable because a native target changed.");
                return;
            }

            // This debug-only path intentionally skips the native fade routine:
            // TeleportWithFade writes before its callback can revalidate the actor.
            questState.CheckKeyQuests("teleport");
            if (!target.IsCurrent() ||
                !DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out unavailable) ||
                !ReferenceEquals(issuer.Save.quests, questState) ||
                !ReferenceEquals(localPlayer.GetComponent<ChunkedGameObject>(), chunk) ||
                !ReferenceEquals(CameraTools.pro_cam, camera) ||
                !ReferenceEquals(CameraTools.cinematics, cinematics))
            {
                respond(unavailable ?? "Teleport stopped because a player, session, or native target changed.");
                return;
            }

            localTransform.position = new Vector3(destination.x, destination.y, 0f);
            if (!target.IsCurrent())
            {
                respond("Teleport stopped after placement because the player or session changed.");
                return;
            }

            if (!ReferenceEquals(localPlayer.GetComponent<ChunkedGameObject>(), chunk))
            {
                respond("Teleport stopped because the local chunk changed after placement.");
                return;
            }
            if (!DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out unavailable))
            {
                respond(unavailable);
                return;
            }
            chunk.RecalculateChunk();
            if (!target.IsCurrent())
            {
                respond("Teleport stopped after chunk recalculation because the player or session changed.");
                return;
            }

            if (!DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out unavailable))
            {
                respond(unavailable);
                return;
            }
            if (!ReferenceEquals(CameraTools.pro_cam, camera))
            {
                respond("Teleport stopped because the camera controller changed.");
                return;
            }
            if (!ReferenceEquals(CameraTools.cinematics, cinematics))
            {
                respond("Teleport stopped because the cinematic controller changed.");
                return;
            }
            CameraTools.MoveToPos(localTransform.position);
            if (!target.IsCurrent())
            {
                respond("Teleport stopped after camera update because the player or session changed.");
                return;
            }
            if (!ReferenceEquals(localPlayer.GetComponent<ChunkedGameObject>(), chunk))
            {
                respond("Teleport stopped because the local chunk changed during arrival.");
                return;
            }
            if (!DebugCommandTargeting.IsTeleportAvailable(
                    target, camera, cinematics, out unavailable))
            {
                respond(unavailable);
                return;
            }

            Vector3 actualPosition = localTransform.position;
            if (!Finite(actualPosition.x) || !Finite(actualPosition.y) || !Finite(actualPosition.z) ||
                !target.IsCurrent())
            {
                respond("Teleport stopped because the arrival position is invalid or stale.");
                return;
            }

            issuer.Game.player_pos = actualPosition;
            if (!target.IsCurrent())
            {
                respond("Teleport stopped after arrival publication because the player or session changed.");
                return;
            }

            if (!ReferenceEquals(SteamP2PManager.Instance, issuer.Transport) ||
                !target.IsCurrent())
            {
                respond("Teleport applied locally, but the network session changed before publication.");
                return;
            }
            issuer.Transport?.SendPositionWithState(
                actualPosition,
                localCharacter.direction,
                false,
                Vector2.zero);
            if (!target.IsCurrent())
            {
                respond("Teleport was published, but the player or session changed before confirmation.");
                return;
            }

            CoopMod.Logger.LogInfo(
                $"[DebugCommands] Teleported local player to '{requestedName}' at {actualPosition}");
            respond($"Teleported to {requestedName}.");
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static string[] CompleteTeleportCommand(CompletionContext context)
        {
            return context.ArgumentIndex == 1
                ? MatchPrefix(context.Partial, GetOnlinePlayerNames())
                : null;
        }
    }
}
