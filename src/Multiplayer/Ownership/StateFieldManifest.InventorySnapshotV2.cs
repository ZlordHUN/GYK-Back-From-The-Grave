namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string InventorySnapshotCodecFile = "Multiplayer/Gameplay/InventorySnapshotV2Codec.cs";
        private const string InventorySnapshotManagerFile = "Multiplayer/Gameplay/InventorySync.cs";
        private const string InventorySnapshotCaptureFile = "Multiplayer/Gameplay/InventorySync.SnapshotCapture.cs";
        private const string InventorySnapshotSendFile = "Multiplayer/Gameplay/InventorySync.SnapshotSend.cs";
        private const string InventorySnapshotReceiveFile = "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs";

        private static PayloadDefinition[] CreateInventorySnapshotV2Payloads() => new[]
        {
            new PayloadDefinition
            {
                Id = InventorySnapshotPayloadId,
                PrimaryFile = InventorySnapshotCodecFile,
                CaptureSiteToken = "CaptureSnapshot(", CodecSiteToken = "TryEncode(",
                InstallSiteToken = "ApplySnapshot(",
                MemberTypeName = "InventorySnapshotV2Codec.Snapshot",
                RequiresMemberCoverage = true,
                RequiresScopedChildSplit = true,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.CharacterRecord,
                    StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                BuildRules = () => Rules(
                    InventoryRule("Version", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "Version = PayloadVersion", "writer.Write(snapshot.Version);"),
                    InventoryRule("OriginSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "OriginSteamId = GetLocalSteamId()", "writer.Write(snapshot.OriginSteamId);"),
                    InventoryRule("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "snapshot.Sequence = reservedSequence", "writer.Write(snapshot.Sequence);",
                        captureFile: InventorySnapshotSendFile),
                    InventoryRule("IsFull", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "IsFull = fullSnapshot", "writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);"),
                    InventoryRule("HasToolbar", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "snapshot.HasToolbar = false", "writer.Write(snapshot.HasToolbar ? (byte)1 : (byte)0);"),
                    InventoryRule("HasDrops", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "snapshot.HasDrops =", "writer.Write(snapshot.HasDrops ? (byte)1 : (byte)0);"),
                    InventoryRule("HasChanges", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.HasChanges =", string.Empty),
                    InventoryRule("ToolbarItems", StateOwnershipKind.Character, StateFieldLane.CharacterRecord,
                        true, StateFieldDisposition.ReadOnlySource, "ToolbarItems = new List<string>()", "WriteText(writer, snapshot.ToolbarItems[i]);",
                        condition: "HasToolbar"),
                    InventoryRule("WgoEntries", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.RecurseIntoChildren, "snapshot.WgoEntries.Add(entry)", "WriteWgoEntry(writer, snapshot.WgoEntries[i]);"),
                    InventoryRule("Drops", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.RecurseIntoChildren, "snapshot.Drops = CaptureDrops(isCurrent, captureProof)", "WriteDropEntry(writer, snapshot.Drops[i]);",
                        condition: "HasDrops"),
                    InventoryRule("ToolbarFingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.ToolbarFingerprint =", string.Empty),
                    InventoryRule("DropsFingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DropsFingerprint =", string.Empty),
                    InventoryRule("Fingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.Fingerprint =", string.Empty),
                    InventoryRule("DiagnosticEligibleWgoCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticEligibleWgoCount =", string.Empty),
                    InventoryRule("DiagnosticFullEntryCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticFullEntryCount++", string.Empty),
                    InventoryRule("DiagnosticExplicitDirtyCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticExplicitDirtyCount++", string.Empty),
                    InventoryRule("DiagnosticMissingBaselineCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticMissingBaselineCount++", string.Empty),
                    InventoryRule("DiagnosticFingerprintChangedCount", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticFingerprintChangedCount++", string.Empty),
                    InventoryRule("DiagnosticDirtyEntries", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticDirtyEntries =", string.Empty),
                    InventoryRule("DiagnosticDropsChange", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "snapshot.DiagnosticDropsChange =", string.Empty))
            },
            new PayloadDefinition
            {
                Id = InventoryWgoEntryPayloadId,
                PrimaryFile = InventorySnapshotCodecFile,
                CaptureSiteToken = "BuildWgoEntry(", CodecSiteToken = "WriteWgoEntry(",
                InstallSiteToken = "TryPrepareSnapshotItems(",
                MemberTypeName = "InventorySnapshotV2Codec.WgoEntry",
                RequiresMemberCoverage = true,
                RequiresScopedChildSplit = true,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign,
                    StateFieldLane.LocalDerived },
                BuildRules = () => Rules(
                    InventoryRule("Key", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "Key = BuildWgoKey(", string.Empty),
                    InventoryRule("IsLocalPlayerInventory", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "IsLocalPlayerInventory = isLocalPlayerInventory", "writer.Write(entry.IsLocalPlayerInventory ? (byte)1 : (byte)0);"),
                    InventoryRule("UniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.ReadOnlySource, "UniqueId = wgo.unique_id", "writer.Write(entry.UniqueId);"),
                    InventoryRule("ObjId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.ReadOnlySource, "ObjId = wgo.obj_id", "WriteText(writer, entry.ObjId);"),
                    InventoryRule("CustomTag", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.ReadOnlySource, "CustomTag = wgo.custom_tag", "WriteText(writer, entry.CustomTag);"),
                    InventoryRule("Position", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.ReadOnlySource, "Position = ToWireVector3", "WriteVector3(writer, entry.Position);"),
                    InventoryRule("ItemJson", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.RecurseIntoChildren, "ItemJson = SerializeCampaignChestAwareWgoRoot(", "WriteText(writer, entry.ItemJson);"),
                    InventoryRule("SecondaryItemJsons", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.RecurseIntoChildren, "SecondaryItemJsons = SerializeCampaignChestAwareWgoSecondary(", "WriteText(writer, entry.SecondaryItemJsons[i]);"),
                    InventoryRule("Fingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "entry.Fingerprint = BuildCheapWgoFingerprint", string.Empty))
            },
            new PayloadDefinition
            {
                Id = InventoryDropEntryPayloadId,
                PrimaryFile = InventorySnapshotCodecFile,
                CaptureSiteToken = "CaptureDrops(", CodecSiteToken = "WriteDropEntry(",
                InstallSiteToken = "ApplyDrops(",
                MemberTypeName = "InventorySnapshotV2Codec.DropEntry",
                RequiresMemberCoverage = true,
                RequiresScopedChildSplit = true,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign,
                    StateFieldLane.LocalDerived },
                BuildRules = () => Rules(
                    InventoryRule("NetId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        true, StateFieldDisposition.ConsumeAsFraming, "NetId = netId", "WriteText(writer, entry.NetId);"),
                    InventoryRule("ItemJson", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.RecurseIntoChildren, "string itemJson = SerializeItem(", "WriteText(writer, entry.ItemJson);"),
                    InventoryRule("Position", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.InstallAuthoritative, "Position = ToWireVector3", "WriteVector3(writer, entry.Position);", "ApplyDrops("),
                    InventoryRule("ZoneId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        true, StateFieldDisposition.InstallAuthoritative, "ZoneId = drop.zone_id", "WriteText(writer, entry.ZoneId);", "ApplyDrops("),
                    InventoryRule("Fingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        false, StateFieldDisposition.RecomputeLocally, "entry.Fingerprint = BuildDropFingerprint", string.Empty))
            }
        };

        private static StateFieldRule InventoryRule(
            string name,
            StateOwnershipKind owner,
            StateFieldLane lane,
            bool serialized,
            StateFieldDisposition disposition,
            string capture,
            string codec,
            string install = "",
            string condition = "Always",
            string captureFile = null)
        {
            return Rule(name, owner, lane, serialized, disposition,
                StateFieldAnchor.InventorySnapshotV2WireField, name,
                capture, codec, install,
                captureFile ?? InventorySnapshotCaptureFile,
                InventorySnapshotCodecFile,
                string.IsNullOrEmpty(install) ? string.Empty : InventorySnapshotManagerFile,
                condition);
        }
    }
}
