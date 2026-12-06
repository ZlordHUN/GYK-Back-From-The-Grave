namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string PlayerColorSyncFile = "Multiplayer/Players/PlayerIdentificationColorSync.cs";
        private const string PlayerColorCodecFile = "Multiplayer/Players/PlayerIdentificationColorProtocol.cs";
        private const string PlayerColorTransportFile = "Network/Steam/SteamP2PManager.cs";

        // The PlayerIdentificationColor frame (opcode 116) is the opcode and a body that begins with a kind
        // byte: 0 a member's stored palette claim (member to host), 1 the host's request that a member say
        // its claim again, and 2 the host's complete active assignment (a count and, for each character in
        // ascending Steam-id order, the Steam id and its palette index). The host keeps a claim only under
        // the sender's own Steam id and adopts it into the campaign record only while the hue is free and the
        // character has no record; a client takes the claim request and the assignment only from the lobby
        // owner. The assignment is a session projection plus the local character's stored hue; it is never a
        // persistence source on a client.
        // Choice not settled by the lane engine: the claim is an S row (held in the host's negotiation record
        // for the sender), not a P row, because the host decides whether it ever reaches the campaign record.
        private static PayloadDefinition[] CreatePlayerIdentificationColorPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = PlayerIdentificationColorFramePayloadId, PrimaryFile = PlayerColorSyncFile,
                CaptureSiteToken = "private void BroadcastAssignmentIfChanged(",
                CodecSiteToken = "public void HandleMessage(",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime, StateFieldLane.SharedCampaign
                },
                BuildRules = BuildPlayerIdentificationColorRules
            }
        };

        private static StateFieldRule[] BuildPlayerIdentificationColorRules() => Rules(
            // ---- Frame header, every message
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Opcode", 'F', "Always",
                "private void BroadcastAssignmentIfChanged(", PlayerColorSyncFile,
                "Multiplayer.PlayerIdentificationColorSync.Instance?.HandleMessage(", PlayerColorTransportFile),
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Kind", 'F', "Always",
                "body[0] = (byte)PlayerIdentificationMessageKind.Assignment;", PlayerColorCodecFile,
                "var kind = (PlayerIdentificationMessageKind)body[0];", PlayerColorSyncFile),
            // ---- 0: a member's stored claim, kept by the host under the sender's identity
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Claim.HasColor", 'S', "Kind == 0",
                "hasColor ? (byte)1 : (byte)0,", PlayerColorCodecFile,
                "hasColor = body[1] == 1;", PlayerColorCodecFile,
                "negotiation.HasClaim = hasColor;", PlayerColorSyncFile),
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Claim.ColorIndex", 'S', "Kind == 0",
                "(byte)(hasColor ? colorIndex : 0)", PlayerColorCodecFile,
                "colorIndex = body[2];", PlayerColorCodecFile,
                "negotiation.ClaimIndex = hasColor ? colorIndex : -1;", PlayerColorSyncFile),
            // ---- 2: the host's complete assignment, taken by a client from the lobby owner only
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Assignment.Count", 'F', "Kind == 2",
                "body[1] = (byte)sorted.Count;", PlayerColorCodecFile,
                "int count = body[1];", PlayerColorCodecFile),
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Assignment.SteamId", 'H', "Kind == 2",
                "WriteUInt64(body, ref position, entry.SteamId);", PlayerColorCodecFile,
                "ulong steamId = ReadUInt64(body, ref position);", PlayerColorCodecFile,
                "PlayerIdentificationColors.ReplaceAll(entries);", PlayerColorSyncFile),
            FrameLaneRule(StateFieldAnchor.PlayerIdentificationColorWireField, "Assignment.ColorIndex", 'H', "Kind == 2",
                "body[position++] = (byte)entry.ColorIndex;", PlayerColorCodecFile,
                "int colorIndex = body[position++];", PlayerColorCodecFile,
                "PlayerIdentificationColors.ReplaceAll(entries);", PlayerColorSyncFile));
    }
}
