using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateRunningGameJoinCancelPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = RunningGameJoinCancelPayloadId, PrimaryFile = "Network/Steam/RunningGameJoinCodec.cs",
                CaptureSiteToken = "internal static byte[] WriteCancel(",
                CodecSiteToken = "internal static bool TryReadCancel(",
                RequiredLanes = new[] { StateFieldLane.Envelope }, BuildRules = BuildRunningGameJoinCancelRules
            }
        };
        private static StateFieldRule[] BuildRunningGameJoinCancelRules() => Rules(
            JoinCancelField("Opcode", "Op.RunningGameJoinCancel", "new MsgWriter(Op.RunningGameJoinCancel, CancelBytes)"),
            JoinCancelField("Version", "Version", "writer.Write(Version);"),
            JoinCancelField("LobbyId", "binding.LobbyId", "writer.Write(lobbyId);"),
            JoinCancelField("HostSteamId", "binding.HostSteamId", "writer.Write(hostSteamId);"),
            JoinCancelField("SessionEpoch", "binding.Epoch", "writer.Write(epoch);"),
            JoinCancelField("RequestId", "requestId", "writer.Write(requestId);"),
            JoinCancelField("ActorSteamId", "binding.LocalActorSteamId", "writer.Write(actorSteamId);"),
            JoinCancelField("LoadId", "attempt?.LoadId ?? 0UL", "writer.Write(attempt?.LoadId ?? 0UL);"));
        private static StateFieldRule JoinCancelField(string name, string capture, string codec) =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.RunningGameJoinCancelField,
                name, capture, codec, string.Empty, "Network/Steam/RunningGameJoinCodec.cs",
                "Network/Steam/RunningGameJoinCodec.cs", string.Empty);
    }

    internal static class RunningGameJoinCancelVocabulary
    {
        private static readonly string[] Names =
            { "Opcode", "Version", "LobbyId", "HostSteamId", "SessionEpoch", "RequestId", "ActorSteamId", "LoadId" };
        private static readonly string[] Captures =
            { "Op.RunningGameJoinCancel", "Version", "binding.LobbyId", "binding.HostSteamId", "binding.Epoch",
              "requestId", "binding.LocalActorSteamId", "attempt?.LoadId ?? 0UL" };
        private static readonly string[] Writes =
            { "new MsgWriter(Op.RunningGameJoinCancel, CancelBytes)", "writer.Write(Version);", "writer.Write(lobbyId);",
              "writer.Write(hostSteamId);", "writer.Write(epoch);", "writer.Write(requestId);",
              "writer.Write(actorSteamId);", "writer.Write(attempt?.LoadId ?? 0UL);" };
        internal static bool IsPayload(string payload) => string.Equals(payload,
            StateFieldManifest.RunningGameJoinCancelPayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string name) => Array.IndexOf(Names, name) >= 0;
        internal static bool EnsureCoverage() => StateFieldManifest.Validate(StateFieldManifest.RunningGameJoinCancelPayloadId).Length == 0;
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in rules ?? new StateFieldRule[0])
            {
                int i = rule == null ? -1 : Array.IndexOf(Names, rule.FieldName);
                if (i < 0 || !seen.Add(rule.FieldName)) { result.Add(Failure(rule?.FieldName, "unknown/repeated cancel scalar")); continue; }
                if (rule.Ownership != StateOwnershipKind.SessionRuntime || rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.RunningGameJoinCancelField || rule.AnchorName != rule.FieldName ||
                    rule.CaptureToken != Captures[i] || rule.CodecToken != Writes[i] ||
                    rule.CaptureFile != "Network/Steam/RunningGameJoinCodec.cs" || rule.CodecFile != rule.CaptureFile ||
                    !string.IsNullOrEmpty(rule.InstallFile) || !string.IsNullOrEmpty(rule.InstallToken) ||
                    !string.IsNullOrEmpty(rule.SerializationCondition)) result.Add(Failure(rule.FieldName, "cancel scalar owner or sites changed"));
            }
            foreach (string name in Names) if (!seen.Contains(name)) result.Add(Failure(name, "required cancel scalar missing"));
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            string codec = read?.Invoke("Network/Steam/RunningGameJoinCodec.cs") ?? string.Empty;
            string transport = read?.Invoke("Network/Steam/SteamP2PManager.RunningGameJoin.cs") ?? string.Empty;
            Require(codec, "internal static byte[] WriteCancel(", "!RunningGameJoinCancelVocabulary.EnsureCoverage()", result);
            Require(codec, "internal static bool TryReadCancel(", "!RunningGameJoinCancelVocabulary.EnsureCoverage()", result);
            Require(codec, "internal static bool TryReadCancel(", "loadId = readLoadId;", result);
            Require(transport, "private void SendRunningGameJoinCancel(", "reliable.TryQueueGuardedBatch", result);
            Require(transport, "private void SendRunningGameJoinCancel(", "IsRunningJoinCancelSendProofCurrent", result);
            Require(transport, "internal void HandleRunningGameJoinCancel(", "!RunningGameJoinCancelVocabulary.EnsureCoverage()", result);
            Require(transport, "internal void HandleRunningGameJoinCancel(", "ReferenceEquals(current, accepted)", result);
            return result.ToArray();
        }
        private static void Require(string source, string marker, string token, List<StateFieldDiagnostic> result)
        {
            int start = source.IndexOf(marker, StringComparison.Ordinal), end = -1, depth = 0;
            int open = start < 0 ? -1 : source.IndexOf('{', start);
            if (open >= 0) for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) { end = i; break; }
            }
            if (end < 0 || source.Substring(start, end - start + 1).IndexOf(token, StringComparison.Ordinal) < 0)
                result.Add(Failure(marker, "missing method-local binding " + token));
        }
        private static StateFieldDiagnostic Failure(string field, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.RunningGameJoinCancelPayloadId, field ?? "", message);
    }
}
