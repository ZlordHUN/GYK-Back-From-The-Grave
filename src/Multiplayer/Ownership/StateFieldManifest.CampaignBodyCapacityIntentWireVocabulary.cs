using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the CampaignBodyCapacityIntent body: the exact
    /// fourteen rules, the kind each is written for (1 request, 2 result), and the
    /// route of each kind. The request is a member-to-host request the host decides;
    /// the result is host-authored.
    /// </summary>
    internal static class CampaignBodyCapacityIntentWireVocabulary
    {
        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.CampaignBodyCapacityIntentFramePayloadId, StateFieldAnchor.CampaignBodyCapacityIntentWireField, "Kind == {}",
            // The kind values, in order, and who may author each.
            new[] { "1", "2" },
            new[] { "MemberToHost", "HostToClient" },
            new[] { "host-validated", "host-authored" },
            null,
            new string[0], new string[0],
            new[]
            {
                new LaneField("Version", 'F'),
                new LaneField("Kind", 'F'),
                new LaneField("LobbyId", 'F'),
                new LaneField("HostSteamId", 'F'),
                new LaneField("SessionEpoch", 'F'),
                new LaneField("ActorSteamId", 'F'),
                new LaneField("Nonce", 'F'),
                new LaneField("Occurrence", 'F'),
                new LaneField("ExpectedRevision", 'F', "1"),
                new LaneField("Accepted", 'S', "2"),
                new LaneField("CanRetry", 'S', "2"),
                new LaneField("CanonicalRevision", 'S', "2"),
                new LaneField("CanonicalBodyCapacity", 'S', "2"),
                new LaneField("Reserved", 'F')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "bytes.Length != BodyBytes" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "reader.ReadByte() != Version" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "if (reader.ReadByte() != 0) return false;" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "stream.Position != stream.Length" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "if (!candidate.IsValid) return false;" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal byte[] Encode()", "if (!IsValid) return null;" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal byte[] Encode()", "result.Length == BodyBytes" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryCreateRequest(", "session.Role != ActorOperationSessionRole.Client" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryCreateRequest(", "nonce == 0UL || expectedRevision == 0UL" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryCreateResult(", "session.Role != ActorOperationSessionRole.Host" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryCreateResult(", "(accepted && canRetry)" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "reader.Remaining != CampaignBodyCapacityIntentMessage.BodyBytes" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "AuthenticatedSenderAdmission.TryCapture(" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "message.Kind == CampaignBodyCapacityIntentKind.Request && sender.m_SteamID == message.ActorSteamId && message.ActorSteamId != session.HostSteamId" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "message.Kind == CampaignBodyCapacityIntentKind.Result && sender.m_SteamID == session.HostSteamId && message.ActorSteamId == session.LocalActorSteamId" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "!lobby.IsPeerCompatibilityValidated(sender)" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches.HandleHostIntent(this, sender, session, senderAdmission, message);" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "private void HandleCampaignBodyCapacityIntent(", "GraveyardKeeperCoop.Patches.CampaignBodyCapacityFlowProducerPatches.HandleHostResult(session, message);" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "internal bool TrySendCampaignBodyCapacityIntent(", "message.Kind != CampaignBodyCapacityIntentKind.Request" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "internal bool TrySendCampaignBodyCapacityIntent(", "session.Role != ActorOperationSessionRole.Client" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "internal bool TrySendCampaignBodyCapacityResult(", "message.Kind != CampaignBodyCapacityIntentKind.Result" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "internal bool TrySendCampaignBodyCapacityResult(", "target.m_SteamID != message.ActorSteamId" },
                new[] { "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs", "internal bool TrySendCampaignBodyCapacityResult(", "session.Role != ActorOperationSessionRole.Host" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static bool TryCapture(", "sender.m_SteamID != message.ActorSteamId" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static bool TryCapture(", "message.Kind != CampaignBodyCapacityIntentKind.Request" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static bool TryCapture(", "!message.MatchesSession(session)" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static bool TryCapture(", "SteamIdCharacterResolver.TryResolve(" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "!senderAdmission.Matches(transport, sender, session, message)" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "sender.m_SteamID != message.ActorSteamId" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "HostRequestNonces.TryGetValue(sender.m_SteamID," },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "RememberHostNonce(sender.m_SteamID, message.Nonce," },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "message.ExpectedRevision != revision" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "CampaignBodyCapacityProducerPolicy.TryGetOccurrenceSite(" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "TryReserveHostOccurrence(message.Occurrence," },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "PersonalBuffState.TryApplyInquisitorBodyCapacityIncrement(" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "RecordAppliedHostOccurrence(message.Occurrence," },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostIntent(", "SendHostResult(transport, sender, session, senderAdmission, message," },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs", "internal static bool TryGetOccurrenceSite(", "case CampaignBodyCapacityOccurrence.NpcInquisitorNode9030_8820:" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs", "internal static bool TryGetOccurrenceSite(", "case CampaignBodyCapacityOccurrence.NpcInquisitorNode15330_14745:" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs", "internal static bool TryGetOccurrenceSite(", "default:" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs", "internal static bool IsApprovedInquisitorIncrement(", "amount != 1f" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostResult(", "message.ActorSteamId != session.LocalActorSteamId" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostResult(", "!Pending.TryGetValue(message.Nonce," },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostResult(", "pending.Occurrence != message.Occurrence" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostResult(", "pending.HasResult = true;" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "internal static void HandleHostResult(", "pending.AwaitingRetryBaseline = true;" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal byte[] Encode()", "writer.Write", "14" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal static bool TryDecode(", "reader.Read", "14" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs", "internal static bool TryGetOccurrenceSite(", "case", "2" }
            },
            // absent from the method: file, method marker, tokens
            new string[0][],
            // file pins
            new[]
            {
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal const int BodyBytes = 66;" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "internal bool IsValid => LobbyId != 0UL && HostSteamId != 0UL &&" },
                new[] { "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs", "SessionEpoch != 0UL && ActorSteamId != 0UL && ActorSteamId != HostSteamId &&" },
                new[] { "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs", "private const int MaxHostRequestNoncesPerActor = 32;" }
            },
            // transport members in SteamP2PManager.cs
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
