namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WgoStateSyncTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string WgoStateSyncCodecFile = "Network/Protocol/InlineFrameCodecs.cs";
        private const string WgoStateSyncFile = "Multiplayer/World/WGOStateSync.cs";

        // The WGOStateSync frame (opcode 24) is the opcode and one length-prefixed envelope; the envelope
        // carries a whole snapshot or one begin, chunk or end step of a chunked transfer (its header
        // and bodies are the WgoEnvelope payloads, the snapshot and its entries the full-world WGO
        // payloads). Only the host writes it and a client takes it only from the host its session is
        // bound to, inside that session's lobby, host and epoch; the funnel declares the opcode
        // host-to-client, and a host never takes one. Members never author or relay a snapshot.
        private static PayloadDefinition[] CreateWgoStateSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WgoStateSyncFramePayloadId, PrimaryFile = WgoStateSyncFile,
                CaptureSiteToken = "private bool SendEnvelope(",
                CodecSiteToken = "private void OnWGOStateSyncReceivedFromSubscription(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                BuildRules = BuildWgoStateSyncRules
            }
        };

        private static StateFieldRule[] BuildWgoStateSyncRules() => Rules(
            // ---- Frame header
            FrameLaneRule(StateFieldAnchor.WgoStateSyncWireField, "Opcode", 'F', "Always",
                "=> BroadcastSyncPayload(Op.WGOStateSync, payload, except);", WgoStateSyncTransportFile,
                "=> HandleSyncPayload(senderID, ref reader, OnWGOStateSyncReceived);", WgoStateSyncTransportFile),
            FrameLaneRule(StateFieldAnchor.WgoStateSyncWireField, "PayloadLength", 'F', "Always",
                "=> BroadcastSyncPayload(Op.WGOStateSync, payload, except);", WgoStateSyncTransportFile,
                "if (!reader.TryReadBytes(int.MaxValue, out payload) || reader.Remaining != 0)", WgoStateSyncCodecFile),
            // ---- The envelope: authored by the host, installed by a client from the lobby owner only
            FrameLaneRule(StateFieldAnchor.WgoStateSyncWireField, "Envelope", 'H', "Always",
                "capture.Context.Transport.BroadcastWGOStateSyncReport(envelope, attempted, refused);", WgoStateSyncFile,
                "HandleEnvelope(senderID, payload, context, originLifetime);", WgoStateSyncFile,
                "StartApplySnapshot(snapshot, context, originLifetime, fullDigest);", WgoStateSyncFile));
    }
}
