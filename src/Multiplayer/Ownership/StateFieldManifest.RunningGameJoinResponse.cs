using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateRunningGameJoinResponsePayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = RunningGameJoinResponsePayloadId,
                PrimaryFile = "Network/Steam/RunningGameJoinCodec.cs",
                CaptureSiteToken = "internal static byte[] WriteResponse(",
                CodecSiteToken = "internal static bool TryReadResponse(",
                MemberTypeName = "RunningGameJoinResponse", RequiresMemberCoverage = true,
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = BuildRunningGameJoinResponseRules
            }
        };

        private static StateFieldRule[] BuildRunningGameJoinResponseRules()
        {
            const string file = "Network/Steam/RunningGameJoinCodec.cs";
            return Rules(
                JoinResponseField("LobbyId", "LobbyId = lobbyId,", "writer.Write(lobbyId);", file),
                JoinResponseField("HostSteamId", "HostSteamId = hostSteamId,", "writer.Write(hostSteamId);", file),
                JoinResponseField("SessionEpoch", "SessionEpoch = epoch,", "writer.Write(epoch);", file),
                JoinResponseField("RequestId", "RequestId = requestId,", "writer.Write(requestId);", file),
                JoinResponseField("ActorSteamId", "ActorSteamId = actorSteamId,", "writer.Write(actorSteamId);", file),
                JoinResponseField("Status", "Status = status,", "writer.Write((byte)status);", file),
                JoinResponseField("DropSerialHighWater", "DropSerialHighWater = dropSerialHighWater,",
                    "writer.Write(dropSerialHighWater);", file),
                JoinResponseField("Attempt", "Attempt = attempt", "writer.WriteRaw(descriptor)", file));
        }

        private static StateFieldRule JoinResponseField(string name, string capture, string codec, string file) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.RunningGameJoinResponseField,
                name, capture, codec, string.Empty, file, file, string.Empty,
                name == "Attempt" ? "Accepted only; classified WorldEntryLoadAttempt"
                    : name == "DropSerialHighWater" ? "Always written; nonzero only with Accepted"
                    : "Always");
    }

    // This vocabulary is independent of the rule factory. A new/moved/mistyped
    // record member or an ownership/site re-declaration must be reviewed.
    internal static class RunningGameJoinResponseVocabulary
    {
        private const string Codec = "Network/Steam/RunningGameJoinCodec.cs";
        private const string Transport = "Network/Steam/SteamP2PManager.RunningGameJoin.cs";
        private static readonly string[] Names =
            { "LobbyId", "HostSteamId", "SessionEpoch", "RequestId", "ActorSteamId", "Status", "DropSerialHighWater", "Attempt" };
        private static readonly string[] Captures =
            { "lobbyId,", "hostSteamId,", "epoch,", "requestId,", "actorSteamId,", "status,", "dropSerialHighWater,", "attempt" };
        private static readonly string[] Writes =
            { "writer.Write(lobbyId);", "writer.Write(hostSteamId);", "writer.Write(epoch);",
              "writer.Write(requestId);", "writer.Write(actorSteamId);", "writer.Write((byte)status);",
              "writer.Write(dropSerialHighWater);", "writer.WriteRaw(descriptor)" };
        // The descriptor follows an accepted status alone; the host's drop-serial
        // mark is always written and is nonzero for an accepted status alone.
        private static readonly string[] Conditions =
            { "Always", "Always", "Always", "Always", "Always", "Always",
              "Always written; nonzero only with Accepted", "Accepted only; classified WorldEntryLoadAttempt" };

        internal static bool IsPayload(string payload) => string.Equals(payload,
            StateFieldManifest.RunningGameJoinResponsePayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string field) => Array.IndexOf(Names, field) >= 0;

        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (StateFieldRule rule in rules ?? new StateFieldRule[0])
            {
                int i = rule == null ? -1 : Array.IndexOf(Names, rule.FieldName);
                if (i < 0 || !seen.Add(rule.FieldName))
                { result.Add(Failure(payload, rule?.FieldName, "unknown or repeated response field")); continue; }
                if (rule.Ownership != StateOwnershipKind.SessionRuntime || rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.RunningGameJoinResponseField || rule.AnchorName != rule.FieldName ||
                    rule.CaptureFile != Codec || rule.CodecFile != Codec || !string.IsNullOrEmpty(rule.InstallFile) ||
                    !string.IsNullOrEmpty(rule.InstallToken) || rule.CaptureToken != Names[i] + " = " + Captures[i] ||
                    rule.CodecToken != Writes[i] || rule.SerializationCondition != Conditions[i])
                result.Add(Failure(payload, rule.FieldName, "response owner, lane, site or conditional child changed"));
            }
            foreach (string name in Names)
                if (!seen.Contains(name)) result.Add(new StateFieldDiagnostic(
                    StateFieldDiagnosticCode.MemberWithoutRule, payload, name, "required response member missing"));
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payload, Type type)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            if (type == null || type.FullName != "GraveyardKeeperCoop.Network.RunningGameJoinResponse" ||
                !type.IsSealed || type.BaseType != typeof(object))
                result.Add(Failure(payload, "type", "exact sealed response record required"));
            if (type == null) return result.ToArray();
            FieldInfo[] fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fields.Length != Names.Length) result.Add(Failure(payload, "shape", "exact eight-member response required"));
            foreach (FieldInfo field in fields)
            {
                int i = Array.IndexOf(Names, field.Name);
                string expected = i == 5 ? "GraveyardKeeperCoop.Network.RunningGameJoinResponseStatus" :
                    i == 7 ? "GraveyardKeeperCoop.Multiplayer.WorldEntryLoadAttempt" :
                    i == 6 ? "System.UInt32" : "System.UInt64";
                if (i < 0 || field.FieldType.FullName != expected || !field.IsAssembly || field.IsInitOnly)
                    result.Add(Failure(payload, field.Name, "unknown, moved or mistyped response member"));
            }
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            string codec = read?.Invoke(Codec) ?? string.Empty;
            string transport = read?.Invoke(Transport) ?? string.Empty;
            Require(codec, "internal static byte[] WriteResponse(", "!EnsureResponseFieldCoverage()", result);
            Require(codec, "internal static bool TryReadResponse(", "!EnsureResponseFieldCoverage()", result);
            Require(codec, "internal static bool TryReadResponse(", "descriptorLength != reader.Remaining", result);
            Require(codec, "internal static bool TryReadResponse(", "IsPairAttempt(attempt, lobbyId, hostSteamId, epoch, actorSteamId)", result);
            // The host's drop-serial mark: written always and refused on a non-accepted status; read from the
            // host's ledger when a response is sent and admitted by the joiner inside the proven accepted one.
            Require(codec, "internal static byte[] WriteResponse(", "writer.Write(dropSerialHighWater);", result);
            Require(codec, "internal static bool TryReadResponse(",
                "dropSerialHighWater != 0U && status != RunningGameJoinResponseStatus.Accepted", result);
            Require(transport, "private void SendRunningGameJoinResponse(",
                "ReadDropSerialHighWater(accepted.Session, accepted.Peer.m_SteamID,", result);
            Require(transport, "internal void HandleRunningGameJoinResponse(",
                "AdmitDropSerialHighWater(session, response.ActorSteamId, response.DropSerialHighWater);", result);
            Require(transport, "internal void HandleRunningGameJoinResponse(", "IsRunningJoinResponseClientProofCurrent(session, lobby, pending)", result);
            Require(transport, "private void QueueRunningGameJoinResponse(", "reliable.TryQueueGuardedBatch", result);
            Require(transport, "private void QueueRunningGameJoinResponse(", "IsRunningJoinResponseHostProofCurrent(session, lobby, reliable, peer, accepted)", result);
            Require(transport, "private void RaiseRunningGameJoinResolved(", "foreach (Action<RunningGameJoinResponse> handler", result);
            Require(transport, "private void RaiseRunningGameJoinResolved(", "handler(new RunningGameJoinResponse", result);
            return result.ToArray();
        }

        private static void Require(string source, string marker, string token, List<StateFieldDiagnostic> result)
        {
            int start = source.IndexOf(marker, StringComparison.Ordinal);
            int open = start < 0 ? -1 : source.IndexOf('{', start);
            int end = -1, depth = 0;
            if (open >= 0) for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) { end = i; break; }
            }
            if (end < 0 || source.Substring(start, end - start + 1).IndexOf(token, StringComparison.Ordinal) < 0)
                result.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.EvidenceTokenMissing,
                    StateFieldManifest.RunningGameJoinResponsePayloadId, marker, "missing method-local binding: " + token));
        }

        private static StateFieldDiagnostic Failure(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field ?? string.Empty, message);
    }
}
