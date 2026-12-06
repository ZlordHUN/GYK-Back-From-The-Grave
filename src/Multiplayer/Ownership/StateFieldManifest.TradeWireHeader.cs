namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateTradeWireHeaderPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerTradeWireHeaderPayloadId,
                    PrimaryFile = "Multiplayer/Gameplay/PlayerTradeWireCodec.cs",
                    CaptureSiteToken = "internal PlayerTradeWireHeader(",
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "PlayerTradeWireHeader",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildTradeWireHeaderRules
                }
            };
        }

        private static StateFieldRule[] BuildTradeWireHeaderRules()
        {
            const string file = "Multiplayer/Gameplay/PlayerTradeWireCodec.cs";
            return Rules(
                TradeWireHeaderField("Phase", "Phase = phase;", "writer.Write(phase);", file),
                TradeWireHeaderField("FromHost", "FromHost = fromHost;",
                    "writer.Write(fromHost ? (byte)1 : (byte)0);", file),
                TradeWireHeaderField("LobbyId", "LobbyId = lobbyId;", "writer.Write(lobbyId);", file),
                TradeWireHeaderField("HostSteamId", "HostSteamId = hostSteamId;", "writer.Write(hostSteamId);", file),
                TradeWireHeaderField("Epoch", "Epoch = epoch;", "writer.Write(epoch);", file));
        }

        private static StateFieldRule TradeWireHeaderField(string name, string capture, string codec, string file) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.PlayerTradeWireHeaderWireField, name,
                capture, codec, string.Empty, file, file, string.Empty);
    }
}
