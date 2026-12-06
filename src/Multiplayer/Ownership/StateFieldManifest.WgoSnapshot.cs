using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WgoSnapshotWireFile = "Multiplayer/World/WGOStateSync.cs";

        private static PayloadDefinition[] CreateWgoSnapshotPayloads()
        {
            return new[]
            {
                WgoPayload(WgoSnapshotPayloadId, "WGOStateSync.WgoStateSnapshot",
                    new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildWgoSnapshotRules, requiresScopedChildSplit: true),
                WgoPayload(WgoEntryPayloadId, "WGOStateSync.WgoStateEntry",
                    new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign, StateFieldLane.LocalDerived },
                    BuildWgoEntryRules, requiresScopedChildSplit: true),
                WgoPayload(WgoEnvelopeHeaderPayloadId, "WGOStateSync.WgoEnvelopeHeader",
                    new[] { StateFieldLane.Envelope }, BuildWgoEnvelopeHeaderRules),
                WgoPayload(WgoSnapshotEnvelopePayloadId, "WGOStateSync.WgoSnapshotEnvelopeBody",
                    new[] { StateFieldLane.Envelope }, BuildWgoSnapshotEnvelopeRules),
                WgoPayload(WgoBeginEnvelopePayloadId, "WGOStateSync.WgoBeginEnvelopeBody",
                    new[] { StateFieldLane.Envelope }, BuildWgoBeginEnvelopeRules),
                WgoPayload(WgoChunkEnvelopePayloadId, "WGOStateSync.WgoChunkEnvelopeBody",
                    new[] { StateFieldLane.Envelope }, BuildWgoChunkEnvelopeRules),
                WgoPayload(WgoEndEnvelopePayloadId, "WGOStateSync.WgoEndEnvelopeBody",
                    new[] { StateFieldLane.Envelope }, BuildWgoEndEnvelopeRules)
            };
        }

        private static PayloadDefinition WgoPayload(string id, string memberType,
            StateFieldLane[] lanes, System.Func<StateFieldRule[]> rules,
            bool requiresScopedChildSplit = false)
        {
            return new PayloadDefinition
            {
                Id = id,
                PrimaryFile = WgoSnapshotWireFile,
                CaptureSiteToken = "private bool TryCaptureEntry(",
                CodecSiteToken = "private static byte[] SerializeSnapshot(",
                MemberTypeName = memberType,
                RequiresMemberCoverage = true,
                RequiresScopedChildSplit = requiresScopedChildSplit,
                RequiredLanes = lanes,
                BuildRules = rules
            };
        }

        private static StateFieldRule[] BuildWgoSnapshotRules()
        {
            return Rules(
                WgoWire("Version", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "Version = PayloadVersion,", "writer.Write(snapshot.Version);"),
                WgoWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.LobbyId = capture.Context.Session.LobbyId;", "writer.Write(snapshot.LobbyId);"),
                WgoWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.HostSteamId = capture.Context.Session.HostSteamId;", "writer.Write(snapshot.HostSteamId);"),
                WgoWire("SessionEpoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.SessionEpoch = capture.Context.Session.Epoch;", "writer.Write(snapshot.SessionEpoch);"),
                WgoWire("OriginSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "OriginSteamId = capture.Context.Session.LocalActorSteamId,", "writer.Write(snapshot.OriginSteamId);"),
                WgoWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.Sequence = nextSequence + 1U;", "writer.Write(snapshot.Sequence);"),
                WgoWire("IsFull", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "IsFull = capture.FullSnapshot,", "writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);"),
                WgoWire("HasChanges", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                    StateFieldDisposition.RecomputeLocally, "snapshot.HasChanges = capture.FullSnapshot", string.Empty),
                WgoWire("Entries", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.RecurseIntoChildren, "Entries = new List<WgoStateEntry>()", "WriteEntry(writer, snapshot.Entries[i]);"),
                WgoWire("RemovedKeys", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "RemovedKeys = removed,", "writer.Write(snapshot.RemovedKeys[i].Key ?? string.Empty);"),
                WgoWire("CompleteFingerprints", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                    StateFieldDisposition.RecomputeLocally, "CompleteFingerprints = capture.CurrentFingerprints,", string.Empty),
                WgoWire("CompleteFingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, false,
                    StateFieldDisposition.RecomputeLocally, "CompleteFingerprint = ComputeCompleteFingerprint(capture.Entries)", string.Empty),
                WgoWire("EntryCount", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.EntryCount = snapshot.Entries.Count;", "writer.Write(snapshot.EntryCount);"),
                WgoWire("RemovedCount", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "snapshot.RemovedCount = snapshot.RemovedKeys.Count;", "writer.Write(snapshot.RemovedCount);")
            );
        }

        private static StateFieldRule[] BuildWgoEntryRules()
        {
            return Rules(
                WgoWire("Key", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "Key = key,", "writer.Write(entry.Key ?? string.Empty);"),
                WgoWire("UniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.ReadOnlySource, "UniqueId = serialized.unique_id,", "writer.Write(entry.UniqueId);"),
                WgoWire("ObjId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.ReadOnlySource, "ObjId = serialized.obj_id ?? string.Empty,", "writer.Write(entry.ObjId ?? string.Empty);"),
                WgoWire("CustomTag", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.ReadOnlySource, "CustomTag = serialized.custom_tag ?? string.Empty,", "writer.Write(entry.CustomTag ?? string.Empty);"),
                WgoWire("Position", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.ReadOnlySource, "Position = serialized.position,", "writer.Write(entry.Position.x);"),
                WgoWire("WgoJson", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.RecurseIntoChildren, "WgoJson = json,", "writer.Write(entry.WgoJson ?? string.Empty);"),
                WgoWire("Fingerprint", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, true,
                    StateFieldDisposition.RecomputeLocally, "Fingerprint = ComputeFingerprint(json)", "writer.Write(entry.Fingerprint);"),
                WgoWire("Incarnation", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                    StateFieldDisposition.ReadOnlySource, "Incarnation = incarnation", "writer.Write(entry.Incarnation);")
            );
        }

        private static StateFieldRule[] BuildWgoEnvelopeHeaderRules()
        {
            return Rules(
                WgoWire("Version", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "Version = EnvelopeVersion,", "writer.Write(header.Version);"),
                WgoWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "LobbyId = session.LobbyId,", "writer.Write(header.LobbyId);"),
                WgoWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "HostSteamId = session.HostSteamId,", "writer.Write(header.HostSteamId);"),
                WgoWire("SessionEpoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "SessionEpoch = session.Epoch,", "writer.Write(header.SessionEpoch);"),
                WgoWire("Kind", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                    StateFieldDisposition.ConsumeAsFraming, "Kind = kind", "writer.Write(header.Kind);")
            );
        }

        private static StateFieldRule[] BuildWgoSnapshotEnvelopeRules() => Rules(
            WgoWire("SnapshotLength", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "SnapshotLength = snapshotBytes.Length,", "writer.Write(body.SnapshotLength);"),
            WgoWire("SnapshotBytes", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "SnapshotBytes = snapshotBytes", "writer.Write(body.SnapshotBytes);")
        );

        private static StateFieldRule[] BuildWgoBeginEnvelopeRules() => Rules(
            WgoWire("OriginSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "OriginSteamId = originSteamId,", "writer.Write(body.OriginSteamId);"),
            WgoWire("TransferId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TransferId = transferId,", "writer.Write(body.TransferId);"),
            WgoWire("TotalBytes", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TotalBytes = totalBytes,", "writer.Write(body.TotalBytes);"),
            WgoWire("ChunkSize", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "ChunkSize = ChunkPayloadBytes,", "writer.Write(body.ChunkSize);"),
            WgoWire("TotalChunks", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TotalChunks = totalChunks", "writer.Write(body.TotalChunks);")
        );

        private static StateFieldRule[] BuildWgoChunkEnvelopeRules() => Rules(
            WgoWire("TransferId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TransferId = transferId,", "writer.Write(body.TransferId);"),
            WgoWire("ChunkIndex", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "ChunkIndex = chunkIndex,", "writer.Write(body.ChunkIndex);"),
            WgoWire("PayloadLength", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "PayloadLength = count,", "writer.Write(body.PayloadLength);"),
            WgoWire("PayloadBytes", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "PayloadBytes = data", "writer.Write(body.PayloadBytes, offset, count);")
        );

        private static StateFieldRule[] BuildWgoEndEnvelopeRules() => Rules(
            WgoWire("TransferId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, "TransferId = transferId", "writer.Write(body.TransferId);")
        );

        private static StateFieldRule WgoWire(string name, StateOwnershipKind ownership,
            StateFieldLane lane, bool serialized, StateFieldDisposition disposition,
            string captureToken, string codecToken)
        {
            return Rule(name, ownership, lane, serialized, disposition,
                StateFieldAnchor.WgoWireField, name,
                captureToken, codecToken, string.Empty,
                WgoSnapshotWireFile, WgoSnapshotWireFile, string.Empty);
        }
    }
}
