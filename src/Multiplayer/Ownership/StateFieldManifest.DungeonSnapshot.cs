namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateDungeonSnapshotWirePayloads()
        {
            const string codec = "Multiplayer/Progression/DungeonSnapshotCodec.cs";
            return new[]
            {
                new PayloadDefinition
                {
                    Id = DungeonObjectSnapshotPayloadId,
                    PrimaryFile = codec,
                    CaptureSiteToken = "new DungeonObjectSnapshot(item.name, item.local_position.x,",
                    CodecSiteToken = "public static bool TryEncode(",
                    InstallSiteToken = "native.name = item.Name;",
                    MemberTypeName = "DungeonObjectSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildDungeonObjectSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = DungeonFloorSnapshotPayloadId,
                    PrimaryFile = codec,
                    CaptureSiteToken = "new DungeonFloorSnapshot(row.is_empty, row.dungeon_preset_name,",
                    CodecSiteToken = "public static bool TryEncode(",
                    InstallSiteToken = "row.is_empty = floor.IsEmpty;",
                    MemberTypeName = "DungeonFloorSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildRules = BuildDungeonFloorSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = DungeonRegistrySnapshotPayloadId,
                    PrimaryFile = codec,
                    CaptureSiteToken = "Floors = new ReadOnlyCollection<DungeonFloorSnapshot>(floors);",
                    CodecSiteToken = "public static bool TryEncode(",
                    InstallSiteToken = "offer.Target.Save.dungeons = replacement;",
                    MemberTypeName = "DungeonRegistrySnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildRules = BuildDungeonRegistrySnapshotRules
                }
            };
        }

        private static StateFieldRule[] BuildDungeonObjectSnapshotRules()
        {
            const string state = "Multiplayer/Progression/DungeonRegistryState.cs";
            const string codec = "Multiplayer/Progression/DungeonSnapshotCodec.cs";
            return Rules(
                DungeonSnapshotWire("Name", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "item.name, item.local_position.x,",
                    "WriteName(writer, row.Name);", "native.name = item.Name;", state, codec, state),
                DungeonSnapshotWire("X", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "item.local_position.x,",
                    "writer.Write(row.X);", "native.local_position = new Vector2(item.X, item.Y);", state, codec, state),
                DungeonSnapshotWire("Y", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "item.local_position.y,",
                    "writer.Write(row.Y);", "native.local_position = new Vector2(item.X, item.Y);", state, codec, state),
                DungeonSnapshotWire("Type", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "(byte)item.type, alive",
                    "writer.Write(row.Type);", "native.type = (SavedDungeonObject.SavedDungeonObjectType)item.Type;", state, codec, state),
                DungeonSnapshotWire("MobAlive", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "(byte)item.type, alive",
                    "writer.Write(row.MobAlive ? (byte)1 : (byte)0);",
                    "native.mob_is_alive = item.MobAlive;", state, codec, state));
        }

        private static StateFieldRule[] BuildDungeonFloorSnapshotRules()
        {
            const string state = "Multiplayer/Progression/DungeonRegistryState.cs";
            const string codec = "Multiplayer/Progression/DungeonSnapshotCodec.cs";
            return Rules(
                DungeonSnapshotWire("IsEmpty", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "row.is_empty, row.dungeon_preset_name,",
                    "writer.Write(floor.IsEmpty ? (byte)1 : (byte)0);", "row.is_empty = floor.IsEmpty;", state, codec, state),
                DungeonSnapshotWire("PresetName", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "row.dungeon_preset_name,",
                    "WriteName(writer, floor.PresetName);", "row.dungeon_preset_name = floor.PresetName;", state, codec, state),
                DungeonSnapshotWire("Seed", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "row.seed, row.random_calls_count,",
                    "writer.Write(floor.Seed);", "row.seed = floor.Seed;", state, codec, state),
                DungeonSnapshotWire("RandomCallsCount", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "row.random_calls_count,",
                    "writer.Write(floor.RandomCallsCount);", "row.random_calls_count = floor.RandomCallsCount;", state, codec, state),
                DungeonSnapshotWire("IsCompleted", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "row.is_completed, objects);",
                    "writer.Write(floor.IsCompleted ? (byte)1 : (byte)0);", "row.is_completed = floor.IsCompleted;", state, codec, state),
                DungeonSnapshotWire("Count", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "public int Count => objects.Length;",
                    "writer.Write((ushort)floor.Count);", string.Empty, codec, codec, string.Empty),
                DungeonSnapshotWire("Objects", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "objects[index] = source[index];",
                    "var row = floor.GetObject(objectIndex);", string.Empty, codec, codec, string.Empty));
        }

        private static StateFieldRule[] BuildDungeonRegistrySnapshotRules()
        {
            const string codec = "Multiplayer/Progression/DungeonSnapshotCodec.cs";
            const string state = "Multiplayer/Progression/DungeonRegistryState.cs";
            const string sync = "Multiplayer/Progression/DungeonSync.cs";
            return Rules(
                DungeonSnapshotWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,",
                    "writer.Write(lobby);", string.Empty, sync, codec, string.Empty),
                DungeonSnapshotWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,",
                    "writer.Write(host);", string.Empty, sync, codec, string.Empty),
                DungeonSnapshotWire("Epoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,",
                    "writer.Write(epoch);", string.Empty, sync, codec, string.Empty),
                DungeonSnapshotWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "lastSentSequence + 1, capture.GlobalSeed, capture.SavedGlobalSeed,",
                    "writer.Write(sequence);", string.Empty, sync, codec, string.Empty),
                DungeonSnapshotWire("GlobalSeed", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "int globalSeed = save.dungeon_seed;",
                    "writer.Write(globalSeed);", "offer.Target.Save.dungeon_seed = offer.Snapshot.GlobalSeed;", state, codec, sync),
                DungeonSnapshotWire("SavedGlobalSeed", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "int savedGlobalSeed = (int)SeedField.GetValue(registry);",
                    "writer.Write(savedGlobalSeed);", "SeedField.SetValue(result, snapshot.SavedGlobalSeed);", state, codec, state),
                DungeonSnapshotWire("Count", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "public int Count => floors.Length;",
                    "writer.Write((ushort)frozen.Length);", string.Empty, codec, codec, string.Empty),
                DungeonSnapshotWire("Floors", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren,
                    "Floors = new ReadOnlyCollection<DungeonFloorSnapshot>(floors);",
                    "var floor = floors[floorIndex];", string.Empty, state, codec, string.Empty));
        }

        private static StateFieldRule DungeonSnapshotWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.DungeonSnapshotWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
