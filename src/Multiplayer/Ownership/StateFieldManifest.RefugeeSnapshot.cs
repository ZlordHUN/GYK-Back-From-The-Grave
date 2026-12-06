namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string RefugeeSnapshotFile = "Multiplayer/Progression/RefugeeSnapshotState.cs";
        private const string RefugeeCodecFile = "Multiplayer/Progression/DLCSync.cs";

        private static PayloadDefinition[] CreateRefugeeSnapshotWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = RefugeeCampSnapshotPayloadId,
                    PrimaryFile = RefugeeSnapshotFile,
                    CaptureSiteToken = "private RefugeeCampSnapshot(uint sequence",
                    CodecSiteToken = "internal static bool TryRead(BinaryReader reader, out RefugeeCampSnapshot snapshot)",
                    InstallSiteToken = "data.is_camp_living = snapshot.IsCampLiving;",
                    MemberTypeName = "RefugeeCampSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildRules = BuildRefugeeCampSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = RefugeeActiveEntryPayloadId,
                    PrimaryFile = RefugeeSnapshotFile,
                    CaptureSiteToken = "new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) }",
                    CodecSiteToken = "internal static bool TryRead(BinaryReader reader, out RefugeeCampSnapshot snapshot)",
                    InstallSiteToken = "idField.SetValue(row, entry.Id); homeField.SetValue(row, entry.Home);",
                    MemberTypeName = "RefugeeCampSnapshot.ActiveEntry",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildRefugeeActiveEntryRules
                },
                new PayloadDefinition
                {
                    Id = RefugeeInfoEntryPayloadId,
                    PrimaryFile = RefugeeSnapshotFile,
                    CaptureSiteToken = "new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) }",
                    CodecSiteToken = "internal static bool TryRead(BinaryReader reader, out RefugeeCampSnapshot snapshot)",
                    InstallSiteToken = "new RefugeeInfo(entry.Id, entry.Tag)",
                    MemberTypeName = "RefugeeCampSnapshot.InfoEntry",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildRefugeeInfoEntryRules
                }
            };
        }

        private static StateFieldRule[] BuildRefugeeCampSnapshotRules()
        {
            const string file = RefugeeSnapshotFile;
            return Rules(
                RefugeeWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "bw.Write(sequence);",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("IsCampLiving", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "IsCampLiving = living;", "bw.Write(data.is_camp_living);",
                    "data.is_camp_living = snapshot.IsCampLiving;", file, RefugeeCodecFile, file),
                RefugeeWire("CampWasStarted", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "CampWasStarted = started;", "bw.Write(data.camp_was_started_at_once);",
                    "data.camp_was_started_at_once = snapshot.CampWasStarted;", file, RefugeeCodecFile, file),
                RefugeeWire("ActiveCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int ActiveCount => active.Length;", "bw.Write((ushort)activeCount);",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("SpawnedCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int SpawnedCount => spawned.Length;", "bw.Write((ushort)spawnedCount);",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("QueuedCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int QueuedCount => queued.Length;", "bw.Write((ushort)toSpawnCount);",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("active", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "this.active = active;",
                    "int activeCount = BoundedCount(data.active_refugee_list, MaxRefugeeEntries, \"active refugees\");",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("spawned", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "this.spawned = spawned;",
                    "int spawnedCount = BoundedCount(data.refugee_already_spawned_list, MaxRefugeeEntries, \"spawned refugees\");",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("queued", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "this.queued = queued;",
                    "int toSpawnCount = BoundedCount(data.refugee_to_spawn_ordered_list, MaxRefugeeEntries, \"queued refugees\");",
                    string.Empty, file, RefugeeCodecFile, string.Empty),
                RefugeeWire("music", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "this.music = (RefugeeCampMusic)music;", "bw.Write((byte)data.camp_music);",
                    "data.camp_music = prepared.Data.camp_music;", file, RefugeeCodecFile, file),
                RefugeeWire("alarich", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "this.alarich = (RefugeeCampMusicAlarich)alarich;", "bw.Write((byte)data.camp_music_alarich);",
                    "data.camp_music_alarich = prepared.Data.camp_music_alarich;", file, RefugeeCodecFile, file));
        }

        private static StateFieldRule[] BuildRefugeeActiveEntryRules()
        {
            const string file = RefugeeSnapshotFile;
            return Rules(
                RefugeeWire("Id", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) }",
                    "bw.Write(refugee.unique_id);", "idField.SetValue(row, entry.Id);", file, RefugeeCodecFile, file),
                RefugeeWire("Home", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) }",
                    "WriteRefugeeString(bw, refugee.home_gd_point_tag);", "homeField.SetValue(row, entry.Home);", file, RefugeeCodecFile, file));
        }

        private static StateFieldRule[] BuildRefugeeInfoEntryRules()
        {
            const string file = RefugeeSnapshotFile;
            return Rules(
                RefugeeWire("Id", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) }",
                    "WriteRefugeeString(bw, info.obj_id);", "new RefugeeInfo(entry.Id, entry.Tag)", file, RefugeeCodecFile, file),
                RefugeeWire("Tag", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) }",
                    "WriteRefugeeString(bw, info.custom_tag);", "new RefugeeInfo(entry.Id, entry.Tag)", file, RefugeeCodecFile, file));
        }

        private static StateFieldRule RefugeeWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.RefugeeSnapshotWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
