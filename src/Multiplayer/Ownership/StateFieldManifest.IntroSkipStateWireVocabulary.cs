using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the IntroSkipState frame (opcode 79): the exact five rules, the route of each
    /// phase (0 request and 3 cancel are a member's, which the host judges; 1 grant and 4 release are the lobby
    /// owner's, and only the local host emits them; 2 progress is the holder's and is observed) and the
    /// method-local pins that keep it true.
    /// </summary>
    internal static class IntroSkipStateWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Codec = "Network/Protocol/InlineFrameCodecs.cs";
        private const string Holder = "Patches/Online/Progression/SkipIntroCutscene.cs";
        private const string Policy = "Multiplayer/Progression/IntroSkipStateAdmissionPolicy.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.IntroSkipStateFramePayloadId, StateFieldAnchor.IntroSkipStateWireField, "Phase == {}",
            // The phases, in numeric order, and who may author each.
            new[] { "0", "1", "2", "3", "4" },
            new[] { "MemberToHost", "HostToClient", "AnyPeer", "MemberToHost", "HostToClient" },
            new[] { "host-validated", "host-authored", "observed", "host-validated", "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Phase", 'F'),
                new LaneField("Owner.SteamId", 'S'),
                new LaneField("Attempt.Id", 'S'),
                new LaneField("Progress", 'S')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                // The writers: a request or cancel goes to the host, a grant or release is the only authority broadcast, progress is clamped.
                new[] { Transport, "private void SendIntroSkipState(", "w.Write((byte)phase);" },
                new[] { Transport, "private void SendIntroSkipState(", "SendToHost(w.ToArray(), sendType);" },
                new[] { Transport, "private void SendIntroSkipState(", "BroadcastBinary(w.ToArray(), sendType);" },
                new[] { Transport, "public void SendIntroSkipRequest(", "toHost: true," },
                new[] { Transport, "public void BroadcastIntroSkipAuthority(", "if (phase != IntroSkipPhase.Grant && phase != IntroSkipPhase.Release)" },
                new[] { Transport, "public void BroadcastIntroSkipAuthority(", "if (introLobby == null || !introLobby.IsInLobby || !introLobby.IsHost)" },
                new[] { Transport, "public void BroadcastIntroSkipAuthority(", "toHost: false," },
                new[] { Transport, "public void BroadcastIntroSkipProgress(", "Mathf.Clamp01(progress)" },
                new[] { Transport, "public void BroadcastIntroSkipProgress(", "EP2PSend.k_EP2PSendUnreliable" },
                // The transport receiver: the exact frame, then the values the handler judges, then the one event.
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "InlineFrameCodecs.TryReadIntroSkipState(ref reader," },
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "phase > IntroSkipPhase.Release || ownerID == CSteamID.Nil || attemptID == 0 ||" },
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "float.IsNaN(progress) || float.IsInfinity(progress))" },
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "OnIntroSkipStateReceived?.Invoke(senderID, phase, ownerID, attemptID, Mathf.Clamp01(progress));" },
                // The codec: exactly seventeen bytes.
                new[] { Codec, "internal static bool TryReadIntroSkipState(", "reader.Remaining != 1 + sizeof(ulong) + sizeof(uint) + sizeof(float)" },
                // The holder: only an eligible intro in a lobby, then the policy decides each phase.
                new[] { Holder, "private void OnIntroSkipStateReceived(", "if (!IsIntroEligible())" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "if (lobby == null || !lobby.IsInLobby)" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "IntroSkipStateAdmissionPolicy.AdmitsRequestOrCancel(" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "lobby.IsHost, senderID.m_SteamID, ownerID.m_SteamID))" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "IntroSkipStateAdmissionPolicy.AdmitsGrantOrRelease(" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "senderID == lobby.GetLobbyOwner()))" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "IntroSkipStateAdmissionPolicy.AdmitsProgress(" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "ApplyGrant(ownerID, attemptID);" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "ApplyRelease(ownerID, attemptID, PresentationEndCause.Cancelled);" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "if (progress >= activeProgress)" },
                new[] { Holder, "private void ApplyGrant(", "activeSkipperID = ownerID;" },
                new[] { Holder, "private void ApplyGrant(", "activeAttemptID = attemptID;" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Transport, "private void SendIntroSkipState(", "w.Write", "4" },
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "OnIntroSkipStateReceived?.Invoke", "1" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "IntroSkipStateAdmissionPolicy.", "5" },
                new[] { Holder, "private void OnIntroSkipStateReceived(", "case IntroSkipPhase.", "5" },
                new[] { Codec, "internal static bool TryReadIntroSkipState(", "reader.Read", "4" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // The transport receiver never relays or answers; the holder answers a request only through the authority path.
                new[] { Transport, "private void HandleIntroSkipStateMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Holder, "private void ApplyGrant(", "BroadcastIntroSkipAuthority", "SendIntroSkipRequest" }
            },
            // file pins
            new[]
            {
                // The policy (expression-bodied, so pinned as declarations): a request or cancel only at the host and only for the sender's own id;
                // a grant or release only from the lobby owner; progress only from the holder of the current attempt.
                new[] { Policy, "localIsHost && senderSteamId != 0UL && senderSteamId == ownerSteamId;" },
                new[] { Policy, "AdmitsGrantOrRelease(bool senderIsHost) => senderIsHost;" },
                new[] { Policy, "senderSteamId != 0UL && senderSteamId == ownerSteamId && activeOwnerSteamId == ownerSteamId && attemptId != 0U && attemptId == activeAttemptId;" },
                new[] { Transport, "case Op.IntroSkipState: HandleIntroSkipStateMessage(senderID, ref reader); break;" },
                new[] { "Network/Protocol/BinaryProtocol.cs", "Request = 0, Grant = 1, Progress = 2, Cancel = 3, Release = 4" }
            },
            // transport members in SteamP2PManager.cs: none beyond the dispatch case above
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
