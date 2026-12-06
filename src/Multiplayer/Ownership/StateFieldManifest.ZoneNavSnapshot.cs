namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string ZoneNavSnapshotFile = "Multiplayer/World/ZoneNavSnapshotCodec.cs";
        private const string ZoneNavStateFile = "Multiplayer/World/ZoneNavSnapshotState.cs";
        private const string ZoneNavProjectionFile = "Multiplayer/World/ZoneNavSnapshotProjection.cs";
        private const string ZoneNavSyncFile = "Multiplayer/World/ZoneNavSync.Snapshots.cs";

        private static PayloadDefinition[] CreateZoneNavSnapshotWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = ZoneNavSnapshotPayloadId,
                    PrimaryFile = ZoneNavSnapshotFile,
                    CaptureSiteToken = "internal ZoneNavSnapshot(uint sequence, IList<string> zones",
                    CodecSiteToken = "public static bool TryEncode(ZoneNavSnapshot snapshot",
                    InstallSiteToken = "native.Zones.AddRange(preparedZones);",
                    MemberTypeName = "ZoneNavSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign,
                        StateFieldLane.AdmittedNavigationSession, StateFieldLane.AdmittedNavigationProjection },
                    BuildRules = BuildZoneNavSnapshotRules
                },
                new PayloadDefinition
                {
                    Id = ZoneNavPointPayloadId,
                    PrimaryFile = ZoneNavSnapshotFile,
                    CaptureSiteToken = "public ZoneNavPointSnapshot(string tag, bool enabled)",
                    CodecSiteToken = "private static bool TryDecodeBody(uint sequence, byte[] raw",
                    InstallSiteToken = "target.GameObject.SetActive(target.Enabled);",
                    MemberTypeName = "ZoneNavPointSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildZoneNavPointRules
                },
                new PayloadDefinition
                {
                    Id = ZoneNavWorldZonePayloadId,
                    PrimaryFile = ZoneNavSnapshotFile,
                    CaptureSiteToken = "public ZoneNavWorldZoneSnapshot(string id, ulong layoutHash",
                    CodecSiteToken = "writer.Write(zone.Id); writer.Write(zone.LayoutHash);",
                    InstallSiteToken = "target.Collider.enabled = target.Enabled;",
                    MemberTypeName = "ZoneNavWorldZoneSnapshot",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedNavigationProjection },
                    BuildRules = BuildZoneNavWorldZoneRules
                }
            };
        }

        private static StateFieldRule[] BuildZoneNavSnapshotRules()
        {
            const string codec = ZoneNavSnapshotFile;
            const string capture = ZoneNavStateFile;
            const string install = ZoneNavProjectionFile;
            return Rules(
                ZoneNavWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "writer.Write(snapshot.Sequence);",
                    string.Empty, codec, codec, string.Empty),
                ZoneNavWire("KnownZones", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "zones = Zones.ToArray();",
                    "foreach (string zone in snapshot.KnownZones) writer.Write(zone);",
                    "native.Zones.AddRange(preparedZones);", capture, codec, install),
                ZoneNavWire("LayoutHash", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "LayoutHash = layoutHash;", "writer.Write(snapshot.LayoutHash);",
                    string.Empty, codec, codec, string.Empty),
                ZoneNavWire("Points", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "Points = new List<ZoneNavPointSnapshot>(points).AsReadOnly();",
                    "writer.Write((ushort)snapshot.Points.Count);", string.Empty, codec, codec, string.Empty),
                ZoneNavWire("TeleportLocked", StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationSession,
                    StateFieldDisposition.InstallAdmittedNavigationSession, "TeleportLocked = teleportLocked;",
                    "writer.Write(snapshot.TeleportLocked);", "playerData.SetParam(\"lock_tp\", incoming.TeleportLocked ? 1f : 0f);",
                    codec, codec, ZoneNavSyncFile),
                ZoneNavWire("TeleportLockParam", StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationSession,
                    StateFieldDisposition.InstallAdmittedNavigationSession, "TeleportLockParam = teleportLockParam;",
                    "writer.Write(snapshot.TeleportLockParam);", "playerData.SetParam(\"lock_tp_param\", (float)incoming.TeleportLockParam);",
                    codec, codec, ZoneNavSyncFile),
                ZoneNavWire("WorldZones", StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedNavigationProjection,
                    StateFieldDisposition.RecurseIntoChildren,
                    "WorldZones = worldZones == null ? null : new List<ZoneNavWorldZoneSnapshot>(worldZones).AsReadOnly();",
                    "writer.Write((ushort)snapshot.WorldZones.Count);", string.Empty, codec, codec, string.Empty));
        }

        private static StateFieldRule[] BuildZoneNavPointRules()
        {
            const string codec = ZoneNavSnapshotFile;
            return Rules(
                ZoneNavWire("Tag", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Tag = tag;", "fallbackWriter.Write(point.Tag);",
                    string.Empty, codec, codec, string.Empty),
                ZoneNavWire("Enabled", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "Enabled = enabled;", "fallbackWriter.Write(point.Enabled);",
                    "target.GameObject.SetActive(target.Enabled);", codec, codec, ZoneNavSyncFile));
        }

        private static StateFieldRule[] BuildZoneNavWorldZoneRules()
        {
            const string codec = ZoneNavSnapshotFile;
            const string install = ZoneNavSyncFile;
            return Rules(
                ZoneNavWire("Id", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Id = id;", "writer.Write(zone.Id);",
                    string.Empty, codec, codec, string.Empty),
                ZoneNavWire("LayoutHash", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "LayoutHash = layoutHash;", "writer.Write(zone.LayoutHash);",
                    string.Empty, codec, codec, string.Empty),
                ZoneNavWire("CachedColliders", StateOwnershipKind.Campaign, StateFieldLane.AdmittedNavigationProjection,
                    StateFieldDisposition.InstallAdmittedNavigationProjection,
                    "CachedColliders = cachedColliders == null ? null : new List<bool>(cachedColliders).AsReadOnly();",
                    "zone.CachedColliders[i]", "target.Collider.enabled = target.Enabled;", codec, codec, install),
                ZoneNavWire("RootColliders", StateOwnershipKind.Campaign, StateFieldLane.AdmittedNavigationProjection,
                    StateFieldDisposition.InstallAdmittedNavigationProjection,
                    "RootColliders = rootColliders == null ? null : new List<bool>(rootColliders).AsReadOnly();",
                    "zone.RootColliders[i - zone.CachedColliders.Count]", "target.Collider.enabled = target.Enabled;", codec, codec, install),
                ZoneNavWire("Members", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "Members = members == null ? null : new List<long>(members).AsReadOnly();",
                    "foreach (long member in zone.Members) writer.Write(member);",
                    "TryInstallWorldZoneMembership(projection.WorldZones, incoming.WorldZones)", codec, codec, install));
        }

        private static StateFieldRule ZoneNavWire(string name, StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, string capture, string codec, string install,
            string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.ZoneNavSnapshotWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
