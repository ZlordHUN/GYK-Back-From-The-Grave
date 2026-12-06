namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string TradeBodyFile = "Multiplayer/Gameplay/PlayerTradeBodyCodec.cs";
        private const string TradeBodyManager = "Multiplayer/Gameplay/PlayerTradeManager.cs";
        private static PayloadDefinition[] CreateTradeBodyPayloads() => new[]
        {
            new PayloadDefinition { Id = "player-trade-request-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadRequest(", CodecSiteToken = "ReadRequest(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("Invitee", true, "SendRequest(", "ulong Invitee = ReadId(reader);", "HostHandleRequest("),
                    TradeBodyRule("SessionId", false, "SendRequest(", "ulong SessionId = ReadId(reader);", "HostHandleRequest("),
                    TradeBodyRule("ProtocolVersion", false, "SendRequest(", "byte ProtocolVersion = reader.ReadByte();", "HostHandleRequest(")) },
            new PayloadDefinition { Id = "player-trade-accept-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadAccept(", CodecSiteToken = "ReadAccept(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendParticipantPhase(", "ulong SessionId = ReadId(reader);", "HostHandleAccept("),
                    TradeBodyRule("ProtocolVersion", false, "SendParticipantPhase(", "byte ProtocolVersion = reader.ReadByte();", "HostHandleAccept(")) },
            new PayloadDefinition { Id = "player-trade-decline-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadDecline(", CodecSiteToken = "ReadDecline(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendParticipantPhase(", "ulong SessionId = ReadId(reader);", "HostHandleDecline(")) },
            new PayloadDefinition { Id = "player-trade-invite-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadInvite(", CodecSiteToken = "ReadInvite(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "DeliverInvite(", "ulong SessionId = ReadId(reader);", "ReceiveInvite("),
                    TradeBodyRule("Inviter", true, "DeliverInvite(", "ulong Inviter = ReadId(reader);", "ReceiveInvite(")) },
            new PayloadDefinition { Id = "player-trade-begin-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadBegin(", CodecSiteToken = "ReadBegin(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "DeliverBegin(", "ulong SessionId = ReadId(reader);", "ReceiveBegin("),
                    TradeBodyRule("Partner", true, "DeliverBegin(", "ulong Partner = ReadId(reader);", "ReceiveBegin("),
                    TradeBodyRule("EnableMoneyTrading", true, "DeliverBegin(", "byte EnableMoneyTrading = ReadBoolean(reader);", "ReceiveBegin("),
                    TradeBodyRule("ProtocolVersion", false, "DeliverBegin(", "byte ProtocolVersion = reader.ReadByte();", "ReceiveBegin(")) },
            new PayloadDefinition { Id = "player-trade-offer-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadOffer(", CodecSiteToken = "ReadOffer(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendOffer(", "ulong SessionId = ReadId(reader);", "HostHandleOffer("),
                    TradeBodyRule("Revision", false, "SendOffer(", "int Revision = ReadNonnegative(reader);", "HostHandleOffer("),
                    TradeBodyRule("Inventory", true, "SendOffer(", "string Inventory = ReadText(reader, 256 * 1024);", "HostHandleOffer("),
                    TradeBodyRule("OfferCount", false, "SendOffer(", "byte OfferCount = reader.ReadByte();", "HostHandleOffer("),
                    TradeBodyRule("Items", true, "SendOffer(", "ReadItems(reader, OfferCount);", "HostHandleOffer("),
                    TradeBodyRule("Money", true, "SendOffer(", "int Money = ReadMoney(reader);", "HostHandleOffer(")) },
            new PayloadDefinition { Id = "player-trade-cancel-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadCancel(", CodecSiteToken = "ReadCancel(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendCancel(", "ulong SessionId = ReadId(reader);", "HostHandleCancel("),
                    TradeBodyRule("Reason", true, "SendCancel(", "string Reason = ReadText(reader, 256);", "HostHandleCancel(")) },
            new PayloadDefinition { Id = "player-trade-commit-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadCommit(", CodecSiteToken = "ReadCommit(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeOperation },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "DeliverCommit(", "ulong SessionId = ReadId(reader);", "ReceiveCommit("),
                    TradeBodyRule("ExpectedRevision", false, "DeliverCommit(", "int ExpectedRevision = ReadNonnegative(reader);", "ReceiveCommit("),
                    TradeBodyRule("OfferCount", false, "DeliverCommit(", "byte OfferCount = reader.ReadByte();", "ReceiveCommit("),
                    TradeBodyRule("Items", true, "DeliverCommit(", "ReadItems(reader, OfferCount);", "ReceiveCommit("),
                    TradeBodyRule("Money", true, "DeliverCommit(", "int Money = ReadMoney(reader);", "ReceiveCommit(")) },
            new PayloadDefinition { Id = "player-trade-commitack-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadCommitAck(", CodecSiteToken = "ReadCommitAck(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendCommitAck(", "ulong SessionId = ReadId(reader);", "HostHandleCommitAck(")) },
            new PayloadDefinition { Id = "player-trade-cancelsettled-body", PrimaryFile = TradeBodyFile,
                CaptureSiteToken = "ReadCancelSettled(", CodecSiteToken = "ReadCancelSettled(",
                MemberTypeName = string.Empty, RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = () => Rules(
                    TradeBodyRule("SessionId", false, "SendCancelSettled(", "ulong SessionId = ReadId(reader);", "HostHandleCancelSettled(")) },
        };

        private static StateFieldRule TradeBodyRule(string name, bool argument, string capture, string codec, string effect) =>
            Rule(name, StateOwnershipKind.SessionRuntime, argument ? StateFieldLane.AdmittedTradeOperation : StateFieldLane.Envelope,
                true, argument ? StateFieldDisposition.ConsumeAsAdmittedTradeOperation : StateFieldDisposition.ConsumeAsFraming,
                StateFieldAnchor.PlayerTradeBodyField, name, capture, codec, argument ? effect : string.Empty,
                TradeBodyManager, TradeBodyFile, argument ? TradeBodyManager : string.Empty, "Always");
    }
}
