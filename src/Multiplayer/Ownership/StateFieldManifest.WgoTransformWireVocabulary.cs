using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the WGOTransformSync frame (opcode 98): the exact
    /// seven rules and the one host-to-client route.
    /// </summary>
    internal static class WgoTransformWireVocabulary
    {
        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.WgoTransformFramePayloadId, StateFieldAnchor.WgoTransformWireField, null,
            // The frame values, in order, and who may author each.
            new[] { "frame" },
            new[] { "HostToClient" },
            new[] { "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Version", 'F'),
                new LaneField("Sequence", 'F'),
                new LaneField("Count", 'F'),
                new LaneField("Entry.UniqueId", 'F'),
                new LaneField("Entry.X", 'H'),
                new LaneField("Entry.Y", 'H'),
                new LaneField("Entry.Z", 'H')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void BroadcastMovedObjects(", "if (onlineCoop == null || !onlineCoop.IsHost) return;" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void BroadcastMovedObjects(", "LiveWgoTransformCodec.Encode(sequence + 1U, movedObjects);" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void BroadcastMovedObjects(", "SteamP2PManager.Instance?.BroadcastWGOTransformSync(payload," },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "if (onlineCoop.IsHost) return;" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "LiveWgoTransformCodec.TryDecode(payload, out uint sequence, out var updates, out _)" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "transport.TryCaptureLiveWgoTransformScope(senderID, envelope)" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "takenBatches.TryEnterScope(scope, out bool scopeChanged)" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "if (uniqueId == 0L) continue;" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "localAuthorityUntil.TryGetValue(uniqueId, out float authorityUntil)" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "takenBatches.TryTake(uniqueId, sequence)" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "targetPositions[uniqueId] = new TransformTarget" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private void OnTransformSyncReceived(", "payload.Length > MaxPayloadBytes" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static byte[] Encode(", "Math.Min(entries?.Count ?? 0, MaxEntries)" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static bool TryDecode(", "reader.ReadByte() != PayloadVersion" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static bool TryDecode(", "batch == 0U || count > MaxEntries" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static bool TryDecode(", "payload.Length != HeaderBytes + count * EntryBytes" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static bool TryDecode(", "!WgoFieldUpdatePolicy.IsFiniteValue(entry.X)" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal bool TryTake(", "sequence <= last" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal bool TryTake(", "taken.Count >= MaxMarks" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleWGOTransformSyncMessage(", "InlineFrameCodecs.TryReadSyncPayload(ref reader, out byte[] payload)" },
                new[] { "Network/Steam/SteamP2PManager.cs", "private void HandleWGOTransformSyncMessage(", "OnWGOTransformSyncReceived?.Invoke(senderID, payload, envelope);" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static bool TryDecode(", "reader.Read", "7" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal static byte[] Encode(", "writer.Write", "7" }
            },
            // absent from the method: file, method marker, tokens
            new string[0][],
            // file pins
            new[]
            {
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal const int MaxEntries = 48;" },
                new[] { "Multiplayer/Players/LiveWgoTransformFrame.cs", "internal const int EntryBytes = sizeof(long) + 3 * sizeof(float);" },
                new[] { "Multiplayer/Players/LiveWGOTransformSync.cs", "private const int MaxPayloadBytes = 16 * 1024;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public void BroadcastWGOTransformSync(byte[] payload, CSteamID? except = null)",
                "internal bool BroadcastWGOTransformSync(byte[] payload, Func<bool> isStillCurrent,"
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
