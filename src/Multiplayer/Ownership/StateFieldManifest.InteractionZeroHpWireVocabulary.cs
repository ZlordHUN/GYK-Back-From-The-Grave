using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the InteractionZeroHp frame (opcode 100): the exact eight rules, the one
    /// member-to-host route and the method-local pins that keep it true. A member writes the request, the
    /// host judges it and runs the activity itself; no field of the request is installed.
    /// </summary>
    internal static class InteractionZeroHpWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.cs";
        private const string Receiver = "Multiplayer/World/HostAuthorityInteractionSync.cs";
        private const string Codec = "Multiplayer/World/InteractionTerminalCodec.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.InteractionZeroHpFramePayloadId, StateFieldAnchor.InteractionZeroHpWireField, null,
            new[] { "frame" },
            new[] { "MemberToHost" },
            new[] { "host-validated" },
            null,
            new string[0], new string[0],
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("PayloadLength", 'F'),
                new LaneField("Request.Version", 'F'),
                new LaneField("Request.SessionEpoch", 'F'),
                new LaneField("Request.OperationId", 'F'),
                new LaneField("Request.UniqueId", 'F'),
                new LaneField("Request.ObjectIdLength", 'F'),
                new LaneField("Request.ObjectId", 'F')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                // The sender: an active client relay, a validated stock object, its own session and character.
                new[] { Receiver, "public static bool RelayZeroHpActivity(", "!ShouldRelay(wgo) || !IsClientRelayActive() ||" },
                new[] { Receiver, "public static bool RelayZeroHpActivity(", "!IsValidatedStockGravedSkull(wgo)" },
                new[] { Receiver, "public static bool RelayZeroHpActivity(", "localHandle.SteamId != binding.LocalActorSteamId ||" },
                new[] { Receiver, "public static bool RelayZeroHpActivity(", "InteractionTerminalCodec.TrySerialize(" },
                new[] { Receiver, "public static bool RelayZeroHpActivity(", "SteamP2PManager.Instance?.SendInteractionZeroHpToHost(" },
                new[] { Transport, "public bool SendInteractionZeroHpToHost(", "Op.InteractionZeroHp, (payload?.Length ?? 0) + 8" },
                // The host: its own session and epoch, the sender's character, a budget (charged first, S13i), a ledger, a target on its list, reach.
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "if (!IsSyncEnabled || !IsHost || !IsFeatureConfiguredEnabled()) return;" },
                // The lane budget is charged first, before the decode and the replay check (S13i).
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "EvaluateTerminalRate(senderID.m_SteamID)" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "!DeserializeZeroHp(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "binding.Epoch != sessionEpoch ||" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "senderID.m_SteamID == binding.LocalActorSteamId" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "SteamIdCharacterResolver.TryResolve(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "actorHandle.SteamId != senderID.m_SteamID ||" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "new InteractionTerminalOperationKey(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "InteractionTerminalLedger.IsExactReplay(preflight)" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "!IsValidatedStockGravedSkull(wgo)" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "InteractionAdmissionPolicy.EvaluateReach(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "actorContext.TryEnter(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "ReserveTerminalOperation(" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "wgo.DoZeroHPActivity();" },
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "MarkTerminalReceipt(" },
                new[] { Receiver, "private WorldGameObject ResolveTarget(", "!hostAuthorityObjectIds.Contains(objectId)" },
                // The codec: exact length, version, nonzero ids, a bounded id and a closed list.
                new[] { Codec, "public static bool TryDeserialize(", "payload.Length <= FixedBytes ||" },
                new[] { Codec, "public static bool TryDeserialize(", "payload.Length > MaximumPayloadBytes ||" },
                new[] { Codec, "public static bool TryDeserialize(", "payload[0] != PayloadVersion" },
                new[] { Codec, "public static bool TryDeserialize(", "parsedEpoch == 0UL || parsedOperation == 0UL ||" },
                new[] { Codec, "public static bool TryDeserialize(", "objectIdByteCount > MaximumObjectIdBytes ||" },
                new[] { Codec, "public static bool TryDeserialize(", "payload.Length - offset != objectIdByteCount" },
                new[] { Codec, "public static bool TryDeserialize(", "!IsAcceptedObjectId(parsedObjectId, acceptedObjectIds)" },
                new[] { Codec, "public static bool TrySerialize(", "sessionEpoch == 0UL || operationId == 0UL ||" },
                new[] { Codec, "public static bool TrySerialize(", "!IsAcceptedObjectId(objectId, acceptedObjectIds)" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Transport, "public bool SendInteractionZeroHpToHost(", "w.Write", "1" },
                new[] { Codec, "public static bool TryDeserialize(", "ReadUInt64", "3" },
                new[] { Codec, "public static bool TrySerialize(", "WriteUInt64", "3" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // The host never answers, relays or forwards a request.
                new[] { Receiver, "private void OnInteractionZeroHpReceived(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" }
            },
            // file pins
            new[]
            {
                new[] { Transport, "case Op.InteractionZeroHp: HandleInteractionZeroHpMessage(senderID, ref reader); break;" },
                // The handler reads the length-prefixed payload under the codec's largest body (91 bytes, S13i) and hands it to the one subscriber event.
                new[] { Transport, "InteractionTerminalCodec.MaximumPayloadBytes, out byte[] payload" },
                new[] { Codec, "public const byte PayloadVersion = 2;" },
                new[] { Codec, "public const int MaximumObjectIdBytes = 64;" },
                new[] { Receiver, "private const string StockObjectId = \"graved_skull\";" }
            },
            // transport members in SteamP2PManager.cs: none beyond the sender and the dispatch case above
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
