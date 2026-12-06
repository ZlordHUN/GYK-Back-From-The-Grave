namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WeatherSyncTransportFile = "Network/Steam/SteamP2PManager.Weather.cs";
        private const string WeatherSyncReceiverFile = "Multiplayer/Environment/WeatherSync.cs";

        // The WeatherSync frame (opcode 22) is the opcode, a four-byte length and the weather
        // snapshot record that length counts. Only the host writes it, and a client takes it only
        // from the host its session is bound to, in a lobby it still belongs to; a host never
        // takes one. The record itself (version, session identity, sequence, shared weather
        // scalars and the matching-environment presentation) is governed by the weather snapshot
        // payloads; this frame row only says who may author it and who installs it.
        private static PayloadDefinition[] CreateWeatherSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WeatherSyncFramePayloadId, PrimaryFile = WeatherSyncTransportFile,
                CaptureSiteToken = "public bool BroadcastWeatherSync(",
                CodecSiteToken = "private void HandleWeatherSyncMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                BuildRules = BuildWeatherSyncRules
            }
        };

        private static StateFieldRule[] BuildWeatherSyncRules() => Rules(
            // ---- Frame header, written by the host only
            FrameLaneRule(StateFieldAnchor.WeatherSyncWireField, "Opcode", 'F', "Always",
                "using (var writer = new MsgWriter(Op.WeatherSync, payload.Length + 5))", WeatherSyncTransportFile,
                "if (reader.Op != Op.WeatherSync || receiver == null ||", WeatherSyncTransportFile),
            FrameLaneRule(StateFieldAnchor.WeatherSyncWireField, "PayloadLength", 'F', "Always",
                "writer.WriteBytes(payload);", WeatherSyncTransportFile,
                "int length = reader.ReadInt32();", WeatherSyncTransportFile),
            // ---- The weather record: authored by the host, installed by a client from the lobby owner only
            FrameLaneRule(StateFieldAnchor.WeatherSyncWireField, "Snapshot", 'H', "Always",
                "bool accepted = transport.BroadcastWeatherSync(payload, () =>", WeatherSyncReceiverFile,
                "byte[] payload = reader.ReadRawBytes(length);", WeatherSyncTransportFile,
                "if (!prepared.Apply(() =>", WeatherSyncReceiverFile));

        // One row builder for the S13f and S13h lane frames. F is framing, a selector or a member notice the
        // receiver only reads; H is a value the host authors and a client installs from the lobby owner; S
        // (S13h) is a value of the sender's own session that the receiver keeps under the sender's identity.
        // No lane frame built here has a member-authored value that an admitted peer installs, so there is
        // no P kind.
        private static StateFieldRule FrameLaneRule(StateFieldAnchor anchor, string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile,
            string install = "", string installFile = "")
        {
            if (kind == 'S')
                return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                    StateFieldDisposition.InstallSenderSession, anchor, name,
                    capture, codec, install, captureFile, codecFile, installFile, condition);
            if (kind == 'H')
                return Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.InstallAuthoritative, anchor, name,
                    capture, codec, install, captureFile, codecFile, installFile, condition);
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, anchor, name,
                capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);
        }
    }
}
