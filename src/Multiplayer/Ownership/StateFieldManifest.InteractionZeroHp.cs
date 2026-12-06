namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string InteractionZeroHpTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string InteractionZeroHpCodecFile = "Multiplayer/World/InteractionTerminalCodec.cs";

        // The InteractionZeroHp frame (opcode 100) is the opcode, a four-byte length and one terminal-operation
        // request that length counts: version, the session epoch, the operation id, the object's unique id and a
        // length-prefixed object id. Only a member writes it, only the host takes it, and the host judges it
        // (its own session, the sender's character, a replay ledger, a budget charged first, a target on its closed list and
        // reach) before it runs the object's zero-hit-point activity itself. Nothing in the request is installed:
        // the effect is the host's own action on its world, so every row is framing.
        private static PayloadDefinition[] CreateInteractionZeroHpPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = InteractionZeroHpFramePayloadId, PrimaryFile = InteractionZeroHpTransportFile,
                CaptureSiteToken = "public bool SendInteractionZeroHpToHost(",
                CodecSiteToken = "private void HandleInteractionZeroHpMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = BuildInteractionZeroHpRules
            }
        };

        private static StateFieldRule[] BuildInteractionZeroHpRules() => Rules(
            // ---- Frame header, written by a member only
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Opcode", 'F', "Always",
                "public bool SendInteractionZeroHpToHost(byte[] payload)", InteractionZeroHpTransportFile,
                "HandleInteractionZeroHpMessage(senderID, ref reader);", InteractionZeroHpTransportFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "PayloadLength", 'F', "Always",
                "public bool SendInteractionZeroHpToHost(byte[] payload)", InteractionZeroHpTransportFile,
                "InlineFrameCodecs.TryReadBoundedSyncPayload(", InteractionZeroHpTransportFile),
            // ---- The request, a notice the host judges
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.Version", 'F', "Always",
                "frame[offset++] = PayloadVersion;", InteractionZeroHpCodecFile,
                "payload[0] != PayloadVersion", InteractionZeroHpCodecFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.SessionEpoch", 'F', "Always",
                "WriteUInt64(frame, ref offset, sessionEpoch);", InteractionZeroHpCodecFile,
                "ulong parsedEpoch = ReadUInt64(payload, ref offset);", InteractionZeroHpCodecFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.OperationId", 'F', "Always",
                "WriteUInt64(frame, ref offset, operationId);", InteractionZeroHpCodecFile,
                "ulong parsedOperation = ReadUInt64(payload, ref offset);", InteractionZeroHpCodecFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.UniqueId", 'F', "Always",
                "WriteUInt64(frame, ref offset, unchecked((ulong)uniqueId));", InteractionZeroHpCodecFile,
                "unchecked((long)ReadUInt64(payload, ref offset));", InteractionZeroHpCodecFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.ObjectIdLength", 'F', "Always",
                "frame[offset++] = (byte)(objectIdBytes.Length & 0xFF);", InteractionZeroHpCodecFile,
                "payload[offset] | (payload[offset + 1] << 8);", InteractionZeroHpCodecFile),
            FrameLaneRule(StateFieldAnchor.InteractionZeroHpWireField, "Request.ObjectId", 'F', "Always",
                "objectIdBytes = StrictUtf8.GetBytes(objectId);", InteractionZeroHpCodecFile,
                "parsedObjectId = StrictUtf8.GetString(", InteractionZeroHpCodecFile));
    }
}
