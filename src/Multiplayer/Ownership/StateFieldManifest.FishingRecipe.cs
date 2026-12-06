namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateFishingRecipeUnlockPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = FishingRecipeUnlockMessagePayloadId,
                    PrimaryFile = "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs",
                    CaptureSiteToken = "private FishingRecipeUnlockMessage(ulong lobby, ulong host, ulong epoch, ulong actor, string fish, string craft)",
                    CodecSiteToken = "public static bool TryDecode(byte[] payload, out FishingRecipeUnlockMessage message)",
                    MemberTypeName = "FishingRecipeUnlockMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildFishingRecipeUnlockMessageRules
                }
            };
        }

        private static StateFieldRule[] BuildFishingRecipeUnlockMessageRules()
        {
            return Rules(
                FishingRecipeWire("LobbyId", "LobbyId = lobby;", "Number(lobby) + \"|\""),
                FishingRecipeWire("HostSteamId", "HostSteamId = host;", "Number(host) + \"|\""),
                FishingRecipeWire("Epoch", "Epoch = epoch;", "Number(epoch) + \"|\""),
                FishingRecipeWire("ActorSteamId", "ActorSteamId = actor;", "Number(actor) + \"|\""),
                FishingRecipeWire("FishId", "FishId = fish;", "fishId + \"|\""),
                FishingRecipeWire("CraftId", "CraftId = craft;", "craftId + \"|\""));
        }

        private static StateFieldRule FishingRecipeWire(string name, string capture, string codec) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.FishingRecipeUnlockWireField, name,
                capture, codec, string.Empty, "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs",
                "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs", string.Empty);
    }
}
