namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string TavernSnapshotFile = "Multiplayer/Progression/TavernSnapshotState.cs";
        private const string TavernCodecFile = "Multiplayer/Progression/DLCSync.cs";

        private static PayloadDefinition[] CreateTavernSnapshotWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = TavernEngineSnapshotPayloadId,
                    PrimaryFile = TavernSnapshotFile,
                    CaptureSiteToken = "private TavernEngineSnapshot(uint sequence",
                    CodecSiteToken = "internal static bool TryRead(BinaryReader reader, out TavernEngineSnapshot snapshot)",
                    InstallSiteToken = "engine.visitors_temporarily_removed = snapshot.TemporarilyRemoved;",
                    MemberTypeName = "TavernEngineSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildRules = BuildTavernEngineSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = TavernLockEntryPayloadId,
                    PrimaryFile = TavernSnapshotFile,
                    CaptureSiteToken = "new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() }",
                    CodecSiteToken = "internal static bool TryRead(BinaryReader reader, out TavernEngineSnapshot snapshot)",
                    InstallSiteToken = "new PlayersTavernEngine.GDPointLock { num = locks[i].Number, locker_unique_id = locks[i].Owner }",
                    MemberTypeName = "TavernEngineSnapshot.LockEntry",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildTavernLockEntryRules
                }
            };
        }

        private static StateFieldRule[] BuildTavernEngineSnapshotRules()
        {
            const string file = TavernSnapshotFile;
            return Rules(
                TavernWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "bw.Write(sequence);",
                    string.Empty, file, TavernCodecFile, string.Empty),
                TavernWire("TemporarilyRemoved", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "TemporarilyRemoved = removed;",
                    "bw.Write(engine.visitors_temporarily_removed);",
                    "engine.visitors_temporarily_removed = snapshot.TemporarilyRemoved;",
                    file, TavernCodecFile, file),
                TavernWire("PointCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int PointCount => points.Length;",
                    "bw.Write((ushort)pointCount);", string.Empty, file, TavernCodecFile, string.Empty),
                TavernWire("VisitorCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int VisitorCount => visitors.Length;",
                    "bw.Write((ushort)visitorCount);", string.Empty, file, TavernCodecFile, string.Empty),
                TavernWire("LockCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "internal int LockCount => locks.Length;",
                    "bw.Write((ushort)lockCount);", string.Empty, file, TavernCodecFile, string.Empty),
                TavernWire("points", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "this.points = points;",
                    "bw.Write(availPoints[i]);", "Points.SetValue(engine, prepared.PointsList);",
                    file, TavernCodecFile, file),
                TavernWire("visitors", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "this.visitors = visitors;",
                    "bw.Write(visitorIds[i]);", "VisitorIds.SetValue(engine, prepared.VisitorList);",
                    file, TavernCodecFile, file),
                TavernWire("locks", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "this.locks = locks;",
                    "int lockCount = BoundedCount(engine.locks, MaxLockEntries, \"tavern locks\");",
                    string.Empty, file, TavernCodecFile, string.Empty));
        }

        private static StateFieldRule[] BuildTavernLockEntryRules()
        {
            const string file = TavernSnapshotFile;
            const string install = "new PlayersTavernEngine.GDPointLock { num = locks[i].Number, locker_unique_id = locks[i].Owner }";
            return Rules(
                TavernWire("Number", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() }",
                    "bw.Write(loc.num);", install, file, TavernCodecFile, file),
                TavernWire("Owner", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() }",
                    "bw.Write(loc.locker_unique_id);", install, file, TavernCodecFile, file));
        }

        private static StateFieldRule TavernWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.TavernSnapshotWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
