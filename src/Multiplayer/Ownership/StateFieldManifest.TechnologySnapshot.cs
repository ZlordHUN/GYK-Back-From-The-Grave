namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateTechnologySnapshotPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = TechnologySnapshotPayloadId,
                    PrimaryFile = "Multiplayer/Progression/TechSnapshotCodec.cs",
                    CaptureSiteToken = "internal TechSnapshot(",
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "TechSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildTechnologySnapshotRules
                }
            };
        }

        private static StateFieldRule[] BuildTechnologySnapshotRules()
        {
            const string codecFile = "Multiplayer/Progression/TechSnapshotCodec.cs";
            const string stateFile = "Multiplayer/Progression/TechSnapshotState.cs";
            return Rules(
                TechnologySnapshotWire("LobbyId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "LobbyId = lobby;", "WriteUInt64(candidate, ref offset, lobby);", string.Empty,
                    codecFile, codecFile, string.Empty),
                TechnologySnapshotWire("HostSteamId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "HostSteamId = host;", "WriteUInt64(candidate, ref offset, host);", string.Empty,
                    codecFile, codecFile, string.Empty),
                TechnologySnapshotWire("Epoch", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "Epoch = epoch;", "WriteUInt64(candidate, ref offset, epoch);", string.Empty,
                    codecFile, codecFile, string.Empty),
                TechnologySnapshotWire("Sequence", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "Sequence = sequence;", "WriteUInt64(candidate, ref offset, sequence);", string.Empty,
                    codecFile, codecFile, string.Empty),
                TechnologySnapshotWire("UnlockedTechs", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.unlocked_techs,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.unlocked_techs = replacements[TechSnapshotCodec.UnlockedTechs];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("UnlockedCrafts", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.unlocked_crafts,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.unlocked_crafts = replacements[TechSnapshotCodec.UnlockedCrafts];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("LockedCrafts", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.locked_crafts,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.locked_crafts = replacements[TechSnapshotCodec.LockedCrafts];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("UnlockedWorks", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.unlocked_works,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.unlocked_works = replacements[TechSnapshotCodec.UnlockedWorks];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("UnlockedPhrases", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.unlocked_phrases,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.unlocked_phrases = replacements[TechSnapshotCodec.UnlockedPhrases];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("UnlockedPerks", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.unlocked_perks,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.unlocked_perks = replacements[TechSnapshotCodec.UnlockedPerks];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("BlacklistedPhrases", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.black_list_of_phrases,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.black_list_of_phrases = replacements[TechSnapshotCodec.BlacklistedPhrases];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("CompletedOneTimeCrafts", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.completed_one_time_crafts,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.completed_one_time_crafts = replacements[TechSnapshotCodec.CompletedOneTimeCrafts];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("RevealedTechs", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.revealed_techs,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.revealed_techs = replacements[TechSnapshotCodec.RevealedTechs];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("VisibleTechs", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.visible_techs,", "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                    "save.visible_techs = replacements[TechSnapshotCodec.VisibleTechs];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("GameLogicTimers", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "List<LogicData> logics = LogicsField.GetValue(gameLogics) as List<LogicData>;",
                    "WriteTimers(candidate, ref offset, frozenTimers);",
                    "NextExecutionField.SetValue(write.Row, write.NextExecutionTime);",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("GameLogicBlacklist", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "BlacklistField.GetValue(gameLogics) as List<string>",
                    "WriteStrings(candidate, ref offset, frozenLists[GameLogicBlacklist]);",
                    "blacklist = replacements[TechSnapshotCodec.GameLogicBlacklist];",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("GlobalCraftControl", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "save.has_global_craft_control",
                    "candidate[offset++] = globalCraftControl.Value",
                    "save.has_global_craft_control = flag.Value;",
                    stateFile, codecFile, stateFile),
                TechnologySnapshotWire("UnlockedTechBranches", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "List<int> sourceBranches = save.unlocked_tech_branches;",
                    "uint value = unchecked((uint)frozenBranches[index]);",
                    "save.unlocked_tech_branches = replacementBranches;",
                    stateFile, codecFile, stateFile));
        }

        private static StateFieldRule TechnologySnapshotWire(
            string name, StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile)
        {
            return Rule(name, owner, lane, true, disposition,
                StateFieldAnchor.TechnologySnapshotWireField, name,
                capture, codec, install, captureFile, codecFile, installFile);
        }
    }
}
