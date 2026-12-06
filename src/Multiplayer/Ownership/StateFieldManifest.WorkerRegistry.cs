namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        public const string WorkerRegistryEntryPayloadId = "worker-registry-entry-record";
        public const string WorkerRegistrySnapshotPayloadId = "worker-registry-snapshot-record";

        private static PayloadDefinition[] CreateWorkerRegistryWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = WorkerRegistryEntryPayloadId,
                    PrimaryFile = "Multiplayer/World/WorkerRegistryCodec.cs",
                    CaptureSiteToken = "candidate.Entries.Add(new WorkerRegistryEntry(",
                    CodecSiteToken = "public static bool TryEncode(",
                    InstallSiteToken = "worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);",
                    MemberTypeName = "WorkerRegistryEntry",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    BuildRules = BuildWorkerRegistryEntryRules
                },
                new PayloadDefinition
                {
                    Id = WorkerRegistrySnapshotPayloadId,
                    PrimaryFile = "Multiplayer/World/WorkerRegistryCodec.cs",
                    CaptureSiteToken = "internal WorkerRegistrySnapshot(",
                    CodecSiteToken = "public static bool TryEncode(",
                    InstallSiteToken = "save.workers = replacement;",
                    MemberTypeName = "WorkerRegistrySnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                    BuildRules = BuildWorkerRegistrySnapshotRules
                }
            };
        }

        private static StateFieldRule[] BuildWorkerRegistryEntryRules()
        {
            const string sync = "Multiplayer/World/WorkerSync.cs";
            const string codec = "Multiplayer/World/WorkerRegistryCodec.cs";
            return Rules(
                WorkerRegistryWire("Id", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "worker.id,", "writer.Write(idBytes);",
                    "worker.id = entry.Id;", sync, codec, sync),
                WorkerRegistryWire("WorkerUniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "worker.worker_unique_id,", "writer.Write(entry.WorkerUniqueId);",
                    "worker.worker_unique_id = entry.WorkerUniqueId;", sync, codec, sync),
                WorkerRegistryWire("ForceK", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "GetWorkerForceK(worker),", "writer.Write(entry.ForceK ? (byte)1 : (byte)0);",
                    "worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);", sync, codec, sync),
                WorkerRegistryWire("ForcedK", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "candidate.rawForcedK[i],", "writer.Write(entry.ForcedK);",
                    "worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);", sync, codec, sync),
                WorkerRegistryWire("WgoUniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "long wgoUniqueId = GetWorkerWgoUniqueId(worker);", "writer.Write(entry.WgoUniqueId);",
                    "WgoUniqueIdField.SetValue(worker, entry.WgoUniqueId);", sync, codec, sync),
                WorkerRegistryWire("JoinStateKnown", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "bool joinKnown = TryReadJoinState(wgoUniqueId, out bool active, out long linkedBench);", "writer.Write(JoinFlags(entry));",
                    "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync),
                WorkerRegistryWire("Active", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "bool joinKnown = TryReadJoinState(wgoUniqueId, out bool active, out long linkedBench);", "writer.Write(JoinFlags(entry));",
                    "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync),
                WorkerRegistryWire("LinkedWorkbenchUniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative,
                    "linkedWorkbenchUniqueId = bench == null ? 0L : bench.unique_id;", "writer.Write(entry.LinkedWorkbenchUniqueId);",
                    "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync));
        }

        private static StateFieldRule[] BuildWorkerRegistrySnapshotRules()
        {
            const string codec = "Multiplayer/World/WorkerRegistryCodec.cs";
            const string sync = "Multiplayer/World/WorkerSync.cs";
            return Rules(
                WorkerRegistryWire("LobbyId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "LobbyId = lobbyId;", "writer.Write(lobby);",
                    string.Empty, codec, codec, string.Empty),
                WorkerRegistryWire("HostSteamId", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "HostSteamId = hostSteamId;", "writer.Write(host);",
                    string.Empty, codec, codec, string.Empty),
                WorkerRegistryWire("Epoch", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Epoch = epoch;", "writer.Write(epoch);",
                    string.Empty, codec, codec, string.Empty),
                WorkerRegistryWire("Sequence", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                    StateFieldDisposition.ConsumeAsFraming, "Sequence = sequence;", "writer.Write(sequence);",
                    string.Empty, codec, codec, string.Empty),
                WorkerRegistryWire("LastUniqueId", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.InstallAuthoritative, "LastUniqueId = lastUniqueId;", "writer.Write(lastId);",
                    "LastUniqueIdField.SetValue(replacement, snapshot.LastUniqueId);", codec, codec, sync),
                WorkerRegistryWire("Count", StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                    StateFieldDisposition.RecomputeLocally, "public int Count => entries.Length;", "writer.Write((ushort)count);",
                    string.Empty, codec, codec, string.Empty),
                WorkerRegistryWire("Entries", StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "entries[index] = source[index];", "writer.Write(entry.WorkerUniqueId);",
                    string.Empty, codec, codec, string.Empty));
        }

        private static StateFieldRule WorkerRegistryWire(string name, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            Rule(name, owner, lane, true, disposition, StateFieldAnchor.WorkerRegistryWireField,
                name, capture, codec, install, captureFile, codecFile, installFile);
    }
}
