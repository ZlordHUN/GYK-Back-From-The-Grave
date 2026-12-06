namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateWorldEntryLoadAttemptPayloads()
        {
            const string attemptFile = "Multiplayer/Session/WorldEntryLoadAttempt.cs";
            return new[]
            {
                new PayloadDefinition
                {
                    Id = WorldEntryLoadAttemptPayloadId,
                    PrimaryFile = attemptFile,
                    CaptureSiteToken = "private WorldEntryLoadAttempt(",
                    CodecSiteToken = "public static byte[] WriteStart(WorldEntryLoadAttempt attempt)",
                    MemberTypeName = "WorldEntryLoadAttempt",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildWorldEntryLoadAttemptRules
                }
            };
        }

        private static StateFieldRule[] BuildWorldEntryLoadAttemptRules()
        {
            const string attemptFile = "Multiplayer/Session/WorldEntryLoadAttempt.cs";
            const string codecFile = "Multiplayer/Session/WorldEntryLoadCodec.cs";
            return Rules(
                WorldEntryDescriptor("LobbyId", "LobbyId = lobbyId;", "writer.Write(attempt.LobbyId);", attemptFile, codecFile),
                WorldEntryDescriptor("HostSteamId", "HostSteamId = hostSteamId;", "writer.Write(attempt.HostSteamId);", attemptFile, codecFile),
                WorldEntryDescriptor("SessionEpoch", "SessionEpoch = epoch;", "writer.Write(attempt.SessionEpoch);", attemptFile, codecFile),
                WorldEntryDescriptor("WorldGenerationId", "WorldGenerationId = worldGenerationId;", "writer.Write(attempt.WorldGenerationId);", attemptFile, codecFile),
                WorldEntryDescriptor("LoadId", "LoadId = loadId;", "writer.Write(attempt.LoadId);", attemptFile, codecFile),
                WorldEntryDescriptor("IsNewGame", "IsNewGame = isNewGame;", "writer.Write((byte)(attempt.IsNewGame ? 1 : 0));", attemptFile, codecFile),
                WorldEntryDescriptor("SaveSlotName", "SaveSlotName = slot;", "StrictUtf8.GetBytes(attempt.SaveSlotName)", attemptFile, codecFile),
                WorldEntryDescriptor("Roster", "roster = Array.AsReadOnly(members);", "writer.Write(attempt.Roster[i]);", attemptFile, codecFile));
        }

        private static StateFieldRule WorldEntryDescriptor(
            string name, string capture, string codec, string attemptFile, string codecFile) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming,
                StateFieldAnchor.WorldEntryLoadAttemptWireField, name,
                capture, codec, string.Empty,
                attemptFile, codecFile, string.Empty, "Always");
    }
}
