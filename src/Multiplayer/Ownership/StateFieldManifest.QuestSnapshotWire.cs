namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateQuestSnapshotWirePayloads()
        {
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            return new[]
            {
                new PayloadDefinition
                {
                    Id = QuestTaskSnapshotPayloadId,
                    PrimaryFile = codec,
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestTaskSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildQuestTaskSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = QuestNpcSnapshotPayloadId,
                    PrimaryFile = codec,
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestNpcSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildQuestNpcSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = QuestActiveSnapshotPayloadId,
                    PrimaryFile = codec,
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestActiveSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildQuestActiveSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = QuestSnapshotPayloadId,
                    PrimaryFile = codec,
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "QuestSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildQuestSnapshotRules
                }
            };
        }

        private static StateFieldRule[] BuildQuestTaskSnapshotRules()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return Rules(
                QuestSnapshotWire("Id", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));",
                    "WriteString(writer, task.Id);", "id = task.Id",
                    capture, codec, install),
                QuestSnapshotWire("State", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));",
                    "writer.Write((byte)task.State);", "state = (KnownNPC.TaskState.State)task.State",
                    capture, codec, install));
        }

        private static StateFieldRule[] BuildQuestNpcSnapshotRules()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return Rules(
                QuestSnapshotWire("NpcId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));",
                    "WriteString(writer, npc.NpcId);", "npc.npc_id = record.NpcId;",
                    capture, codec, install),
                QuestSnapshotWire("Tasks", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren,
                    "npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));",
                    "writer.Write((ushort)npc.Tasks.Count);", string.Empty,
                    capture, codec, string.Empty));
        }

        private static StateFieldRule[] BuildQuestActiveSnapshotRules()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return Rules(
                QuestSnapshotWire("QuestId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "WriteString(writer, quest.QuestId);",
                    "candidate.definition = definitions[i];",
                    capture, codec, install),
                QuestSnapshotWire("State", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "writer.Write(unchecked((byte)quest.State));",
                    "state = (QuestState.State)record.State",
                    capture, codec, install),
                QuestSnapshotWire("StartTime", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "writer.Write(quest.StartTime);", "start_time = record.StartTime",
                    capture, codec, install));
        }

        private static StateFieldRule[] BuildQuestSnapshotRules()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return Rules(
                QuestSnapshotWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;",
                    "writer.Write(snapshot.Sequence);", string.Empty,
                    codec, codec, string.Empty),
                QuestSnapshotWire("Npcs", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren,
                    "var npcs = new List<QuestNpcSnapshot>(npcItems.Length);",
                    "writer.Write((ushort)snapshot.Npcs.Count);", string.Empty,
                    capture, codec, string.Empty),
                QuestSnapshotWire("ActiveQuests", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren,
                    "var active = new List<QuestActiveSnapshot>(activeItems.Length);",
                    "writer.Write((ushort)snapshot.ActiveQuests.Count);", string.Empty,
                    capture, codec, string.Empty),
                QuestSnapshotWire("SucceededQuests", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "Unique(succeededItems)", "WriteStrings(writer, snapshot.SucceededQuests);",
                    "native.Succeeded.AddRange(succeeded);", capture, codec, install),
                QuestSnapshotWire("FailedQuests", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "Unique(failedItems)", "WriteStrings(writer, snapshot.FailedQuests);",
                    "native.Failed.AddRange(failed);", capture, codec, install),
                QuestSnapshotWire("ExecutedQuests", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "Unique(executedItems)", "WriteStrings(writer, snapshot.ExecutedQuests);",
                    "native.Executed.AddRange(executed);", capture, codec, install));
        }

        private static StateFieldRule QuestSnapshotWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.QuestSnapshotWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
