using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Immutable movement sample. Scope and actor IDs are claims, not proof:
    /// the receiving transport must authenticate their physical sender and lifetime.
    /// </summary>
    internal sealed class PlayerMovementMessage
    {
        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong ActorSteamId { get; }
        internal ulong SenderNonce { get; }
        internal uint Sequence { get; }
        internal Vector3 Position { get; }
        internal Vector2 Direction { get; }
        internal bool IsMoving { get; }
        internal Vector2 Velocity { get; }
        internal float Timestamp { get; }
        internal uint ActionSequence { get; }
        internal int AnimationState { get; }
        internal int ItemType { get; }
        internal Op Opcode { get; }
        internal bool HasState => true; // Every v2 opcode carries a complete semantic snapshot.

        internal static bool EnsureRecordTypeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.PlayerMovementMessagePayloadId,
                typeof(PlayerMovementMessage));

        private PlayerMovementMessage(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong actorSteamId, ulong senderNonce, uint sequence, Vector3 position, Vector2 direction,
            bool isMoving, Vector2 velocity, float timestamp, uint actionSequence,
            int animationState, int itemType, Op opcode)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            ActorSteamId = actorSteamId;
            SenderNonce = senderNonce;
            Sequence = sequence;
            Position = position;
            Direction = direction;
            IsMoving = isMoving;
            Velocity = velocity;
            Timestamp = timestamp;
            ActionSequence = actionSequence;
            AnimationState = animationState;
            ItemType = itemType;
            Opcode = opcode;
        }

        internal static bool TryCreate(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong actorSteamId, ulong senderNonce, uint sequence, Vector3 position, Vector2 direction,
            bool isMoving, Vector2 velocity, float timestamp, uint actionSequence,
            int animationState, int itemType, Op opcode,
            out PlayerMovementMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || lobbyId == 0 || hostSteamId == 0 || sessionEpoch == 0 || actorSteamId == 0 || senderNonce == 0 || sequence == 0 ||
                !Finite(position.x) || !Finite(position.y) || !Finite(position.z) ||
                !Finite(direction.x) || !Finite(direction.y) || !Finite(velocity.x) || !Finite(velocity.y) ||
                !Finite(timestamp) || timestamp < 0f || actionSequence == 0 || actionSequence > sequence ||
                !IsValidPose(animationState, itemType) || !IsOpcode(opcode))
                return false;

            message = new PlayerMovementMessage(lobbyId, hostSteamId, sessionEpoch, actorSteamId, senderNonce,
                sequence, position, direction, isMoving, velocity, timestamp, actionSequence,
                animationState, itemType, opcode);
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsOpcode(Op opcode) => opcode == Op.PlayerPosition ||
            opcode == Op.PlayerState || opcode == Op.PlayerAnimation;

        // Exact native enums, including story Disabled and valid Tool/None.
        // Sparse ItemType values must not become an arbitrary numeric range.
        internal static bool IsValidPose(int animationState, int itemType) =>
            IsAnimationState(animationState) && IsItemType(itemType);
        internal static bool IsAnimationState(int state) => (state >= -1 && state <= 6) || state == 999;
        internal static bool IsItemType(int type)
        {
            switch (type)
            {
                case -1: case 0: case 1: case 2: case 3: case 4: case 5: case 6:
                case 9: case 10: case 11: case 12: case 13: case 20: case 31:
                case 50: case 60: case 61: case 101: case 102: case 103:
                case 200: case 201: case 202: case 203: case 204: case 205: case 206:
                case 210: case 220: case 230: case 250: case 270: case 271: case 280:
                case 300: case 400: case 10101: case 10102: case 10103: case 100000:
                    return true;
                default: return false;
            }
        }
    }

    /// <summary>
    /// Fixed movement/action envelope. All three opcodes share a complete body,
    /// scope, packet order and monotonic semantic action identity.
    /// Floats are checked, never normalized or reconstructed from optional tails.
    /// </summary>
    internal static class PlayerMovementCodec
    {
        internal const byte Version = 2;
        internal const int BodyBytes = 90;
        internal const int FrameBytes = BodyBytes + 1;

        internal static byte[] Write(PlayerMovementMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage()) return null;
            using (var writer = new MsgWriter(message.Opcode, FrameBytes))
            {
                writer.Write(Version);
                writer.Write(message.LobbyId);
                writer.Write(message.HostSteamId);
                writer.Write(message.SessionEpoch);
                writer.Write(message.ActorSteamId);
                writer.Write(message.SenderNonce);
                writer.Write(message.Sequence);
                writer.Write(message.Position);
                writer.Write(message.Direction);
                writer.Write(message.IsMoving);
                writer.Write(message.Velocity);
                writer.Write(message.Timestamp);
                writer.Write(message.ActionSequence);
                writer.Write(message.AnimationState);
                writer.Write(message.ItemType);
                return writer.ToArray();
            }
        }

        internal static bool TryRead(ref MsgReader reader, out PlayerMovementMessage message)
        {
            message = null;
            try
            {
                if (!PlayerMovementMessage.EnsureRecordTypeCoverage() ||
                    !PlayerMovementMessage.IsOpcode(reader.Op) ||
                    reader.Remaining != BodyBytes || reader.ReadByte() != Version)
                    return false;
                ulong lobbyId = reader.ReadUInt64();
                ulong hostSteamId = reader.ReadUInt64();
                ulong sessionEpoch = reader.ReadUInt64();
                ulong actorSteamId = reader.ReadUInt64();
                ulong senderNonce = reader.ReadUInt64();
                uint sequence = reader.ReadUInt32();
                Vector3 position = reader.ReadVector3();
                Vector2 direction = reader.ReadVector2();
                byte moving = reader.ReadByte();
                if (moving > 1) return false;
                Vector2 velocity = reader.ReadVector2();
                float timestamp = reader.ReadFloat();
                uint actionSequence = reader.ReadUInt32();
                int animationState = reader.ReadInt32();
                int itemType = reader.ReadInt32();
                return reader.Remaining == 0 && PlayerMovementMessage.TryCreate(lobbyId, hostSteamId,
                    sessionEpoch, actorSteamId, senderNonce, sequence, position, direction, moving == 1,
                    velocity, timestamp, actionSequence, animationState, itemType, reader.Op, out message);
            }
            catch (Exception) { message = null; return false; }
        }
    }

    /// <summary>
    /// One caller-owned application sequence domain. All movement/action opcodes use
    /// each authenticated actor incarnation's same receive floor. Capacity never
    /// evicts a replay guard; the transport proves the nonce is current first.
    /// </summary>
    internal sealed class PlayerMovementSequenceState
    {
        internal const int MaxActors = 1024; // Historical (actor, sender nonce) pairs, not lobby capacity.
        private uint nextSend = 1;
        private bool sendExhausted;
        private object lastActionIntent;
        private int lastAnimationState, lastItemType;
        private uint lastActionSequence;
        private readonly Dictionary<ActorIncarnation, AcceptedState> accepted = new Dictionary<ActorIncarnation, AcceptedState>();
        internal uint NextSend => nextSend;
        /// <summary>Action sequence of the latest reserved send, or zero before any action.</summary>
        internal uint CurrentActionSequence => lastActionSequence;

        private struct ActorIncarnation : IEquatable<ActorIncarnation>
        {
            private readonly ulong actor, nonce;
            internal ActorIncarnation(ulong actor, ulong nonce) { this.actor = actor; this.nonce = nonce; }
            public bool Equals(ActorIncarnation other) => actor == other.actor && nonce == other.nonce;
            public override bool Equals(object value) => value is ActorIncarnation other && Equals(other);
            public override int GetHashCode() { unchecked { return (actor.GetHashCode() * 397) ^ nonce.GetHashCode(); } }
        }

        private struct AcceptedState
        {
            internal uint Sequence, ActionSequence;
            internal int AnimationState, ItemType;
            internal bool HasAction;
        }

        internal bool TryReserveSend(out uint sequence)
        {
            sequence = 0;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || sendExhausted) return false;
            sequence = nextSend;
            if (nextSend == uint.MaxValue) sendExhausted = true;
            else nextSend++;
            return true;
        }

        internal bool TryReserveSend(object actionIntent, int animationState, int itemType,
            out uint sequence, out uint actionSequence)
        {
            sequence = actionSequence = 0;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || actionIntent == null ||
                !PlayerMovementMessage.IsValidPose(animationState, itemType) ||
                !TryReserveSend(out sequence)) return false;
            if (!ReferenceEquals(lastActionIntent, actionIntent) || lastAnimationState != animationState ||
                lastItemType != itemType || lastActionSequence == 0)
            {
                lastActionIntent = actionIntent;
                lastAnimationState = animationState;
                lastItemType = itemType;
                lastActionSequence = sequence;
            }
            actionSequence = lastActionSequence;
            return true;
        }

        internal bool TryAccept(PlayerMovementMessage message)
        {
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || message == null) return false;
            var key = new ActorIncarnation(message.ActorSteamId, message.SenderNonce);
            if (accepted.TryGetValue(key, out AcceptedState previous))
            {
                if (message.Sequence <= previous.Sequence || (previous.HasAction &&
                    (message.ActionSequence < previous.ActionSequence ||
                        (message.ActionSequence == previous.ActionSequence &&
                            (message.AnimationState != previous.AnimationState || message.ItemType != previous.ItemType)))))
                    return false;
            }
            else if (accepted.Count >= MaxActors) return false;
            accepted[key] = new AcceptedState { Sequence = message.Sequence, ActionSequence = message.ActionSequence,
                AnimationState = message.AnimationState, ItemType = message.ItemType, HasAction = true };
            return true;
        }

        internal bool TryAccept(ulong actorSteamId, ulong senderNonce, uint sequence)
        {
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() ||
                actorSteamId == 0 || senderNonce == 0 || sequence == 0) return false;
            var key = new ActorIncarnation(actorSteamId, senderNonce);
            if (accepted.TryGetValue(key, out AcceptedState previous))
            {
                if (sequence <= previous.Sequence) return false;
            }
            else if (accepted.Count >= MaxActors) return false;
            previous.Sequence = sequence;
            accepted[key] = previous;
            return true;
        }

        internal bool IsLatest(ulong actorSteamId, ulong senderNonce, uint sequence) =>
            PlayerMovementMessage.EnsureRecordTypeCoverage() && actorSteamId != 0 && senderNonce != 0 && sequence != 0 &&
            accepted.TryGetValue(new ActorIncarnation(actorSteamId, senderNonce), out AcceptedState current) && current.Sequence == sequence;

        /// <summary>
        /// Reads the receive floor of one authenticated actor incarnation without
        /// changing it. A lane that travels beside the movement stream can use it
        /// to say where in that stream its own sample belongs.
        /// <paramref name="actionSequence"/> is zero while the incarnation has only
        /// accepted sequence-only frames and therefore no action identity yet.
        /// An unknown incarnation answers false: this never certifies admission.
        /// </summary>
        internal bool TryGetAccepted(ulong actorSteamId, ulong senderNonce, out uint sequence, out uint actionSequence)
        {
            sequence = actionSequence = 0;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || actorSteamId == 0 || senderNonce == 0 ||
                !accepted.TryGetValue(new ActorIncarnation(actorSteamId, senderNonce), out AcceptedState current))
                return false;
            sequence = current.Sequence;
            actionSequence = current.HasAction ? current.ActionSequence : 0;
            return true;
        }
    }
}
