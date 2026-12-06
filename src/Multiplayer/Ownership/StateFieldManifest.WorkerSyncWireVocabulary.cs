using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the WorkerSync frame (opcode 95): the exact three rules, the one
    /// host-to-client route and the method-local pins that keep it true. The registry record has its own
    /// payloads; this vocabulary pins who may send the frame and what a receiver checks before it
    /// allocates and hands on the bytes.
    /// </summary>
    internal static class WorkerSyncWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Sync = "Multiplayer/World/WorkerSync.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.WorkerSyncFramePayloadId, StateFieldAnchor.WorkerSyncWireField, null,
            new[] { "frame" },
            new[] { "HostToClient" },
            new[] { "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("PayloadLength", 'F'),
                new LaneField("Registry", 'H')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { Transport, "public bool BroadcastWorkerSync(", "payload.Length < WorkerRegistryCodec.HeaderBytes" },
                new[] { Transport, "public bool BroadcastWorkerSync(", "payload.Length > WorkerRegistryCodec.MaxPayloadBytes" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "WorkerSync.Instance?.CanReceiveFrom(senderID) != true" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "WorkerSync.Instance?.CanReceiveFrom(senderID) != true ||\n reader.Remaining < sizeof(int)" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "length < WorkerRegistryCodec.HeaderBytes" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "length > WorkerRegistryCodec.MaxPayloadBytes" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "length > WorkerRegistryCodec.MaxPayloadBytes ||\n length != reader.Remaining" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "OnWorkerSyncReceived?.Invoke(senderID, reader.ReadRawBytes(length));" },
                new[] { Sync, "private bool TryGetAuthorizedSender(", "IsSyncEnabled && IsOnline && !IsHost" },
                new[] { Sync, "private bool TryGetAuthorizedSender(", "TryGetSession(ActorOperationSessionRole.Client, out binding)" },
                new[] { Sync, "private bool TryGetAuthorizedSender(", "senderID.m_SteamID == binding.HostSteamId" },
                new[] { Sync, "private bool TryGetAuthorizedSender(", "senderID.m_SteamID == binding.HostSteamId && IsCurrentLobbyMember(senderID)" },
                new[] { Sync, "internal bool CanReceiveFrom(", "TryGetAuthorizedSender(senderID, out ActorOperationSessionBinding _)" },
                new[] { Sync, "private void OnWorkerSyncReceived(", "ApplyRegistry(senderID, payload, null)" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "TryGetAuthorizedSender(senderID, out var binding)" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "WorkerRegistryCodec.TryDecode(" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "if (snapshot.Sequence <= lastAppliedSequence)" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "PreservesExistingWorkers(baseline, snapshot)" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "save.workers = replacement;" },
                new[] { Sync, "private WorkerBaselineApplyResult ApplyRegistry(", "lastAppliedSequence = snapshot.Sequence;" },
                new[] { Sync, "private void LateUpdate(", "!IsSyncEnabled || !IsOnline || !IsHost" },
                new[] { Sync, "private void LateUpdate(", "TryGetSession(ActorOperationSessionRole.Host, out ActorOperationSessionBinding binding)" },
                new[] { Sync, "private void LateUpdate(", "SteamP2PManager.Instance?.BroadcastWorkerSync(payload) == true" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Transport, "public bool BroadcastWorkerSync(", "writer.Write", "1" },
                new[] { Transport, "private void HandleWorkerSyncMessage(", "reader.Read", "2" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays or answers a worker frame.
                new[] { Transport, "private void HandleWorkerSyncMessage(", "BroadcastWorkerSync", "SendBinary", "BroadcastBinary" },
                new[] { Sync, "private void OnWorkerSyncReceived(", "BroadcastWorkerSync", "SendBinary", "BroadcastBinary" }
            },
            // file pins
            new[]
            {
                new[] { Transport, "case Op.WorkerSync: HandleWorkerSyncMessage(senderID, ref reader); break;" },
                new[] { "Multiplayer/World/WorkerRegistryCodec.cs", "public const int HeaderBytes = 47;" },
                new[] { "Multiplayer/World/WorkerRegistryCodec.cs", "public const int MaxPayloadBytes = 512 * 1024;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public bool BroadcastWorkerSync(byte[] payload, CSteamID? except = null)"
            });

        internal static bool IsPayload(string payload) => Lane.IsPayload(payload);
        internal static bool IsField(string name) => Lane.IsField(name);
        internal static bool IsPeerEditField(string payload, string name, StateFieldAnchor anchor) =>
            Lane.IsPeerEditField(payload, name, anchor);
        internal static string RouteOf(string key) => Lane.RouteOf(key);
        internal static string ValidationOf(string key) => Lane.ValidationOf(key);
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules) =>
            Lane.ValidateManifest(payload, rules);
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read) =>
            Lane.ValidateSourceEvidence(read);
        internal static LaneVocabulary Description => Lane;
    }
}
