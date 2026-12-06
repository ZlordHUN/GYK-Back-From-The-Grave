namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string NpcCompleteTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string NpcCompleteCodecFile = "Network/Protocol/InlineFrameCodecs.cs";

        // The NpcInteractionComplete frame (opcode 107) is the opcode and the NPC's custom tag and object id: the
        // player whose character finished an NPC interaction tells everyone. A receiver ends the observation it
        // holds for that sender only when the tag and id match what it is observing. The tag and the id are keys the
        // receiver matches, never values it stores, so every row is framing.
        private static PayloadDefinition[] CreateNpcInteractionCompletePayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = NpcInteractionCompleteFramePayloadId, PrimaryFile = NpcCompleteTransportFile,
                CaptureSiteToken = "public void SendNpcInteractionComplete(",
                CodecSiteToken = "private void HandleNpcInteractionCompleteMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = BuildNpcInteractionCompleteRules
            }
        };

        private static StateFieldRule[] BuildNpcInteractionCompleteRules() => Rules(
            FrameLaneRule(StateFieldAnchor.NpcInteractionCompleteWireField, "Opcode", 'F', "Always",
                "public void SendNpcInteractionComplete(", NpcCompleteTransportFile,
                "HandleNpcInteractionCompleteMessage(senderID, ref reader);", NpcCompleteTransportFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionCompleteWireField, "Tag", 'F', "Always",
                "w.Write(customTag ?? \"\");", NpcCompleteTransportFile,
                "TryReadString(ref reader, out string readTag)", NpcCompleteCodecFile),
            FrameLaneRule(StateFieldAnchor.NpcInteractionCompleteWireField, "ObjectId", 'F', "Always",
                "w.Write(objId ?? \"\");", NpcCompleteTransportFile,
                "TryReadString(ref reader, out string readObj)", NpcCompleteCodecFile));
    }
}
