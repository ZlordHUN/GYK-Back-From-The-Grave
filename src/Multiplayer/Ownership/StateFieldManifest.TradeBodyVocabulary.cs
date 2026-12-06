using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Independent scalar wire vocabulary; a field being classified is not an item grant.
    internal static class PlayerTradeBodyVocabulary
    {
        private const string Codec = "Multiplayer/Gameplay/PlayerTradeBodyCodec.cs";
        private const string Manager = "Multiplayer/Gameplay/PlayerTradeManager.cs";
        private static readonly Dictionary<byte, string> Names = new Dictionary<byte, string>
        { [0] = "request", [2] = "accept", [3] = "decline", [1] = "invite", [4] = "begin", [5] = "offer", [7] = "cancel", [8] = "commit", [9] = "commitack", [10] = "cancelsettled" };
        private static readonly Dictionary<string, string[]> Rows = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["player-trade-request-body"] = new[] {
                "Invitee|argument|SendRequest(|ulong Invitee = ReadId(reader);|HostHandleRequest(",
                "SessionId|frame|SendRequest(|ulong SessionId = ReadId(reader);|HostHandleRequest(",
                "ProtocolVersion|frame|SendRequest(|byte ProtocolVersion = reader.ReadByte();|HostHandleRequest(" },
            ["player-trade-accept-body"] = new[] {
                "SessionId|frame|SendParticipantPhase(|ulong SessionId = ReadId(reader);|HostHandleAccept(",
                "ProtocolVersion|frame|SendParticipantPhase(|byte ProtocolVersion = reader.ReadByte();|HostHandleAccept(" },
            ["player-trade-decline-body"] = new[] {
                "SessionId|frame|SendParticipantPhase(|ulong SessionId = ReadId(reader);|HostHandleDecline(" },
            ["player-trade-invite-body"] = new[] {
                "SessionId|frame|DeliverInvite(|ulong SessionId = ReadId(reader);|ReceiveInvite(",
                "Inviter|argument|DeliverInvite(|ulong Inviter = ReadId(reader);|ReceiveInvite(" },
            ["player-trade-begin-body"] = new[] {
                "SessionId|frame|DeliverBegin(|ulong SessionId = ReadId(reader);|ReceiveBegin(",
                "Partner|argument|DeliverBegin(|ulong Partner = ReadId(reader);|ReceiveBegin(",
                "EnableMoneyTrading|argument|DeliverBegin(|byte EnableMoneyTrading = ReadBoolean(reader);|ReceiveBegin(",
                "ProtocolVersion|frame|DeliverBegin(|byte ProtocolVersion = reader.ReadByte();|ReceiveBegin(" },
            ["player-trade-offer-body"] = new[] {
                "SessionId|frame|SendOffer(|ulong SessionId = ReadId(reader);|HostHandleOffer(",
                "Revision|frame|SendOffer(|int Revision = ReadNonnegative(reader);|HostHandleOffer(",
                "Inventory|argument|SendOffer(|string Inventory = ReadText(reader, 256 * 1024);|HostHandleOffer(",
                "OfferCount|frame|SendOffer(|byte OfferCount = reader.ReadByte();|HostHandleOffer(",
                "Items|argument|SendOffer(|ReadItems(reader, OfferCount);|HostHandleOffer(",
                "Money|argument|SendOffer(|int Money = ReadMoney(reader);|HostHandleOffer(" },
            ["player-trade-cancel-body"] = new[] {
                "SessionId|frame|SendCancel(|ulong SessionId = ReadId(reader);|HostHandleCancel(",
                "Reason|argument|SendCancel(|string Reason = ReadText(reader, 256);|HostHandleCancel(" },
            ["player-trade-commit-body"] = new[] {
                "SessionId|frame|DeliverCommit(|ulong SessionId = ReadId(reader);|ReceiveCommit(",
                "ExpectedRevision|frame|DeliverCommit(|int ExpectedRevision = ReadNonnegative(reader);|ReceiveCommit(",
                "OfferCount|frame|DeliverCommit(|byte OfferCount = reader.ReadByte();|ReceiveCommit(",
                "Items|argument|DeliverCommit(|ReadItems(reader, OfferCount);|ReceiveCommit(",
                "Money|argument|DeliverCommit(|int Money = ReadMoney(reader);|ReceiveCommit(" },
            ["player-trade-commitack-body"] = new[] {
                "SessionId|frame|SendCommitAck(|ulong SessionId = ReadId(reader);|HostHandleCommitAck(" },
            ["player-trade-cancelsettled-body"] = new[] {
                "SessionId|frame|SendCancelSettled(|ulong SessionId = ReadId(reader);|HostHandleCancelSettled(" },
        };
        internal static bool HasPhase(byte phase) => Names.ContainsKey(phase);
        internal static string Payload(byte phase) => Names.TryGetValue(phase, out string name) ? "player-trade-" + name + "-body" : string.Empty;
        internal static bool IsPayload(string id) => id != null && Rows.ContainsKey(id);
        internal static bool IsField(string id, string name, bool argumentOnly = false)
        {
            if (!IsPayload(id)) return false;
            foreach (string row in Rows[id]) { string[] parts = row.Split('|'); if (parts[0] == name) return !argumentOnly || parts[1] == "argument"; }
            return false;
        }
        internal static StateFieldDiagnostic[] ValidateManifest(string id, IList<StateFieldRule> rules)
        {
            var errors = new List<StateFieldDiagnostic>();
            if (!IsPayload(id)) return errors.ToArray();
            if (rules == null || rules.Count != Rows[id].Length) errors.Add(Error(id, "", "scalar field count changed"));
            for (int i = 0; i < Rows[id].Length; i++)
            {
                string[] p = Rows[id][i].Split('|'); bool argument = p[1] == "argument";
                StateFieldRule rule = rules != null && i < rules.Count ? rules[i] : null;
                if (rule == null || rule.FieldName != p[0] || rule.Ownership != StateOwnershipKind.SessionRuntime ||
                    rule.Lane != (argument ? StateFieldLane.AdmittedTradeOperation : StateFieldLane.Envelope) ||
                    rule.Disposition != (argument ? StateFieldDisposition.ConsumeAsAdmittedTradeOperation : StateFieldDisposition.ConsumeAsFraming) ||
                    rule.AnchorKind != StateFieldAnchor.PlayerTradeBodyField || rule.AnchorName != p[0] || !rule.Serialized ||
                    rule.CaptureFile != Manager || rule.CaptureToken != p[2] || rule.CodecFile != Codec || rule.CodecToken != p[3] ||
                    rule.InstallFile != (argument ? Manager : string.Empty) || rule.InstallToken != (argument ? p[4] : string.Empty) ||
                    rule.SerializationCondition != "Always") errors.Add(Error(id, p[0], "trade field order, ownership or capture/codec/effect site changed"));
            }
            return errors.ToArray();
        }

        private static readonly Dictionary<string, string> Readers = new Dictionary<string, string>
        { ["player-trade-request-body"] = "ReadRequest(", ["player-trade-accept-body"] = "ReadAccept(", ["player-trade-decline-body"] = "ReadDecline(", ["player-trade-invite-body"] = "ReadInvite(", ["player-trade-begin-body"] = "ReadBegin(", ["player-trade-offer-body"] = "ReadOffer(", ["player-trade-cancel-body"] = "ReadCancel(", ["player-trade-commit-body"] = "ReadCommit(", ["player-trade-commitack-body"] = "ReadCommitAck(", ["player-trade-cancelsettled-body"] = "ReadCancelSettled(" };

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(string id, Func<string, string> read)
        {
            var errors = new List<StateFieldDiagnostic>();
            if (!IsPayload(id)) return errors.ToArray();
            string source = read?.Invoke(Codec);
            string body = MethodBody(source, "private static void " + Readers[id]);
            int after = 0;
            foreach (string row in Rows[id])
            {
                string token = row.Split('|')[3];
                int at = body.IndexOf(token, after, StringComparison.Ordinal);
                if (at < 0) errors.Add(Error(id, row.Split('|')[0], "field read moved out of its exact decoder/order"));
                else after = at + token.Length;
            }
            return errors.ToArray();
        }

        private static string MethodBody(string source, string marker)
        {
            if (source == null) return string.Empty;
            int at = source.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return string.Empty;
            int start = source.IndexOf('{', at), depth = 0;
            if (start < 0) return string.Empty;
            for (int i = start; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
            }
            return string.Empty;
        }

        private static StateFieldDiagnostic Error(string id, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, id, field, message);
    }
}
