namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string CraftSnapshotFile = "Multiplayer/Gameplay/CraftSnapshotCodec.cs";
        private const string CraftRecordsFile = "Multiplayer/Gameplay/CraftSync.SnapshotRecords.cs";
        private const string CraftCaptureFile = "Multiplayer/Gameplay/CraftNativeCapture.cs";
        private const string CraftCodecFile = "Multiplayer/Gameplay/CraftSnapshotCodec.cs";
        private const string CraftApplyFile = "Multiplayer/Gameplay/CraftSync.cs";
        private const string CraftPrepareFile = "Multiplayer/Gameplay/CraftSync.Preparation.cs";

        private static PayloadDefinition[] CreateCraftSnapshotWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = CraftSnapshotPayloadId,
                    PrimaryFile = CraftSnapshotFile,
                    CaptureSiteToken = "internal CraftSnapshot(uint sequence, IList<CraftSync.CraftStateEntry> source)",
                    CodecSiteToken = "public static bool TryDecode(byte[] payload, out CraftSnapshot snapshot)",
                    MemberTypeName = "CraftSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedWorkstationProjection
                    },
                    BuildRules = BuildCraftSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = CraftStateEntryPayloadId,
                    PrimaryFile = CraftRecordsFile,
                    CaptureSiteToken = "internal class CraftStateEntry",
                    CodecSiteToken = string.Empty,
                    MemberTypeName = "CraftSync.CraftStateEntry",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedWorkstationProjection
                    },
                    BuildRules = BuildCraftStateEntryRules
                },
                new PayloadDefinition
                {
                    Id = CraftQueueEntryPayloadId,
                    PrimaryFile = CraftRecordsFile,
                    CaptureSiteToken = "internal class CraftQueueEntry",
                    CodecSiteToken = string.Empty,
                    MemberTypeName = "CraftSync.CraftQueueEntry",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.AdmittedWorkstationProjection },
                    BuildRules = BuildCraftQueueEntryRules
                }
            };
        }

        private static StateFieldRule[] BuildCraftSnapshotRules()
        {
            return Rules(
                CraftWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "writer.Write(frozen.Sequence);",
                    string.Empty, CraftSnapshotFile, CraftCodecFile, string.Empty),
                CraftWire("Entries", StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedWorkstationProjection,
                    StateFieldDisposition.RecurseIntoChildren, "entries = new CraftSync.CraftStateEntry[source.Count];",
                    "WriteEntry(writer, entries[i]);", string.Empty, CraftSnapshotFile, CraftCodecFile, string.Empty));
        }

        private static StateFieldRule[] BuildCraftStateEntryRules()
        {
            return Rules(
                CraftWire("UniqueId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "UniqueId = uniqueId,", "writer.Write(entry.UniqueId);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftWire("ObjId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "ObjId = objectId ?? \"\",", "writer.Write(entry.ObjId);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftWire("CustomTag", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "CustomTag = tag ?? \"\",", "writer.Write(entry.CustomTag);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftWire("PosX", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "PosX = position.x,", "writer.Write(entry.PosX);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftWire("PosY", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "PosY = position.y,", "writer.Write(entry.PosY);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftWire("PosZ", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "PosZ = position.z,", "writer.Write(entry.PosZ);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty),
                CraftProjection("Available", "Available = available,", "writer.Write(entry.Available);",
                    "available = entry.Available,"),
                CraftProjection("IsCrafting", "IsCrafting = wireCrafting,", "writer.Write(entry.IsCrafting);",
                    "is_crafting = entry.IsCrafting,"),
                CraftProjection("CurrentCraftId", "CurrentCraftId = wireCrafting ? currentCraftId ?? \"\" : \"\",",
                    "writer.Write(entry.CurrentCraftId);", "cur_craft_id = entry.CurrentCraftId,"),
                CraftProjection("CraftAmount", "CraftAmount = wireCrafting ? amount : 0,", "writer.Write(entry.CraftAmount);",
                    "craft_amount = entry.CraftAmount,"),
                CraftProjection("Progress", "Progress = progress,", "writer.Write(entry.Progress);",
                    "wgo.progress = Mathf.Clamp01(appliedProgress);", CraftApplyFile),
                CraftProjection("CurItemId", "CurItemId = currentItemValue == null ? \"\" : currentItemValue.Id ?? \"\",",
                    "writer.Write(entry.CurItemId);", "cur_item_id = entry.CurItemId,"),
                CraftProjection("CurItemDur", "CurItemDur = currentItemValue == null ? 0f : currentItemValue.Durability,",
                    "writer.Write(entry.CurItemDur);", "cur_item_dur = entry.CurItemDur,"),
                CraftProjection("DurItemId", "DurItemId = durabilityItemValue == null ? \"\" : durabilityItemValue.Id ?? \"\",",
                    "writer.Write(entry.DurItemId);", "dur_item_id = entry.DurItemId,"),
                CraftProjection("DurItemDur", "DurItemDur = durabilityItemValue == null ? 0f : durabilityItemValue.Durability,",
                    "writer.Write(entry.DurItemDur);", "dur_item_dur = entry.DurItemDur,"),
                CraftProjection("MultiqualityItemId", "MultiqualityItemId = qualityId ?? \"\",",
                    "writer.Write(entry.MultiqualityItemId);", "multiquality_item_id = entry.MultiqualityItemId,"),
                CraftProjection("HasMultiqualityResult", "HasMultiqualityResult = quality != null,",
                    "writer.Write(entry.HasMultiqualityResult);", "if (!entry.HasMultiqualityResult) return null;",
                    CraftApplyFile),
                CraftQualityProjection("MultiqualityResultValueItems", "MultiqualityResultValueItems = qualityItems,",
                    "writer.Write(entry.MultiqualityResultValueItems);", "result.value_items = entry.MultiqualityResultValueItems;"),
                CraftQualityProjection("MultiqualityResultValuePerks", "MultiqualityResultValuePerks = qualityPerks,",
                    "writer.Write(entry.MultiqualityResultValuePerks);", "result.value_perks = entry.MultiqualityResultValuePerks;"),
                CraftQualityProjection("MultiqualityResultValueDifficulty", "MultiqualityResultValueDifficulty = qualityDifficulty,",
                    "writer.Write(entry.MultiqualityResultValueDifficulty);", "result.value_difficulty = entry.MultiqualityResultValueDifficulty;"),
                CraftQualityProjection("MultiqualityResultQp1", "MultiqualityResultQp1 = qp1,",
                    "writer.Write(entry.MultiqualityResultQp1);", "result.qp_1 = entry.MultiqualityResultQp1;"),
                CraftQualityProjection("MultiqualityResultQp2", "MultiqualityResultQp2 = qp2,",
                    "writer.Write(entry.MultiqualityResultQp2);", "result.qp_2 = entry.MultiqualityResultQp2;"),
                CraftQualityProjection("MultiqualityResultQp3", "MultiqualityResultQp3 = qp3,",
                    "writer.Write(entry.MultiqualityResultQp3);", "result.qp_3 = entry.MultiqualityResultQp3;"),
                CraftProjection("LastCraftId", "LastCraftId = lastId ?? \"\",", "writer.Write(entry.LastCraftId);",
                    "last_craft_id = entry.LastCraftId,"),
                CraftProjection("LastCraftId2", "LastCraftId2 = lastId2 ?? \"\",", "writer.Write(entry.LastCraftId2);",
                    "last_craft_id_2 = entry.LastCraftId2,"),
                CraftProjection("CurLastCraftSlot", "CurLastCraftSlot = lastSlot,", "writer.Write(entry.CurLastCraftSlot);",
                    "cur_last_craft_slot = entry.CurLastCraftSlot,"),
                CraftProjection("IsGratitudeSpent", "IsGratitudeSpent = available && gratitudeSpent,",
                    "writer.Write(entry.IsGratitudeSpent);", "is_gratitude_points_spent_for_craft = entry.IsGratitudeSpent,"),
                CraftProjection("IsCurrentCraftGratitude", "IsCurrentCraftGratitude = currentGratitude,",
                    "writer.Write(entry.IsCurrentCraftGratitude);",
                    "wgo.is_current_craft_gratitude =\n                        entry.IsCurrentCraftGratitude;", CraftApplyFile),
                CraftRuntimeProjection("WorkerIsPaused", "WorkerIsPaused = paused,", "writer.Write(entry.WorkerIsPaused);",
                    "CraftNativeWorkerPause.TryWrite(craft, entry.WorkerIsPaused)"),
                CraftWire("OperationId", StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedWorkstationProjection,
                    StateFieldDisposition.InstallAdmittedWorkstationProjection,
                    "OperationId = published.IsCrafting ? JobOperationOf(", "writer.Write(entry.OperationId);",
                    "RememberRemoteJobOperation(prepared.Entry);", "Multiplayer/Gameplay/CraftSync.Capture.cs", CraftCodecFile,
                    CraftPrepareFile),
                CraftProjection("CurItemParamKeys", "CurItemParamKeys = bodyKeys,",
                    "writer.Write((ushort)entry.CurItemParamKeys.Count);", "RestoreBodyPartParameters(craft, entry, bodyPartHold)", CraftApplyFile),
                CraftWire("SpawnIncarnation", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "row.Entry.SpawnIncarnation = selection.CreationGeneration;",
                    "writer.Write(entry.SpawnIncarnation);", string.Empty, "Multiplayer/Gameplay/CraftSync.Baselines.cs",
                    CraftCodecFile, string.Empty),
                CraftProjection("CurItemParamValues", "CurItemParamValues = bodyValues",
                    "writer.Write(entry.CurItemParamValues[i]);", "RestoreBodyPartParameters(craft, entry, bodyPartHold)", CraftApplyFile),
                CraftWire("Queue", StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedWorkstationProjection,
                    StateFieldDisposition.RecurseIntoChildren, "Queue = wireQueue", "writer.Write((ushort)entry.Queue.Count);",
                    string.Empty, CraftCaptureFile, CraftCodecFile, string.Empty));
        }

        private static StateFieldRule[] BuildCraftQueueEntryRules()
        {
            return Rules(
                CraftProjection("Id", "Id = item.id ?? \"\",", "writer.Write(item.Id);", "id = entries[i].Id,",
                    CraftApplyFile),
                CraftProjection("N", "N = item.n,", "writer.Write(item.N);", "n = entries[i].N,", CraftApplyFile),
                CraftProjection("Infinite", "Infinite = item.infinite,", "writer.Write(item.Infinite);",
                    "infinite = entries[i].Infinite,", CraftApplyFile),
                CraftProjection("IsGratitudePointsCraft", "IsGratitudePointsCraft = item.is_gratitude_points_craft",
                    "writer.Write(item.IsGratitudePointsCraft);", "is_gratitude_points_craft = entries[i].IsGratitudePointsCraft",
                    CraftApplyFile));
        }

        private static StateFieldRule CraftProjection(string name, string capture, string codec, string install,
            string installFile = null, string serializationCondition = "")
        {
            return CraftWire(name, StateOwnershipKind.Campaign, StateFieldLane.AdmittedWorkstationProjection,
                StateFieldDisposition.InstallAdmittedWorkstationProjection, capture, codec, install,
                CraftCaptureFile, CraftCodecFile, installFile ?? CraftPrepareFile, serializationCondition);
        }

        private static StateFieldRule CraftQualityProjection(string name, string capture, string codec, string install)
        {
            return CraftProjection(name, capture, codec, install, CraftApplyFile, "HasMultiqualityResult");
        }

        private static StateFieldRule CraftRuntimeProjection(string name, string capture, string codec, string install)
        {
            return CraftWire(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedWorkstationProjection,
                StateFieldDisposition.InstallAdmittedWorkstationProjection, capture, codec, install,
                CraftCaptureFile, CraftCodecFile, CraftApplyFile);
        }

        private static StateFieldRule CraftWire(string name, StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, string capture, string codec, string install,
            string captureFile, string codecFile, string installFile, string serializationCondition = "")
        {
            return Rule(name, owner, lane, true, disposition, StateFieldAnchor.CraftSnapshotWireField, name,
                capture, codec, install, captureFile, codecFile, installFile, serializationCondition);
        }
    }
}
