namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string NpcInteractionTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string NpcInteractionCodecFile = "Network/Protocol/InlineFrameCodecs.cs";
        private const string NpcInteractionRetentionFile = "Patches/Online/World/NpcInteractionSyncPatches.Retention.cs";

        // The NpcInteraction frame (opcode 75) is the opcode, the NPC's custom tag and object id, its world
        // position, then optionally the origin zone and, after the zone, the interaction owner's Steam id. A
        // player broadcasts it when its own character begins an interaction with an NPC; a client asks the host
        // for the donkey with the same bytes; the host relays an approved donkey interaction naming the client as
        // owner. Every receiver keeps the observation under the owner it names, but only after its admission policy
        // agrees that the owner is the sender or the sender is the current host. The values are session runtime
        // state the receiver plays back; nothing here is campaign state.
        private static PayloadDefinition[] CreateNpcInteractionPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = NpcInteractionFramePayloadId, PrimaryFile = NpcInteractionTransportFile,
                CaptureSiteToken = "public void SendNpcInteraction(",
                CodecSiteToken = "private void HandleNpcInteractionMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime },
                BuildRules = BuildNpcInteractionRules
            }
        };

        private static StateFieldRule[] BuildNpcInteractionRules() => Rules(
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "Opcode", 'F', "Always",
                "public void SendNpcInteraction(", NpcInteractionTransportFile,
                "HandleNpcInteractionMessage(senderID, ref reader);", NpcInteractionTransportFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "Tag", 'S', "Always",
                "w.Write(customTag ?? \"\");", NpcInteractionTransportFile,
                "TryReadString(ref reader, out string readTag)", NpcInteractionCodecFile,
                "retainedNpcObservations.TryReceive(", NpcInteractionRetentionFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "ObjectId", 'S', "Always",
                "w.Write(objId ?? \"\");", NpcInteractionTransportFile,
                "TryReadString(ref reader, out string readObj)", NpcInteractionCodecFile,
                "retainedNpcObservations.TryReceive(", NpcInteractionRetentionFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "Position", 'S', "Always",
                "w.Write(npcWorldPos);", NpcInteractionTransportFile,
                "TryReadFiniteVector3(ref reader, out Vector3 readPosition)", NpcInteractionCodecFile,
                "retainedNpcObservations.TryReceive(", NpcInteractionRetentionFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "OriginZone", 'S', "Always",
                "string originZoneId = \"\",", NpcInteractionTransportFile,
                "if (!TryReadString(ref reader, out zone)) return false;", NpcInteractionCodecFile,
                "retainedNpcObservations.TryReceive(", NpcInteractionRetentionFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionWireField, "Owner.SteamId", 'S', "Always",
                "w.Write(owner.m_SteamID);", NpcInteractionTransportFile,
                "ownerId = reader.ReadUInt64();", NpcInteractionCodecFile,
                "retainedNpcObservations.TryReceive(", NpcInteractionRetentionFile));
    }
}
