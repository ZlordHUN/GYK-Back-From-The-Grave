using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateBaselineEnvelopePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = StateBaselineEnvelopePayloadId,
                    PrimaryFile = "Multiplayer/Session/StateBaselineMessage.cs",
                    CaptureSiteToken = "private StateBaselineMessage(",
                    CodecSiteToken = "public static byte[] Write(StateBaselineMessage message)",
                    MemberTypeName = "StateBaselineMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.LocalDerived },
                    BuildRules = BuildStateBaselineEnvelopeRules
                },
                new PayloadDefinition
                {
                    Id = StateReceiverReadyPayloadId,
                    PrimaryFile = "Multiplayer/Session/StateReceiverReady.cs",
                    CaptureSiteToken = "private StateReceiverReady(",
                    CodecSiteToken = "public static byte[] Write(StateReceiverReady record)",
                    MemberTypeName = "StateReceiverReady",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildStateReceiverReadyRules
                }
            };
        }

        private static StateFieldRule[] BuildStateBaselineEnvelopeRules()
        {
            const string messageFile = "Multiplayer/Session/StateBaselineMessage.cs";
            const string codecFile = "Multiplayer/Session/StateBaselineCodec.cs";
            return new[]
            {
                BaselineEnvelopeWire("Request", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "Request = request;", "writer.Write(message.Request.LobbyId);", messageFile, codecFile),
                BaselineEnvelopeWire("Kind", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "Kind = kind;", "writer.Write((byte)message.Kind);", messageFile, codecFile),
                BaselineEnvelopeWire("Sequence", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "Sequence = sequence;", "writer.Write(message.Sequence);", messageFile, codecFile),
                BaselineEnvelopeWire("IsSnapshot", StateOwnershipKind.Derived,
                    StateFieldLane.LocalDerived, false, StateFieldDisposition.RecomputeLocally,
                    "public bool IsSnapshot =>", string.Empty, messageFile, string.Empty),
                BaselineEnvelopeWire("IsApplied", StateOwnershipKind.Derived,
                    StateFieldLane.LocalDerived, false, StateFieldDisposition.RecomputeLocally,
                    "public bool IsApplied =>", string.Empty, messageFile, string.Empty),
                BaselineEnvelopeWire("IsStale", StateOwnershipKind.Derived,
                    StateFieldLane.LocalDerived, false, StateFieldDisposition.RecomputeLocally,
                    "public bool IsStale =>", string.Empty, messageFile, string.Empty),
                BaselineEnvelopeWire("SnapshotKind", StateOwnershipKind.Derived,
                    StateFieldLane.LocalDerived, false, StateFieldDisposition.RecomputeLocally,
                    "public StateBaselineKind SnapshotKind =>", string.Empty, messageFile, string.Empty),
                BaselineEnvelopeWire("payload", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "payload = sourcePayload == null ? null :", "message.CopyPayload()", messageFile, codecFile),
                BaselineEnvelopeWire("digest", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "digest = (byte[])sourceDigest.Clone();", "writer.WriteRaw(message.CopyDigest());", messageFile, codecFile)
            };
        }

        private static StateFieldRule[] BuildStateReceiverReadyRules()
        {
            const string recordFile = "Multiplayer/Session/StateReceiverReady.cs";
            const string codecFile = "Multiplayer/Session/StateReceiverReadyCodec.cs";
            return new[]
            {
                BaselineEnvelopeWire("LobbyId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "LobbyId = lobby;", "writer.Write(record.LobbyId);", recordFile, codecFile),
                BaselineEnvelopeWire("HostSteamId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "HostSteamId = host;", "writer.Write(record.HostSteamId);", recordFile, codecFile),
                BaselineEnvelopeWire("SessionEpoch", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "SessionEpoch = epoch;", "writer.Write(record.SessionEpoch);", recordFile, codecFile),
                BaselineEnvelopeWire("ActorSteamId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "ActorSteamId = actor;", "writer.Write(record.ActorSteamId);", recordFile, codecFile),
                BaselineEnvelopeWire("RequestId", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, true, StateFieldDisposition.ConsumeAsFraming,
                    "RequestId = request;", "writer.Write(record.RequestId);", recordFile, codecFile)
            };
        }

        private static StateFieldRule BaselineEnvelopeWire(string name, StateOwnershipKind ownership,
            StateFieldLane lane, bool serialized, StateFieldDisposition disposition,
            string captureToken, string codecToken, string captureFile, string codecFile)
        {
            return Rule(name, ownership, lane, serialized, disposition,
                StateFieldAnchor.BaselineEnvelopeWireField, name,
                captureToken, codecToken, string.Empty, captureFile, codecFile, string.Empty);
        }
    }
}
