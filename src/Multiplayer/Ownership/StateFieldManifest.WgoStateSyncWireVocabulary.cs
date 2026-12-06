using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the WGOStateSync frame (opcode 24): the exact three rules, the one
    /// host-to-client route and the method-local pins that keep it true. The envelope's own header and
    /// bodies and the snapshot records have separate payloads; this vocabulary pins who may send the
    /// frame and what a receiver checks before it hands the envelope on.
    /// </summary>
    internal static class WgoStateSyncWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Sync = "Multiplayer/World/WGOStateSync.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.WgoStateSyncFramePayloadId, StateFieldAnchor.WgoStateSyncWireField, null,
            new[] { "frame" },
            new[] { "HostToClient" },
            new[] { "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("PayloadLength", 'F'),
                new LaneField("Envelope", 'H')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { Transport, "private void HandleWGOStateSyncMessage(", "=> HandleSyncPayload(senderID, ref reader, OnWGOStateSyncReceived);" },
                new[] { Sync, "private void OnWGOStateSyncReceivedFromSubscription(", "!TryCaptureContext(ActorOperationSessionRole.Client, senderID, out var context)" },
                new[] { Sync, "private void OnWGOStateSyncReceivedFromSubscription(", "payload == null || payload.Length == 0" },
                new[] { Sync, "private void OnWGOStateSyncReceivedFromSubscription(", "HandleEnvelope(senderID, payload, context, originLifetime);" },
                new[] { Sync, "private void HandleEnvelope(", "header.Version != EnvelopeVersion" },
                new[] { Sync, "private void HandleEnvelope(", "header.LobbyId != context.Session.LobbyId" },
                new[] { Sync, "private void HandleEnvelope(", "header.HostSteamId != context.Session.HostSteamId" },
                new[] { Sync, "private void HandleEnvelope(", "header.SessionEpoch != context.Session.Epoch" },
                new[] { Sync, "private void HandleEnvelope(", "body.SnapshotLength < 0 || body.SnapshotLength > MaxSnapshotBytes" },
                new[] { Sync, "private void HandleEnvelope(", "body.PayloadLength < 0 || body.PayloadLength > ChunkPayloadBytes" },
                new[] { Sync, "private void HandleEnvelope(", "stream.Position != stream.Length" },
                new[] { Sync, "private void HandleSnapshotBytes(", "!context.Authorize()" },
                new[] { Sync, "private void HandleSnapshotBytes(", "snapshot.OriginSteamId != context.Session.HostSteamId" },
                new[] { Sync, "private void HandleSnapshotBytes(", "senderID.m_SteamID != context.Session.HostSteamId" },
                new[] { Sync, "private void HandleSnapshotBytes(", "IsStaleSnapshotSequence(snapshot)" },
                new[] { Sync, "private void HandleSnapshotBytes(", "StartApplySnapshot(snapshot, context, originLifetime, fullDigest);" },
                new[] { Sync, "private void HandleTransferBegin(", "senderID.m_SteamID != context.Session.HostSteamId" },
                new[] { Sync, "private void HandleTransferBegin(", "originSteamId != context.Session.HostSteamId" },
                new[] { Sync, "private void HandleTransferBegin(", "WgoTransferShapePolicy.IsValid(" },
                new[] { Sync, "private void HandleTransferChunk(", "!pendingReceives.TryGetValue(key, out ReceiveState current)" },
                new[] { Sync, "private void HandleTransferEnd(", "!pendingReceives.TryGetValue(key, out ReceiveState state)" },
                new[] { Sync, "private bool SendEnvelope(", "capture.Context.Transport.BroadcastWGOStateSyncReport(envelope, attempted, refused);" },
                new[] { Sync, "public void SendLocalSnapshot(", "!TryCaptureContext(ActorOperationSessionRole.Host, CSteamID.Nil, out var context)" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Sync, "private void HandleEnvelope(", "case Envelope", "4" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays or answers a world-object state frame.
                new[] { Sync, "private void HandleEnvelope(", "BroadcastWGOStateSync", "SendWGOStateSyncToHost" },
                new[] { Sync, "private void HandleSnapshotBytes(", "BroadcastWGOStateSync", "SendWGOStateSyncToHost" },
                new[] { Sync, "private void OnWGOStateSyncReceivedFromSubscription(", "BroadcastWGOStateSync", "SendWGOStateSyncToHost" }
            },
            // file pins
            new[]
            {
                new[] { Transport, "case Op.WGOStateSync: HandleWGOStateSyncMessage(senderID, ref reader); break;" },
                new[] { Sync, "private const byte EnvelopeVersion = 1;" },
                new[] { Sync, "private const int ChunkPayloadBytes = 32 * 1024;" },
                new[] { Sync, "private const int MaxSnapshotBytes = 32 * 1024 * 1024;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public void BroadcastWGOStateSync(byte[] payload, CSteamID? except = null)"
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
