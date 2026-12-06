using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the StoryItemRecord frame (opcode 133): the exact fifteen rules, the
    /// kinds each is written for and the route of every kind. A member writes the report (1) and the
    /// host judges it; the host writes the record (2); every other kind is refused. The route table
    /// equals the reviewed rows of StoryQuestItemLanePolicy and the manifest tests compare the two.
    /// </summary>
    internal static class StoryItemRecordWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.StoryQuestItems.cs";
        private const string Message = "Multiplayer/Progression/StoryQuestItemMessage.cs";
        private const string Policy = "Network/Protocol/StoryQuestItemLanePolicy.cs";
        private const string Runtime = "Multiplayer/Progression/StoryQuestItemRuntime.cs";
        private const string Host = "Multiplayer/Progression/StoryQuestItemHost.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.StoryItemRecordFramePayloadId, StateFieldAnchor.StoryItemRecordWireField, "Kind == {}",
            // The kind values, in order, and who may author each.
            new[] { "1", "2" },
            new[] { "MemberToHost", "HostToClient" },
            new[] { "host-validated", "host-authored" },
            null,
            new[] { "MemberToHost" }, new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Version", 'F'),
                new LaneField("Kind", 'F'),
                new LaneField("LobbyId", 'F'),
                new LaneField("HostSteamId", 'F'),
                new LaneField("SessionEpoch", 'F'),
                new LaneField("CampaignId", 'F'),
                new LaneField("Report.ActorSteamId", 'F', "1"),
                new LaneField("Report.Sequence", 'F', "1"),
                new LaneField("Report.Transition", 'F', "1"),
                new LaneField("Report.ItemIdLength", 'F', "1"),
                new LaneField("Report.ItemId", 'F', "1"),
                new LaneField("Set.AckSequence", 'F', "2"),
                new LaneField("Set.RecordLength", 'F', "2"),
                new LaneField("Set.Record", 'H', "2")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "!message.MatchesSession(session.LobbyId, session.HostSteamId, session.Epoch)" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "bool toHost = message.Kind == StoryQuestItemMessageKind.Report;" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "session.Role != ActorOperationSessionRole.Client || target.m_SteamID != session.HostSteamId" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "message.ActorSteamId != session.LocalActorSteamId" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "session.Role != ActorOperationSessionRole.Host || target.m_SteamID == session.HostSteamId" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "body.Length > StoryQuestItemMessage.MaximumBodyBytes" },
                new[] { Transport, "internal bool TrySendStoryQuestItemMessage(", "using (var writer = new MsgWriter(Op.StoryItemRecord, body.Length + 1))" },
                new[] { Transport, "private void HandleStoryQuestItem(", "reader.Remaining > StoryQuestItemMessage.MaximumBodyBytes" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemLanePolicy.IsAllowed(kind, localIsHost, senderIsHost)" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemMessage.TryDecode(body, out StoryQuestItemMessage message) || message.Kind != kind" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemLanePolicy.Admit(message, localIsHost, sender.m_SteamID, session.LobbyId," },
                new[] { Transport, "private void HandleStoryQuestItem(", "IsWorldPresentationPeerCurrent(sender)" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemRuntime.OnReportReceived(sender.m_SteamID, true, message);" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemRuntime.OnSetReceived(this, session, message);" },
                new[] { Policy, "private static readonly StoryQuestItemKindRow[] Rows", "StoryQuestItemMessageKind.Report, OpDirection.ClientToHost," },
                new[] { Policy, "private static readonly StoryQuestItemKindRow[] Rows", "StoryQuestItemMessageKind.Set, OpDirection.HostToClient," },
                new[] { Policy, "internal static StoryQuestItemReceive Admit(", "!IsAllowed(message.Kind, localIsHost, senderIsHost)" },
                new[] { Policy, "internal static StoryQuestItemReceive Admit(", "!message.MatchesSession(lobbyId, hostSteamId, sessionEpoch)" },
                new[] { Policy, "internal static StoryQuestItemReceive Admit(", "if (!senderIsCurrentMember)" },
                new[] { Policy, "internal static StoryQuestItemReceive Admit(", "if (senderIsHost || message.ActorSteamId != senderSteamId)" },
                new[] { Policy, "internal static StoryQuestItemReceive Admit(", "return senderIsHost && !localIsHost" },
                new[] { Message, "internal bool IsValid", "ActorSteamId != 0UL && ActorSteamId != HostSteamId && Sequence != 0UL" },
                new[] { Message, "internal bool IsValid", "StoryQuestItemRecord.IsValidItemId(ItemId)" },
                new[] { Message, "internal byte[] Encode(", "if (!IsValid) return null;" },
                new[] { Message, "internal static bool TryDecode(", "reader.ReadByte() != Version" },
                new[] { Message, "internal static bool TryDecode(", "idLength < 1 || idLength > StoryQuestItemRecord.MaximumItemIdBytes" },
                new[] { Message, "internal static bool TryDecode(", "stream.Length - stream.Position != idLength" },
                new[] { Message, "internal static bool TryDecode(", "frameLength > StoryQuestItemRecordCodec.MaximumEncodedBytes" },
                new[] { Message, "internal static bool TryDecode(", "stream.Length - stream.Position != frameLength" },
                new[] { Message, "internal static bool TryDecode(", "record.CampaignId != campaignId" },
                new[] { Runtime, "internal static void OnReportReceived(", "if (!admitted) return;" },
                new[] { Runtime, "internal static void OnReportReceived(", "StoryQuestItemHost.Receive(sender, report)" },
                new[] { Runtime, "internal static void OnSetReceived(", "!ReferenceEquals(currentSession, session)" },
                new[] { Runtime, "internal static void OnSetReceived(", "!set.MatchesSession(session.LobbyId, session.HostSteamId, session.Epoch)" },
                new[] { Runtime, "internal static void OnSetReceived(", "set.CampaignId != known" },
                new[] { Runtime, "internal static void OnSetReceived(", "outbox.Acknowledge(set.AckSequence);" },
                new[] { Runtime, "internal static void OnSetReceived(", "StoryQuestItemView.TryInstallNewer(set.Record)" },
                new[] { Host, "internal static bool Receive(", "sender == recorderHostId" },
                new[] { Host, "internal static bool Receive(", "!report.IsValid" },
                new[] { Host, "internal static bool Receive(", "pending.Count >= QueueCapacity" },
                new[] { Host, "internal static bool Receive(", "!StoryQuestItemPolicy.IsRecordItem(report.ItemId)" },
                new[] { Host, "internal static bool Receive(", "reports >= MemberReportCapacity || fromSender >= PerMemberReportCapacity" },
                new[] { Host, "internal static bool Observe(", "deferred.Add(next);" },
                new[] { "Multiplayer/Progression/StoryQuestItemView.cs", "internal static bool TryInstallNewer(", "record.Revision <= held.Revision" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Message, "internal byte[] Encode(", "writer.Write", "13" },
                new[] { Message, "internal static bool TryDecode(", "reader.Read", "13" },
                new[] { Policy, "private static readonly StoryQuestItemKindRow[] Rows", "new StoryQuestItemKindRow", "2" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A report only queues a notice: the receive path writes neither the record nor the view,
                // and a member's record frame is never relayed.
                new[] { Runtime, "internal static void OnReportReceived(", "StoryQuestItemView", "Install" },
                new[] { Host, "internal static bool Receive(", "recorder.Judge", "Install", "RecordHostObservation" },
                new[] { Transport, "private void HandleStoryQuestItem(", "StoryQuestItemView", "Install", "BroadcastBinary" }
            },
            // file pins
            new[]
            {
                new[] { "Network/Steam/SteamP2PManager.cs", "case Op.StoryItemRecord: HandleStoryQuestItem(senderID, ref reader); break;" },
                new[] { Message, "internal const byte Version = 1;" },
                new[] { Message, "internal const int MaximumBodyBytes = SetBodyOverhead + StoryQuestItemRecordCodec.MaximumEncodedBytes;" },
                new[] { Host, "internal const int QueueCapacity = 64;" },
                new[] { "Multiplayer/Persistence/StoryQuestItemRecord.cs", "public const int MaximumEntries = 128;" },
                new[] { "Multiplayer/Persistence/StoryQuestItemRecord.cs", "public const int MaximumItemIdBytes = 64;" }
            },
            // transport members in SteamP2PManager.cs: this lane's writer and reader are in SteamP2PManager.StoryQuestItems.cs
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
