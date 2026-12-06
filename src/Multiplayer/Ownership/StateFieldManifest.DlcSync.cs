namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string DlcSyncFile = "Multiplayer/Progression/DLCSync.cs";
        private const string DlcSyncRefugeeFile = "Multiplayer/Progression/DLCSync.RefugeeReceiving.cs";
        private const string DlcSyncTavernFile = "Multiplayer/Progression/DLCSync.TavernReceiving.cs";

        // The DLCSync frame (opcode 97) is one byte of version, one byte of sub-type, the sender's
        // sequence and a per-sub-type body: the refugee camp (0) or the tavern engine (1). Only the host
        // writes it, and a client takes either body only from the host its session is bound to, with the
        // matching DLC option on and the DLC installed. The bodies are the refugee-camp and
        // tavern-engine snapshot payloads. Any other sub-type is logged and applies nothing.
        private static PayloadDefinition[] CreateDlcSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = DlcSyncFramePayloadId, PrimaryFile = DlcSyncFile,
                CaptureSiteToken = "internal const byte SubRefugeeCampSync = 0;",
                CodecSiteToken = "private void OnDLCSyncReceived(CSteamID senderID, byte[] payload)",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                BuildRules = BuildDlcSyncRules
            }
        };

        private static StateFieldRule[] BuildDlcSyncRules() => Rules(
            // ---- Frame header, every sub-type
            FrameLaneRule(StateFieldAnchor.DlcSyncWireField, "Version", 'F', "Always",
                "bw.Write(PayloadVersion);", DlcSyncFile,
                "TryReadPayloadWithSubtype(body, PayloadVersion, (reader, subType) =>", DlcSyncFile),
            FrameLaneRule(StateFieldAnchor.DlcSyncWireField, "SubType", 'F', "Always",
                "bw.Write(SubTavernEngineSync);", DlcSyncFile,
                "TryReadPayloadWithSubtype(body, PayloadVersion, (reader, subType) =>", DlcSyncFile),
            FrameLaneRule(StateFieldAnchor.DlcSyncWireField, "Sequence", 'F', "SubType == 0 || SubType == 1",
                "bw.Write(sequence);", DlcSyncFile,
                "uint sequence = payload.Length >= 6 ? BitConverter.ToUInt32(payload, 2) : 0U;", DlcSyncFile),
            // ---- 0: the host's refugee camp; a client installs it from the bound host only
            FrameLaneRule(StateFieldAnchor.DlcSyncWireField, "RefugeeCamp.Snapshot", 'H', "SubType == 0",
                "bw.Write(data.is_camp_living);", DlcSyncFile,
                "HandleRefugeeCampSync(reader, senderID);", DlcSyncFile,
                "if (!RefugeeSnapshotApplication.TryApply(scope.Data, snapshot, current, out string error))", DlcSyncRefugeeFile),
            // ---- 1: the host's tavern engine; a client installs it from the bound host only
            FrameLaneRule(StateFieldAnchor.DlcSyncWireField, "TavernEngine.Snapshot", 'H', "SubType == 1",
                "bw.Write(engine.visitors_temporarily_removed);", DlcSyncFile,
                "HandleTavernEngineSync(reader, senderID);", DlcSyncFile,
                "if (!TavernSnapshotApplication.TryApply(scope.Engine, snapshot, current, out string error))", DlcSyncTavernFile));
    }
}
