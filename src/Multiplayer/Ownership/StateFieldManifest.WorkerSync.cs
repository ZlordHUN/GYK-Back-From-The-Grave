namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WorkerSyncTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string WorkerSyncFile = "Multiplayer/World/WorkerSync.cs";

        // The WorkerSync frame (opcode 95) is the opcode, a four-byte length and the worker registry
        // record that length counts (the registry payloads govern the record). Only the host writes it,
        // after a worker is created or removed and on a timer; a client takes it only from the host its
        // session is bound to, still in the lobby, and a host never takes one. The length is checked
        // against the record's bounds before the bytes are allocated.
        private static PayloadDefinition[] CreateWorkerSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WorkerSyncFramePayloadId, PrimaryFile = WorkerSyncTransportFile,
                CaptureSiteToken = "public bool BroadcastWorkerSync(",
                CodecSiteToken = "private void HandleWorkerSyncMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                BuildRules = BuildWorkerSyncRules
            }
        };

        private static StateFieldRule[] BuildWorkerSyncRules() => Rules(
            // ---- Frame header, written by the host only
            FrameLaneRule(StateFieldAnchor.WorkerSyncWireField, "Opcode", 'F', "Always",
                "using (var writer = new MsgWriter(Op.WorkerSync, payload.Length + 5))", WorkerSyncTransportFile,
                "if (reader.Op != Op.WorkerSync || WorkerSync.Instance?.CanReceiveFrom(senderID) != true ||", WorkerSyncTransportFile),
            FrameLaneRule(StateFieldAnchor.WorkerSyncWireField, "PayloadLength", 'F', "Always",
                "payload.Length < WorkerRegistryCodec.HeaderBytes", WorkerSyncTransportFile,
                "if (length < WorkerRegistryCodec.HeaderBytes || length > WorkerRegistryCodec.MaxPayloadBytes ||", WorkerSyncTransportFile),
            // ---- The registry record: authored by the host, installed by a client from the lobby owner only
            FrameLaneRule(StateFieldAnchor.WorkerSyncWireField, "Registry", 'H', "Always",
                "if (SteamP2PManager.Instance?.BroadcastWorkerSync(payload) == true)", WorkerSyncFile,
                "OnWorkerSyncReceived?.Invoke(senderID, reader.ReadRawBytes(length));", WorkerSyncTransportFile,
                "save.workers = replacement;", WorkerSyncFile));
    }
}
