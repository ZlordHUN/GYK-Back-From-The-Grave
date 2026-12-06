namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string TradeReadyStateFile = "Multiplayer/Gameplay/PlayerTradeReadyState.cs";
        private const string TradeReadinessCodecFile = "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs";
        private const string TradeReadinessGateFile = "Multiplayer/Gameplay/PlayerTradeReadinessGate.cs";
        private const string TradeReadinessManagerFile = "Multiplayer/Gameplay/PlayerTradeManager.cs";

        private static PayloadDefinition[] CreateTradeReadinessPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerTradeReadyStatePayloadId,
                    PrimaryFile = TradeReadyStateFile,
                    CaptureSiteToken = "private PlayerTradeReadyState(",
                    CodecSiteToken = "public static bool TryEncodeState(",
                    MemberTypeName = "PlayerTradeReadyState",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeReadiness },
                    BuildRules = BuildTradeReadyStateRules
                },
                new PayloadDefinition
                {
                    Id = PlayerTradeReadyRequestPayloadId,
                    PrimaryFile = TradeReadinessCodecFile,
                    CaptureSiteToken = "TryEncodeRequest(",
                    CodecSiteToken = "public static bool TryEncodeRequest(",
                    MemberTypeName = string.Empty,
                    RequiresMemberCoverage = false,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedTradeReadiness },
                    BuildRules = BuildTradeReadyRequestRules
                }
            };
        }

        private static StateFieldRule[] BuildTradeReadyStateRules()
        {
            return Rules(
                TradeReadyStateFraming("SessionId", "SessionId = sessionId;", "writer.Write(state.SessionId);"),
                TradeReadyStateFraming("StateVersion", "StateVersion = stateVersion;", "writer.Write(state.StateVersion);"),
                TradeReadyStateFraming("RequestSequence", "RequestSequence = requestSequence;", "writer.Write(state.RequestSequence);"),
                TradeReadyStateFraming("OwnRevision", "OwnRevision = ownRevision;", "writer.Write(state.OwnRevision);"),
                TradeReadyStateFraming("PartnerRevision", "PartnerRevision = partnerRevision;", "writer.Write(state.PartnerRevision);"),
                TradeReadyStateConsent("OwnReady", "OwnReady = ownReady;", "writer.Write(state.OwnReady ? (byte)1 : (byte)0);", "IsReady = state.OwnReady;"),
                TradeReadyStateConsent("PartnerReady", "PartnerReady = partnerReady;", "writer.Write(state.PartnerReady ? (byte)1 : (byte)0);", "PartnerReady = state.PartnerReady;"));
        }

        private static StateFieldRule[] BuildTradeReadyRequestRules()
        {
            return Rules(
                TradeReadyRequestFraming("SessionId", "ulong requestedSession = localSessionId;", "writer.Write(sessionId);"),
                TradeReadyRequestFraming("Sequence", "out int sequence)", "writer.Write(sequence);"),
                TradeReadyRequestFraming("OwnRevision", "int requestedOwnRevision = localRevision;", "writer.Write(ownRevision);"),
                TradeReadyRequestFraming("PartnerRevision", "int requestedPartnerRevision = remoteRevision;", "writer.Write(partnerRevision);"),
                TradeReadyRequestConsent("Ready", "bool ready = requestedGate != null && !requestedGate.IsReady;", "writer.Write(ready ? (byte)1 : (byte)0);"));
        }

        private static StateFieldRule TradeReadyStateFraming(string name, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.PlayerTradeReadinessWireField, name,
                capture, codec, string.Empty, TradeReadyStateFile, TradeReadinessCodecFile, string.Empty, "Always");
        }

        private static StateFieldRule TradeReadyStateConsent(string name, string capture, string codec, string install)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedTradeReadiness, true,
                StateFieldDisposition.ConsumeAsAdmittedTradeReadiness, StateFieldAnchor.PlayerTradeReadinessWireField, name,
                capture, codec, install, TradeReadyStateFile, TradeReadinessCodecFile, TradeReadinessGateFile, "Always");
        }

        private static StateFieldRule TradeReadyRequestFraming(string name, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.PlayerTradeReadinessWireField, name,
                capture, codec, string.Empty, TradeReadinessManagerFile, TradeReadinessCodecFile, string.Empty, "Always");
        }

        private static StateFieldRule TradeReadyRequestConsent(string name, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedTradeReadiness, true,
                StateFieldDisposition.ConsumeAsAdmittedTradeReadiness, StateFieldAnchor.PlayerTradeReadinessWireField, name,
                capture, codec, "trade.Readiness.TrySetReady(", TradeReadinessManagerFile, TradeReadinessCodecFile,
                TradeReadinessManagerFile, "Always");
        }
    }
}
