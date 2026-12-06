using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string WgoDestroyTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string WgoDestroyCodecFile = "Network/Protocol/InlineFrameCodecs.cs";
        private const string WgoDestroyPatchFile = "Patches/Online/World/WGODestructionPatches.cs";
        private const string WgoDestroySyncFile = "Multiplayer/World/WGODestructionSync.cs";

        // The WGODestroy frame (opcode 21, protocol revision 66) is the version byte, the signed 64-bit
        // unique id, the incarnation the sender means and the actor's steam id, after the opcode. Each
        // scalar after the opcode is a peer-authored edit except the framing ones. A member's destroy is
        // admitted by the host only when the actor is the member itself, the member is admitted to this
        // session and the host holds exactly this incarnation for the object; a stale or foreign destroy
        // changes nothing. The host observes and logs a member's destroy outside its reach and never
        // refuses it for range (product decision of 2026-10-28).
        private static PayloadDefinition[] CreateWgoDestroyPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WgoDestroyFramePayloadId, PrimaryFile = WgoDestroyCodecFile,
                CaptureSiteToken = "Op.WGODestroy",
                CodecSiteToken = "internal static bool TryReadWgoDestroy(ref MsgReader reader, out long uniqueId,",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.AdmittedPeerWorldEdit },
                BuildRules = () => Rules(
                    Rule("Opcode", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.WgoDestroyWireField, "Opcode",
                        "Op.WGODestroy", "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)", string.Empty,
                        WgoDestroyTransportFile, WgoDestroyTransportFile, string.Empty),
                    Rule("Version", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.WgoDestroyWireField, "Version",
                        "internal static byte[] WgoDestroyFields(", "writer.Write(WgoDestroyFrameVersion);", string.Empty,
                        WgoDestroyCodecFile, WgoDestroyCodecFile, string.Empty),
                    Rule("UniqueId", StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                        StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.WgoDestroyWireField, "UniqueId",
                        "WGODestructionSync.Instance?.OnLocalWGODestroyed(__instance.unique_id);",
                        "uniqueId = reader.ReadInt64();", "target.DestroyMe();",
                        WgoDestroyPatchFile, WgoDestroyCodecFile, WgoDestroySyncFile),
                    Rule("Incarnation", StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                        StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.WgoDestroyWireField, "Incarnation",
                        "pendingIncarnations[uniqueId] = incarnation;",
                        "incarnation = reader.ReadUInt32();", "if (IsStaleDestroy(uniqueId, incarnation)) return;",
                        WgoDestroySyncFile, WgoDestroyCodecFile, WgoDestroySyncFile),
                    Rule("Actor", StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                        StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.WgoDestroyWireField, "Actor",
                        "ulong actor = context.Session.LocalActorSteamId;",
                        "actorSteamId = reader.ReadUInt64();", "IsAdmittedMemberDestroy(senderID, uniqueId, incarnation,",
                        WgoDestroySyncFile, WgoDestroyCodecFile, WgoDestroySyncFile))
            }
        };
    }

    /// <summary>
    /// Independent vocabulary for the WGODestroy frame: the exact scalars,
    /// their owner and lane, and the method-local source pins that keep the
    /// authority statement true. A member's destroy is admitted by actor,
    /// membership and incarnation; it is observed, never refused for range.
    /// </summary>
    internal static class WgoDestroyVocabulary
    {
        private const string TransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string CodecFile = "Network/Protocol/InlineFrameCodecs.cs";
        private const string OpcodeCapture = "Op.WGODestroy";
        private const string OpcodeCodec = "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)";
        private const string FrameByteCapture = "internal static byte[] WgoDestroyFields(";
        private const string FrameByteCodec = "writer.Write(WgoDestroyFrameVersion);";
            private const string UniqueIdCapture = "WGODestructionSync.Instance?.OnLocalWGODestroyed(__instance.unique_id);";
        private const string UniqueIdCodec = "uniqueId = reader.ReadInt64();";
        private const string UniqueIdInstall = "target.DestroyMe();";
        private const string IncarnationCapture = "pendingIncarnations[uniqueId] = incarnation;";
        private const string IncarnationCodec = "incarnation = reader.ReadUInt32();";
        private const string IncarnationInstall = "if (IsStaleDestroy(uniqueId, incarnation)) return;";
        private const string ActorCapture = "ulong actor = context.Session.LocalActorSteamId;";
        private const string ActorCodec = "actorSteamId = reader.ReadUInt64();";
        private const string ActorInstall = "IsAdmittedMemberDestroy(senderID, uniqueId, incarnation,";

        internal static bool IsPayload(string payload) => string.Equals(
            payload?.Trim(), StateFieldManifest.WgoDestroyFramePayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string name) =>
            name == "Opcode" || name == "Version" || name == "UniqueId" || name == "Incarnation" || name == "Actor";
        internal static bool IsPeerEditField(string payload, string name, StateFieldAnchor anchor) =>
            IsPayload(payload) && anchor == StateFieldAnchor.WgoDestroyWireField &&
            (name == "UniqueId" || name == "Incarnation" || name == "Actor");

        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>();
            foreach (var r in rules ?? new StateFieldRule[0])
            {
                if (r == null || !IsField(r.FieldName) || !seen.Add(r.FieldName))
                { result.Add(Failure(r?.FieldName, "unknown/repeated destroy scalar")); continue; }
                bool peer = r.FieldName == "UniqueId" || r.FieldName == "Incarnation" || r.FieldName == "Actor";
                bool framing = r.FieldName == "Opcode" || r.FieldName == "Version";
                if (!framing && !peer) continue;
                if (framing)
                {
                    bool opcode = r.FieldName == "Opcode";
                    if (r.Ownership != StateOwnershipKind.SessionRuntime || !r.Serialized ||
                        r.Lane != StateFieldLane.Envelope || r.Disposition != StateFieldDisposition.ConsumeAsFraming ||
                        r.AnchorKind != StateFieldAnchor.WgoDestroyWireField || r.AnchorName != r.FieldName ||
                        r.CaptureToken != (opcode ? OpcodeCapture : FrameByteCapture) ||
                        r.CodecToken != (opcode ? OpcodeCodec : FrameByteCodec) ||
                        r.CaptureFile != (opcode ? TransportFile : CodecFile) ||
                        r.CodecFile != (opcode ? TransportFile : CodecFile) ||
                        !string.IsNullOrEmpty(r.InstallToken) || !string.IsNullOrEmpty(r.InstallFile) ||
                        !string.IsNullOrEmpty(r.SerializationCondition))
                        result.Add(Failure(r.FieldName, "destroy framing drift"));
                    continue;
                }
                string capture = r.FieldName == "UniqueId" ? UniqueIdCapture : r.FieldName == "Incarnation" ? IncarnationCapture : ActorCapture;
                string codec = r.FieldName == "UniqueId" ? UniqueIdCodec : r.FieldName == "Incarnation" ? IncarnationCodec : ActorCodec;
                string install = r.FieldName == "UniqueId" ? UniqueIdInstall : r.FieldName == "Incarnation" ? IncarnationInstall : ActorInstall;
                string captureFile = r.FieldName == "UniqueId" ? "Patches/Online/World/WGODestructionPatches.cs" : "Multiplayer/World/WGODestructionSync.cs";
                if (r.Ownership != StateOwnershipKind.Campaign || !r.Serialized ||
                    r.Lane != StateFieldLane.AdmittedPeerWorldEdit ||
                    r.Disposition != StateFieldDisposition.InstallAdmittedPeerWorldEdit ||
                    r.AnchorKind != StateFieldAnchor.WgoDestroyWireField || r.AnchorName != r.FieldName ||
                    r.CaptureToken != capture || r.CodecToken != codec || r.InstallToken != install ||
                    r.CaptureFile != captureFile ||
                    r.CodecFile != CodecFile ||
                    r.InstallFile != "Multiplayer/World/WGODestructionSync.cs" ||
                    !string.IsNullOrEmpty(r.SerializationCondition))
                    result.Add(Failure(r.FieldName, "destroy owner, lane or source role drift"));
            }
            foreach (string required in new[] { "Opcode", "Version", "UniqueId", "Incarnation", "Actor" })
                if (!seen.Contains(required)) result.Add(Failure("shape", "exact destroy frame scalars required: " + required));
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            string transport = read?.Invoke("Network/Steam/SteamP2PManager.cs") ?? "";
            string codec = read?.Invoke("Network/Protocol/InlineFrameCodecs.cs") ?? "";
            string sync = read?.Invoke("Multiplayer/World/WGODestructionSync.cs") ?? "";
            string patch = read?.Invoke("Patches/Online/World/WGODestructionPatches.cs") ?? "";
            string observer = read?.Invoke("Multiplayer/World/MemberWorldEditObserver.cs") ?? "";
            foreach (var pin in new[]
            {
                // The decoder: exactly the version-2 layout, a positive id, a non-zero incarnation and actor.
                new[] { codec, "internal static bool TryReadWgoDestroy(", "reader.Remaining != WgoDestroyFrameBytes" },
                new[] { codec, "internal static bool TryReadWgoDestroy(", "if (reader.ReadByte() != WgoDestroyFrameVersion) return false;" },
                new[] { codec, "internal static bool TryReadWgoDestroy(", "uniqueId = reader.ReadInt64();" },
                new[] { codec, "internal static bool TryReadWgoDestroy(", "incarnation = reader.ReadUInt32();" },
                new[] { codec, "internal static bool TryReadWgoDestroy(", "actorSteamId = reader.ReadUInt64();" },
                new[] { codec, "internal static bool TryReadWgoDestroy(", "if (uniqueId > 0L && incarnation != 0U && actorSteamId != 0UL) return true;" },
                // All writers emit the same layout through the one field writer.
                new[] { codec, "internal static byte[] WgoDestroyFields(", "writer.Write(WgoDestroyFrameVersion);" },
                new[] { transport, "public void SendWGODestroy(", "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)" },
                new[] { transport, "public void BroadcastWGODestroy(", "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)" },
                new[] { transport, "internal bool TrySendWGODestroy(", "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)" },
                new[] { transport, "internal bool TryBroadcastWGODestroy(", "MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes)" },
                new[] { transport, "private void HandleWGODestroyMessage(", "InlineFrameCodecs.TryReadWgoDestroy(ref reader, out long uniqueId," },
                new[] { transport, "private void HandleWGODestroyMessage(", "OnWGODestroyReceived?.Invoke(senderID, uniqueId, incarnation, actorSteamId);" },
                // Who may author it: capture the receiver's exact transport, actor
                // session and world before callbacks; clients admit only their bound
                // host, and the host admits a member only as its own actor, while
                // admitted, for the incarnation it holds.
                new[] { sync, "private void OnWGODestroyReceived(", "TryCaptureDestroyContext(out DestroyContext context)" },
                new[] { sync, "private void OnWGODestroyReceived(", "if (!context.Host && !IsFromSessionHost(senderID, context.Session))" },
                new[] { sync, "private void OnWGODestroyReceived(", "? !IsAdmittedMemberDestroy(senderID, uniqueId, incarnation, actorSteamId, context)" },
                new[] { sync, "private void OnWGODestroyReceived(", "if (IsStaleDestroy(uniqueId, incarnation)) return;" },
                new[] { sync, "private void OnWGODestroyReceived(", "if (!IsCurrentReceiveContext(context)) return;" },
                new[] { sync, "private void OnWGODestroyReceived(", "context.Transport.BroadcastWGODestroy(uniqueId, incarnation, actorSteamId, senderID);" },
                new[] { sync, "private void OnWGODestroyReceived(", "DestroyWGOLocally(uniqueId, senderID, context);" },
                new[] { sync, "private static bool IsAdmittedMemberDestroy(", "actorSteamId != senderID.m_SteamID" },
                new[] { sync, "private static bool IsAdmittedMemberDestroy(", "IsAdmittedPeer(senderID, context)" },
                new[] { sync, "private static bool IsAdmittedActor(", "actorSteamId == context.Session.HostSteamId" },
                new[] { sync, "public void OnLocalWGODestroyed(", "uniqueId <= 0" },
                new[] { sync, "public void OnLocalWGODestroyed(", "pendingIncarnations[uniqueId] = incarnation;" },
                new[] { sync, "private void DestroyWGOLocally(", "if (!IsCurrentReceiveContext(context))" },
                new[] { sync, "private void DestroyWGOLocally(", "if (!IsCurrentDestroyTarget(" },
                new[] { sync, "private static bool IsCurrentDestroyTarget(", "!ReferenceEquals(MainGame.me, context.Game)" },
                new[] { sync, "private static bool IsCurrentDestroyTarget(", "!ReferenceEquals(context.Game?.player, context.Player)" },
                // Observed, not refused: the observer is a void call just before the destroy, and a player
                // is never a destroy target.
                new[] { sync, "private void DestroyWGOLocally(", "MemberWorldEditObserver.ObserveDestroy(senderID, target);" },
                new[] { sync, "private void DestroyWGOLocally(", "target != null && !target.is_player && target != MainGame.me.player" },
                new[] { sync, "private void DestroyWGOLocally(", "target.DestroyMe();" },
                new[] { patch, "public static bool DestroyMe_Prefix(", "WGODestructionSync.IsProcessingRemote" },
                new[] { patch, "public static bool DestroyMe_Prefix(", "WGODestructionSync.Instance?.OnLocalWGODestroyed(__instance.unique_id);" },
                new[] { observer, "internal static void ObserveDestroy(", "string line = Capture(MemberWorldEditObservation.Destroy, senderID, target);" },
                new[] { observer, "internal static void ObserveDestroy(", "notedDestroyPeers.Add(peer);" },
            })
                if (!ControlFieldSourcePin.ContainsInMethod(pin[0], pin[1], pin[2])) result.Add(Failure(pin[1], "missing method-local guard " + pin[2]));
            return result.ToArray();
        }

        private static StateFieldDiagnostic Failure(string name, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.WgoDestroyFramePayloadId, name ?? "", message);
    }
}
