using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the NpcInteractionComplete frame (opcode 107): the exact three rules, the one
    /// route (a player announces the end of its own interaction and every receiver, once it has taken the frame
    /// from an online remote player, matches it against the observation it holds for that sender) and the pins.
    /// Nothing in the frame is stored.
    /// </summary>
    internal static class NpcInteractionCompleteWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Codec = "Network/Protocol/InlineFrameCodecs.cs";
        private const string Holder = "Patches/Online/World/NpcInteractionSyncPatches.cs";
        private const string Policy = "Multiplayer/World/NpcInteractionAdmissionPolicy.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.NpcInteractionCompleteFramePayloadId, StateFieldAnchor.NpcInteractionCompleteWireField, null,
            new[] { "frame" },
            new[] { "AnyPeer" },
            new[] { "observed" },
            null,
            new string[0], new string[0],
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Tag", 'F'),
                new LaneField("ObjectId", 'F')
            },
            new[]
            {
                new[] { Transport, "public void SendNpcInteractionComplete(", "Sent NpcInteractionComplete: tag=" },
                new[] { Transport, "private void HandleNpcInteractionCompleteMessage(", "InlineFrameCodecs.TryReadNpcInteractionComplete(ref reader," },
                new[] { Transport, "private void HandleNpcInteractionCompleteMessage(", "OnNpcInteractionCompleteReceived?.Invoke(senderID, tag, objId);" },
                new[] { Codec, "internal static bool TryReadNpcInteractionComplete(", "reader.Remaining != 0) return false;" },
                // The receiver takes a completion only from an online remote player, before it retires or ends anything.
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "if (!NpcInteractionAdmissionPolicy.AdmitsCompletion(" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "onlineCoop != null && onlineCoop.IsRemotePlayer(senderID)," },
                // It then matches the sender and the identity against what it observes; a mismatch changes nothing.
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "RetireRetainedNpcCompletedTarget(" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "retainedOwner.Owner.SteamId == senderID.m_SteamID &&" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "observedNpcInteractionSender != senderID" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "IsNpcIdentityMatch(" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "TryEnterObservedNpcInteractionActor(" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "CleanupRemoteNpcInteraction(" }
            },
            new[]
            {
                new[] { Transport, "public void SendNpcInteractionComplete(", "w.Write", "2" },
                new[] { Transport, "private void HandleNpcInteractionCompleteMessage(", "OnNpcInteractionCompleteReceived?.Invoke(", "1" }
            },
            new[]
            {
                // A receiver never relays or answers a completion.
                new[] { Transport, "private void HandleNpcInteractionCompleteMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Holder, "private static void OnRemoteNpcInteractionComplete(", "BroadcastBinary", "SendBinary", "SendToHost", "SendNpcInteractionComplete" }
            },
            new[]
            {
                // The policy (expression-bodied, so pinned as a declaration): online, a remote player and a nonzero sender.
                new[] { Policy, "senderIsRemotePlayer && senderSteamId != 0UL;" },
                new[] { Transport, "case Op.NpcInteractionComplete: HandleNpcInteractionCompleteMessage(senderID, ref reader); break;" }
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
