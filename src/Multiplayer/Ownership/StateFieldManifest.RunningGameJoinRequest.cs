namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateRunningGameJoinRequestPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = RunningGameJoinRequestFramePayloadId,
                    PrimaryFile = "Network/Steam/RunningGameJoinCodec.cs",
                    CaptureSiteToken = "internal static byte[] WriteRequest(",
                    CodecSiteToken = "internal static bool TryReadRequest(",
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildRunningGameJoinRequestRules
                }
            };
        }

        private static StateFieldRule[] BuildRunningGameJoinRequestRules()
        {
            const string file = "Network/Steam/RunningGameJoinCodec.cs";
            return Rules(
                RunningGameJoinRequestField("Opcode", "Op.RunningGameJoinRequest",
                    "new MsgWriter(Op.RunningGameJoinRequest, RequestBytes)", file),
                RunningGameJoinRequestField("Version", "Version", "writer.Write(Version);", file),
                RunningGameJoinRequestField("LobbyId", "binding.LobbyId", "writer.Write(lobbyId);", file),
                RunningGameJoinRequestField("HostSteamId", "binding.HostSteamId", "writer.Write(hostSteamId);", file),
                RunningGameJoinRequestField("SessionEpoch", "binding.Epoch", "writer.Write(epoch);", file),
                RunningGameJoinRequestField("RequestId", "requestId", "writer.Write(requestId);", file),
                RunningGameJoinRequestField("ActorSteamId", "binding.LocalActorSteamId", "writer.Write(actorSteamId);", file));
        }

        private static StateFieldRule RunningGameJoinRequestField(
            string name, string capture, string codec, string file) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming,
                StateFieldAnchor.RunningGameJoinRequestWireField, name,
                capture, codec, string.Empty, file, file, string.Empty);
    }
}
