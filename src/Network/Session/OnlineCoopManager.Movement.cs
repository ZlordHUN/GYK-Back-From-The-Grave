using System;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private object movementReceiverLifetime = new object();
        internal object MovementReceiverLifetime => movementReceiverLifetime;
        private int lastMovementAttemptFrame = int.MinValue;
        private double nextMovementRetryAt;
        private bool hasMovementVelocitySample;
        private Vector3 lastMovementVelocitySamplePosition;
        private float lastMovementVelocitySampleTime;

        private void ResetMovementPublication()
        {
            ResetAnimationPublication();
            lastMovementAttemptFrame = int.MinValue;
            nextMovementRetryAt = 0d;
            hasMovementVelocitySample = false;
        }

        private Vector2 CalculateSentPositionVelocity(Vector3 currentPosition)
        {
            if (!hasMovementVelocitySample) return Vector2.zero;
            double elapsed = (double)Time.realtimeSinceStartup - lastMovementVelocitySampleTime;
            if (double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed <= 0.0001d) return Vector2.zero;
            double dx = (double)currentPosition.x - lastMovementVelocitySamplePosition.x;
            double dy = (double)currentPosition.y - lastMovementVelocitySamplePosition.y;
            double dz = (double)currentPosition.z - lastMovementVelocitySamplePosition.z;
            double distance = dx * dx + dy * dy + dz * dz;
            if (double.IsNaN(distance) || double.IsInfinity(distance) || distance > 128d * 128d) return Vector2.zero;
            return new Vector2((float)(dx / elapsed), (float)(dy / elapsed));
        }
        private sealed class MovementPlaybackSource { internal ulong SenderNonce; }
        private readonly ConditionalWeakTable<PlayerComponent, MovementPlaybackSource> movementPlaybackSources =
            new ConditionalWeakTable<PlayerComponent, MovementPlaybackSource>();

        private static bool MovementObjectAlive(object value) => !ReferenceEquals(value, null) &&
            (!(value is UnityEngine.Object native) || native != null);

        // Transport admission pins the native campaign roots and per-actor sequence.
        // The consumer additionally pins the exact avatar/ghost record: callbacks
        // must not redirect the rest of this sample into a replacement presentation.
        private void OnRemotePlayerMovementReceived(CSteamID sender, PlayerMovementMessage sample)
        {
            var transport = SteamP2PManager.Instance;
            object lifetime = movementReceiverLifetime;
            if (remotePeerRecords == null ||
                !TryGetRemotePeerRecord(
                    sender.m_SteamID,
                    out PeerSessionKey peerKey,
                    out SecondaryRemotePeer peer))
            {
                return; // Normal peer lifecycle creates avatars; a datagram does not.
            }

            bool primary = remotePeerRecords.SelectedKey == peerKey;
            var player = peer.Player;
            var ghost = peer.Ghost;
            if (player == null || transport == null || sample == null) return;
            var wgo = player.wgo;
            var transform = player.transform;
            var worldTransform = wgo?.transform;
            var components = wgo?.components;
            var character = components?.character;
            // Selection only chooses the primary-specific behavior for this
            // packet. It is not part of the avatar lease: a still-current
            // survivor must retain ordered-pose callbacks when promoted.
            bool Current()
            {
                return PlayerMovementMessage.EnsureRecordTypeCoverage() &&
                    ReferenceEquals(Instance, this) && IsOnlineCoopEnabled &&
                    ReferenceEquals(movementReceiverLifetime, lifetime) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.IsPlayerMovementCurrent(sender, sample) &&
                    remotePeerRecords.IsCurrent(peerKey, peer) &&
                    ReferenceEquals(peer.Player, player) &&
                    ReferenceEquals(peer.Ghost, ghost) &&
                    MovementObjectAlive(player) && MovementObjectAlive(transform) &&
                    ReferenceEquals(player.transform, transform) && ReferenceEquals(player.wgo, wgo) &&
                    (ReferenceEquals(wgo, null) || (MovementObjectAlive(wgo) &&
                        ReferenceEquals(wgo.transform, worldTransform) && MovementObjectAlive(worldTransform) &&
                        ReferenceEquals(wgo.components, components) && ReferenceEquals(components?.character, character))) &&
                    (ReferenceEquals(ghost, null) || MovementObjectAlive(ghost));
            }
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !Current()) return;
            var playbackSource = movementPlaybackSources.GetValue(player, _ => new MovementPlaybackSource());
            bool followIntro = primary && ShouldUseIntroFollowPositioning();
            if (peer.TeleportLockActive)
            {
                if (Time.time < peer.TeleportLockEndTime) return;
                peer.TeleportLockActive = false;
            }
            if (!Current()) return;

            // One immutable frame supplies both semantic state and position.
            // Snapping must not erase this frame's moving flag or velocity.
            peer.Velocity = sample.Velocity;
            if (sample.Direction.sqrMagnitude > 0.0001f)
                peer.Direction = sample.Direction;
            peer.Moving = sample.IsMoving;
            if (sample.IsMoving)
                peer.IdleTimer = 0f;
            if (!Current()) return;

            ApplyOrderedPlayerPose(sender, sample, player, character, Current);
            if (!Current()) return;

            bool incarnationChanged = playbackSource.SenderNonce != 0 && playbackSource.SenderNonce != sample.SenderNonce;
            bool beyondSnapDistance = primary
                ? Distance2D(transform.position, sample.Position) >= RemoteTeleportSnapDistance
                : Vector3.Distance(transform.position, sample.Position) >= SecondaryTeleportSnapDistance;
            bool snap = !followIntro &&
                (incarnationChanged || !peer.HasPosition || beyondSnapDistance);
            if (!Current()) return;
            peer.TargetPosition = sample.Position;
            peer.HasPosition = true;
            if (followIntro) return;
            if (snap)
            {
                transform.position = sample.Position;
                if (!Current()) return;
                if (worldTransform != null) worldTransform.position = sample.Position;
                if (!Current()) return;
                ghost?.ForcePosition(sample.Position);
                if (!Current()) return;
            }
            // A restarted sender's clock can be lower. Once its new incarnation
            // is authenticated, discard the old ghost history even if the avatar
            // survived reconnect and the position delta is too small to teleport.
            playbackSource.SenderNonce = sample.SenderNonce;
            ghost?.PushSnapshot(sample.Position, sample.Velocity, sample.Timestamp);
            if (!Current() || !snap) return;
            var chunked = player.GetComponent<ChunkedGameObject>();
            if (!Current()) return;
            chunked?.RecalculateChunk();
            if (!Current() || !primary) return;
            using (UseRemotePeerCompatibilityRecord(peer))
                DisableAIPathfinding();
            if (!Current()) return;
            using (UseRemotePeerCompatibilityRecord(peer))
                ForceRemotePlayerVisible();
        }

        // A stationary player in a cutscene sends no movement samples, so the
        // action pose rode only on its reliable PlayerAnimation message. When
        // that one did not arrive (Gerry's dig-up: the host's shovel stop),
        // the other players kept showing the tool loop for the whole scene.
        // A pose that differs from
        // the one the last movement sample carried is therefore also sent as
        // a state sample, at the normal sample rate, until one is published.
        // Both lanes carry the same action, so the receiver applies it once.
        private bool PoseChangedSinceLastSample()
        {
            if (!hasSentPositionSample ||
                !TryGetLocalAnimationPose(out int state, out int item, out _, out _))
                return false;
            return state != lastSentAnimationState || item != lastSentItemType;
        }

        // Only successful publication advances producer bookkeeping. A refused
        // stop/keepalive remains pending and is retried with a fresh sequence.
        private bool TryPublishLocalMovement(Vector3 position, Vector2 direction, bool moving, Vector2 velocity)
        {
            float sampledAt = Time.realtimeSinceStartup;
            int frame = Time.frameCount;
            if (float.IsNaN(sampledAt) || float.IsInfinity(sampledAt) || sampledAt < 0f ||
                lastMovementAttemptFrame == frame || sampledAt < nextMovementRetryAt) return false;
            // Regular, keepalive and immediate-stop paths share one attempt
            // budget. A refusing peer cannot multiply fanout on every frame.
            lastMovementAttemptFrame = frame;
            nextMovementRetryAt = (double)sampledAt + 0.05d;
            var transport = SteamP2PManager.Instance;
            var player = localPlayer;
            object lifetime = movementReceiverLifetime;
            if (transport == null || player == null) return false;
            var transform = player.transform;
            var wgo = player.wgo;
            var components = wgo?.components;
            var character = components?.character;
            var capturedDirection = character?.direction ?? Vector2.down;
            var capturedMovement = character?.movement_dir ?? Vector2.zero;
            var capturedAnimation = character?.anim_state ?? CharAnimState.Idle;
            bool Current()
            {
                return ReferenceEquals(Instance, this) && IsOnlineCoopEnabled &&
                    ReferenceEquals(movementReceiverLifetime, lifetime) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) && ReferenceEquals(localPlayer, player) &&
                    MovementObjectAlive(player) && MovementObjectAlive(transform) &&
                    ReferenceEquals(player.transform, transform) && transform.position.Equals(position) &&
                    ReferenceEquals(player.wgo, wgo) && (ReferenceEquals(wgo, null) ||
                        (MovementObjectAlive(wgo) && ReferenceEquals(wgo.components, components))) &&
                    ReferenceEquals(components?.character, character) &&
                    (ReferenceEquals(character, null) || (character.direction.Equals(capturedDirection) &&
                        character.movement_dir.Equals(capturedMovement) && character.anim_state == capturedAnimation));
            }
            if (!Current()) return false;
            // Healthy peers may receive this attempt even if another refuses.
            // Velocity sampling must not wait for all-peer send acceptance.
            lastMovementVelocitySamplePosition = position;
            lastMovementVelocitySampleTime = sampledAt;
            hasMovementVelocitySample = true;
            if (!transport.TrySendPlayerMovement(position, direction, moving, velocity,
                    true, Current, out PlayerMovementMessage sent) || !Current()) return false;
            if (sent != null)
            {
                lastSentAnimationState = sent.AnimationState;
                lastSentItemType = sent.ItemType;
            }
            nextMovementRetryAt = 0d;
            lastSentPosition = position;
            lastSentPositionSampleTime = sampledAt;
            hasSentPositionSample = true;
            lastSentIsMoving = moving;
            lastSentDirection = direction;
            return true;
        }
    }
}
