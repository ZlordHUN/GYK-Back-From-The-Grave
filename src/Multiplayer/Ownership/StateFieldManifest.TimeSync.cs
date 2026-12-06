namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateTimeSyncPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = TimeSyncMessagePayloadId,
                    PrimaryFile = "Network/Protocol/TimeSyncMessage.cs",
                    CaptureSiteToken = "private TimeSyncMessage(",
                    CodecSiteToken = "internal static byte[] Write(TimeSyncMessage message)",
                    MemberTypeName = "TimeSyncMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildTimeSyncMessageRules
                }
            };
        }

        private static StateFieldRule[] BuildTimeSyncMessageRules()
        {
            const string recordFile = "Network/Protocol/TimeSyncMessage.cs";
            const string sinkFile = "Multiplayer/Environment/NativeClockCatchUpTarget.cs";
            return Rules(
                TimeSyncWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "LobbyId = lobbyId;", "writer.Write(message.LobbyId);",
                    string.Empty, recordFile, recordFile, string.Empty),
                TimeSyncWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "HostSteamId = hostSteamId;", "writer.Write(message.HostSteamId);",
                    string.Empty, recordFile, recordFile, string.Empty),
                TimeSyncWire("SessionEpoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "SessionEpoch = sessionEpoch;", "writer.Write(message.SessionEpoch);",
                    string.Empty, recordFile, recordFile, string.Empty),
                TimeSyncWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "writer.Write(message.Sequence);",
                    string.Empty, recordFile, recordFile, string.Empty),
                TimeSyncClock("Day", "Day = day;", "writer.Write(message.Day);",
                    "set { RequireBound(); save.day = value; }", "save.day", recordFile, sinkFile),
                TimeSyncClock("TimeK", "TimeK = timeK;", "writer.Write(message.TimeK);",
                    "public void SetTime(float timeK) { RequireBound(); clock.SetTimeK(timeK); }",
                    "clock.SetTimeK", recordFile, sinkFile));
        }

        private static StateFieldRule TimeSyncWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.TimeSyncWireField, name,
                capture, codec, install, captureFile, codecFile, installFile);

        private static StateFieldRule TimeSyncClock(string name, string capture, string codec,
            string install, string sink, string recordFile, string sinkFile) =>
            Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.TimeSyncClockSink, sink,
                capture, codec, install, recordFile, recordFile, sinkFile);
    }
}
