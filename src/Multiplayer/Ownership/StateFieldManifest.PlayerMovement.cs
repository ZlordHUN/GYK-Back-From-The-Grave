namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreatePlayerMovementPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerMovementMessagePayloadId,
                    PrimaryFile = "Network/Protocol/PlayerMovementMessage.cs",
                    CaptureSiteToken = "private PlayerMovementMessage(",
                    CodecSiteToken = "internal static byte[] Write(PlayerMovementMessage message)",
                    MemberTypeName = "PlayerMovementMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.SenderSessionRuntime,
                        StateFieldLane.LocalDerived
                    },
                    BuildRules = BuildPlayerMovementMessageRules
                }
            };
        }

        private static StateFieldRule[] BuildPlayerMovementMessageRules()
        {
            const string recordFile = "Network/Protocol/PlayerMovementMessage.cs";
            const string movementFile = "Network/Session/OnlineCoopManager.Movement.cs";
            const string animationFile = "Network/Session/OnlineCoopManager.Animation.cs";

            return Rules(
                MovementWire("LobbyId", "System.UInt64", "LobbyId = lobbyId;", "writer.Write(message.LobbyId);"),
                MovementWire("HostSteamId", "System.UInt64", "HostSteamId = hostSteamId;", "writer.Write(message.HostSteamId);"),
                MovementWire("SessionEpoch", "System.UInt64", "SessionEpoch = sessionEpoch;", "writer.Write(message.SessionEpoch);"),
                MovementWire("ActorSteamId", "System.UInt64", "ActorSteamId = actorSteamId;", "writer.Write(message.ActorSteamId);"),
                MovementWire("SenderNonce", "System.UInt64", "SenderNonce = senderNonce;", "writer.Write(message.SenderNonce);"),
                MovementWire("Sequence", "System.UInt32", "Sequence = sequence;", "writer.Write(message.Sequence);"),
                MovementWire("ActionSequence", "System.UInt32", "ActionSequence = actionSequence;", "writer.Write(message.ActionSequence);"),
                MovementWire("Opcode", "GraveyardKeeperCoop.Network.Op", "Opcode = opcode;", "new MsgWriter(message.Opcode, FrameBytes)"),
                MovementPose("Position", "UnityEngine.Vector3", "Position = position;", "writer.Write(message.Position);",
                    "peer.TargetPosition = sample.Position;", recordFile, movementFile),
                MovementPose("Direction", "UnityEngine.Vector2", "Direction = direction;", "writer.Write(message.Direction);",
                    "peer.Direction = sample.Direction;", recordFile, movementFile),
                MovementPose("IsMoving", "System.Boolean", "IsMoving = isMoving;", "writer.Write(message.IsMoving);",
                    "peer.Moving = sample.IsMoving;", recordFile, movementFile),
                MovementPose("Velocity", "UnityEngine.Vector2", "Velocity = velocity;", "writer.Write(message.Velocity);",
                    "peer.Velocity = sample.Velocity;", recordFile, movementFile),
                MovementPose("Timestamp", "System.Single", "Timestamp = timestamp;", "writer.Write(message.Timestamp);",
                    "ghost?.PushSnapshot(sample.Position, sample.Velocity, sample.Timestamp);", recordFile, movementFile),
                MovementPose("AnimationState", "System.Int32", "AnimationState = animationState;", "writer.Write(message.AnimationState);",
                    "peer.Animation = state;", recordFile, animationFile),
                MovementPose("ItemType", "System.Int32", "ItemType = itemType;", "writer.Write(message.ItemType);",
                    "peer.ItemType = item;", recordFile, animationFile),
                Rule("HasState", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                    StateFieldDisposition.RecomputeLocally, StateFieldAnchor.PlayerMovementWireField, "HasState",
                    "internal bool HasState => true;", string.Empty, string.Empty,
                    recordFile, string.Empty, string.Empty));
        }

        private static StateFieldRule MovementWire(string name, string type, string capture, string codec) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.PlayerMovementWireField, name,
                capture, codec, string.Empty, "Network/Protocol/PlayerMovementMessage.cs",
                "Network/Protocol/PlayerMovementMessage.cs", string.Empty);

        private static StateFieldRule MovementPose(string name, string type, string capture, string codec,
            string install, string captureFile, string installFile) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                StateFieldDisposition.InstallSenderSession, StateFieldAnchor.PlayerMovementWireField, name,
                capture, codec, install, captureFile, captureFile, installFile);
    }
}
