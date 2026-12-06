namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateWorldEntryReadyPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = WorldEntryReadyFramePayloadId,
                    PrimaryFile = "Multiplayer/Session/WorldEntryLoadCodec.cs",
                    CaptureSiteToken = "public static byte[] WriteReady(",
                    CodecSiteToken = "public static bool TryReadReady(",
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildWorldEntryReadyRules
                }
            };
        }

        private static StateFieldRule[] BuildWorldEntryReadyRules()
        {
            const string file = "Multiplayer/Session/WorldEntryLoadCodec.cs";
            return Rules(
                WorldEntryReadyField("Opcode", "Op.ReadyToPlay",
                    "new MsgWriter(Op.ReadyToPlay, ReadyBytes)", file),
                WorldEntryReadyField("Version", "Version", "writer.Write(Version);", file),
                WorldEntryReadyField("LobbyId", "attempt.LobbyId",
                    "writer.Write(attempt.LobbyId);", file),
                WorldEntryReadyField("HostSteamId", "attempt.HostSteamId",
                    "writer.Write(attempt.HostSteamId);", file),
                WorldEntryReadyField("SessionEpoch", "attempt.SessionEpoch",
                    "writer.Write(attempt.SessionEpoch);", file),
                WorldEntryReadyField("WorldGenerationId", "attempt.WorldGenerationId",
                    "writer.Write(attempt.WorldGenerationId);", file),
                WorldEntryReadyField("LoadId", "attempt.LoadId",
                    "writer.Write(attempt.LoadId);", file));
        }

        private static StateFieldRule WorldEntryReadyField(
            string name, string capture, string codec, string file) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.WorldEntryReadyWireField, name,
                capture, codec, string.Empty, file, file, string.Empty);
    }
}
