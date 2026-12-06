using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the SkipIntro frame (opcode 77): the one rule (the opcode), the routes (a
    /// participant's commit goes to the host alone; the host re-broadcasts an accepted skip to everyone, and a
    /// receiver skips only on that re-broadcast) and the pins.
    /// </summary>
    internal static class SkipIntroWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Holder = "Patches/Online/Progression/SkipIntroCutscene.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.SkipIntroFramePayloadId, StateFieldAnchor.SkipIntroWireField, null,
            new[] { "frame" },
            new[] { "AnyPeer" },
            new[] { "observed" },
            null,
            new string[0], new string[0],
            new[] { new LaneField("Opcode", 'F') },
            new[]
            {
                new[] { Transport, "public void SendSkipIntro()", "[P2P] Sent SkipIntro" },
                new[] { Transport, "public void SendSkipIntroToHost()", "[P2P] Sent SkipIntro to the host" },
                new[] { Transport, "private void HandleSkipIntroMessage(", "OnSkipIntroReceived?.Invoke(senderID);" },
                new[] { Holder, "private void OnRemoteSkipIntro(", "if (skipTriggered) return;" },
                new[] { Holder, "private void OnRemoteSkipIntro(", "if (introInstance == null || !needShow || !introInstance.gameObject.activeSelf)" },
                new[] { Holder, "private void OnRemoteSkipIntro(", "SkipIntro();" }
            },
            new[]
            {
                new[] { Transport, "private void HandleSkipIntroMessage(", "TryReadEmpty", "1" }
            },
            new[]
            {
                // A receiver never relays or answers a skip notice; the host's relay is the arbiter's, not the receiver's.
                new[] { Transport, "private void HandleSkipIntroMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Holder, "private void OnRemoteSkipIntro(", "BroadcastBinary", "SendSkipIntro", "SendToHost" }
            },
            new[]
            {
                new[] { Transport, "case Op.SkipIntro: HandleSkipIntroMessage(senderID, ref reader); break;" }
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
