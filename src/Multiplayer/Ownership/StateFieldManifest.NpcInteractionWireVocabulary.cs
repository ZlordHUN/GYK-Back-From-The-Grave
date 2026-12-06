using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the NpcInteraction frame (opcode 75): the exact six rules, the one route (a
    /// player announces its own interaction and every receiver applies it, judged by an admission policy that
    /// takes the claimed owner only when it is the sender or the sender is the current host) and the pins.
    /// </summary>
    internal static class NpcInteractionWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Codec = "Network/Protocol/InlineFrameCodecs.cs";
        private const string Holder = "Patches/Online/World/NpcInteractionSyncPatches.cs";
        private const string Retention = "Patches/Online/World/NpcInteractionSyncPatches.Retention.cs";
        private const string Policy = "Multiplayer/World/NpcInteractionAdmissionPolicy.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.NpcInteractionFramePayloadId, StateFieldAnchor.NpcInteractionWireField, null,
            new[] { "frame" },
            new[] { "AnyPeer" },
            new[] { "observed" },
            null,
            new string[0], new string[0],
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Tag", 'S'),
                new LaneField("ObjectId", 'S'),
                new LaneField("Position", 'S'),
                new LaneField("OriginZone", 'S'),
                new LaneField("Owner.SteamId", 'S')
            },
            new[]
            {
                // The writers: a broadcast names an owner (the sender, or a client the host approved); a request goes to the host only and names the sender.
                new[] { Transport, "public void SendNpcInteraction(", "CSteamID owner = interactionOwner ?? SteamUser.GetSteamID();" },
                new[] { Transport, "public void SendNpcInteraction(", "[P2P] Sent NpcInteraction: tag=" },
                new[] { Transport, "public bool SendNpcInteractionToHost(", "CSteamID owner = SteamUser.GetSteamID();" },
                new[] { Transport, "public bool SendNpcInteractionToHost(", "[P2P] Sent NpcInteraction request to host" },
                // The transport receiver: the exact grammar, an owner defaulting to the sender, then the one event.
                new[] { Transport, "private void HandleNpcInteractionMessage(", "InlineFrameCodecs.TryReadNpcInteraction(ref reader," },
                new[] { Transport, "private void HandleNpcInteractionMessage(", "CSteamID interactionOwner = hasOwner ? new CSteamID(ownerSteamId) : senderID;" },
                new[] { Transport, "private void HandleNpcInteractionMessage(", "OnNpcInteractionReceived?.Invoke(" },
                // The codec: strings, a finite position, then an optional zone and an optional owner that must be exact.
                new[] { Codec, "internal static bool TryReadNpcInteraction(", "reader.Remaining < Vector3Bytes || !TryReadFiniteVector3(ref reader, out Vector3 readPosition))" },
                new[] { Codec, "internal static bool TryReadNpcInteraction(", "if (reader.Remaining != sizeof(ulong)) return false;" },
                new[] { Codec, "internal static bool TryReadNpcInteraction(", "if (!TryReadString(ref reader, out zone)) return false;" },
                // The receiver: a remote player, the owner rule, then the donkey approval or the observation.
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "if (!onlineCoop.IsRemotePlayer(senderID)) return;" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "NpcInteractionAdmissionPolicy.Admits(" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "IsCurrentLobbyHost(senderID)))" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "if (isDonkey && onlineCoop.IsHost)" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "TryCaptureRemoteInteractionActor(" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "transport.SendNpcInteraction(" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "senderID == clientDonkeyRequestHost &&" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "RetainRemoteNpcObservation(" },
                // The retention: the owner's exact character admission must match the claimed owner, and the record store is bounded and drops duplicates.
                new[] { Retention, "private static bool RetainRemoteNpcObservation(", "ownerKey.SteamId != interactionOwner.m_SteamID ||" },
                new[] { Retention, "private static bool RetainRemoteNpcObservation(", "retainedNpcObservations.TryReceive(" },
                new[] { Retention, "private static bool RetainRemoteNpcObservation(", "out bool duplicate);" }
            },
            new[]
            {
                new[] { Transport, "public void SendNpcInteraction(", "w.Write", "5" },
                new[] { Transport, "public bool SendNpcInteractionToHost(", "w.Write", "5" },
                new[] { Transport, "private void HandleNpcInteractionMessage(", "OnNpcInteractionReceived?.Invoke(", "1" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "RetainRemoteNpcObservation(", "1" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "transport.SendNpcInteraction(", "1" }
            },
            new[]
            {
                // The transport receiver never relays or answers; only the host's approval path in the holder sends.
                new[] { Transport, "private void HandleNpcInteractionMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Holder, "private static void OnRemoteNpcInteraction(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" }
            },
            new[]
            {
                // The policy (expression-bodied, so pinned as one declaration): an enabled lobby, a remote player, nonzero ids, and the owner is the sender or the sender is the current host.
                new[] { Policy, "onlineCoopEnabled && senderIsRemotePlayer && senderSteamId != 0UL && interactionOwnerSteamId != 0UL && (interactionOwnerSteamId == senderSteamId || senderIsCurrentHost);" },
                new[] { Transport, "case Op.NpcInteraction: HandleNpcInteractionMessage(senderID, ref reader); break;" }
            },
            new string[0]);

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
