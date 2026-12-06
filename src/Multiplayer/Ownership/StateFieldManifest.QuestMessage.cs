namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateQuestMessageWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = QuestMessagePayloadId,
                    PrimaryFile = "Multiplayer/Progression/QuestMessageCodec.cs",
                    CaptureSiteToken = "internal QuestMessage(",
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.LocalDerived },
                    BuildRules = BuildQuestMessageRules
                },
                new PayloadDefinition
                {
                    Id = QuestEventPayloadId,
                    PrimaryFile = "Multiplayer/Progression/QuestEventCodec.cs",
                    CaptureSiteToken = "internal QuestEvent(",
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestEvent",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildQuestEventRules
                }
            };
        }

        private static StateFieldRule[] BuildQuestMessageRules()
        {
            const string file = "Multiplayer/Progression/QuestMessageCodec.cs";
            return Rules(
                QuestMessageWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "LobbyId = lobbyId;", "writer.Write(lobbyId);", string.Empty, file, file, string.Empty),
                QuestMessageWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "HostSteamId = hostId;", "writer.Write(hostId);", string.Empty, file, file, string.Empty),
                QuestMessageWire("Epoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "Epoch = epoch;", "writer.Write(epoch);", string.Empty, file, file, string.Empty),
                QuestMessageWire("ActorSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "ActorSteamId = actorId;", "writer.Write(actorId);", string.Empty, file, file, string.Empty),
                QuestMessageWire("Sequence", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    false, StateFieldDisposition.RecomputeLocally, string.Empty,
                    "sequence = snapshot.Sequence;", string.Empty, string.Empty, file, string.Empty, string.Empty),
                QuestMessageWire("Subtype", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    false, StateFieldDisposition.RecomputeLocally, string.Empty,
                    "subtype = questEvent.Subtype;", string.Empty, string.Empty, file, string.Empty, string.Empty),
                QuestMessageWire("payload", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "payload = (byte[])body.Clone();", "writer.Write(frozen);", string.Empty, file, file, string.Empty));
        }

        private static StateFieldRule[] BuildQuestEventRules()
        {
            const string codec = "Multiplayer/Progression/QuestEventCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.cs";
            return Rules(
                QuestMessageWire("Subtype", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "Subtype = subtype;", "writer.Write(subtype);", string.Empty, codec, codec, string.Empty),
                QuestMessageWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    true, StateFieldDisposition.ConsumeAsFraming, "Always",
                    "Sequence = sequence;", "writer.Write(sequence);", string.Empty, codec, codec, string.Empty),
                QuestMessageWire("Id", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    true, StateFieldDisposition.InstallAuthoritative, "Always",
                    "Id = id;", "WriteId(writer, encodedId);",
                    "currentQuests.Add(candidate);",
                    codec, codec, install),
                QuestMessageWire("TaskId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    true, StateFieldDisposition.InstallAuthoritative, "Subtype == 1",
                    "TaskId = taskId;",
                    "if (subtype == 1) { WriteId(writer, encodedTask); writer.Write((byte)taskState); }",
                    "npc.SetQuestState(taskId, state);", codec, codec, install),
                QuestMessageWire("TaskState", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    true, StateFieldDisposition.InstallAuthoritative, "Subtype == 1",
                    "TaskState = taskState;",
                    "if (subtype == 1) { WriteId(writer, encodedTask); writer.Write((byte)taskState); }",
                    "npc.SetQuestState(taskId, state);", codec, codec, install),
                QuestMessageWire("Succeeded", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    true, StateFieldDisposition.InstallAuthoritative, "Subtype == 5",
                    "Succeeded = succeeded;", "else if (subtype == 5) writer.Write(succeeded);",
                    "completed.Add(questId);", codec, codec, install));
        }

        private static StateFieldRule QuestMessageWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, bool serialized, StateFieldDisposition disposition,
            string condition, string capture, string codec, string install,
            string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, serialized, disposition, StateFieldAnchor.QuestMessageWireField,
                name, capture, codec, install, captureFile, codecFile, installFile, condition);
    }
}
