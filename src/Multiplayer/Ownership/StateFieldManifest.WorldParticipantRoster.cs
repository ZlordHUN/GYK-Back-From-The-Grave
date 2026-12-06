using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateWorldParticipantRosterPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WorldParticipantRosterPayloadId, PrimaryFile = "Network/Steam/WorldParticipantRosterCodec.cs",
                CaptureSiteToken = "internal static byte[] Write(", CodecSiteToken = "internal static bool TryRead(",
                MemberTypeName = "WorldParticipantRoster", RequiresMemberCoverage = true,
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.HostSessionMembership },
                BuildRules = BuildWorldParticipantRosterRules
            }
        };
        private static StateFieldRule[] BuildWorldParticipantRosterRules() => Rules(
            ParticipantField("LobbyId", "LobbyId = lobby,", "writer.Write(session.LobbyId);"),
            ParticipantField("HostSteamId", "HostSteamId = host,", "writer.Write(session.HostSteamId);"),
            ParticipantField("SessionEpoch", "SessionEpoch = epoch,", "writer.Write(session.Epoch);"),
            ParticipantField("Revision", "Revision = revision,", "writer.Write(revision);"),
            ParticipantField("Actors", "Actors = actors", "writer.Write(frozen[i]);"));
        private static StateFieldRule ParticipantField(string name, string capture, string codec) =>
            Rule(name, StateOwnershipKind.SessionRuntime,
                name == "Actors" ? StateFieldLane.HostSessionMembership : StateFieldLane.Envelope, true,
                name == "Actors" ? StateFieldDisposition.InstallHostSessionMembership : StateFieldDisposition.ConsumeAsFraming,
                StateFieldAnchor.WorldParticipantRosterField, name, capture, codec,
                name == "Actors" ? "foreach (ulong incoming in nextPeers) AddPeer(incoming);" : string.Empty,
                "Network/Steam/WorldParticipantRosterCodec.cs", "Network/Steam/WorldParticipantRosterCodec.cs",
                name == "Actors" ? "Network/Steam/WorldPresentationMembership.cs" : string.Empty);
    }

    internal static class WorldParticipantRosterVocabulary
    {
        private static readonly string[] Fields = { "LobbyId", "HostSteamId", "SessionEpoch", "Revision", "Actors" };
        private static readonly string[] Capture = { "LobbyId = lobby,", "HostSteamId = host,", "SessionEpoch = epoch,", "Revision = revision,", "Actors = actors" };
        private static readonly string[] Codec = { "writer.Write(session.LobbyId);", "writer.Write(session.HostSteamId);", "writer.Write(session.Epoch);", "writer.Write(revision);", "writer.Write(frozen[i]);" };
        internal static bool IsPayload(string payload) => string.Equals(payload, StateFieldManifest.WorldParticipantRosterPayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string name) => Array.IndexOf(Fields, name) >= 0;
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in rules ?? new StateFieldRule[0])
            {
                int i = rule == null ? -1 : Array.IndexOf(Fields, rule.FieldName);
                if (i < 0 || !seen.Add(rule.FieldName)) { result.Add(Failure(rule?.FieldName, "unknown or repeated roster field")); continue; }
                if (rule.Ownership != StateOwnershipKind.SessionRuntime || !rule.Serialized ||
                    rule.Lane != (i == 4 ? StateFieldLane.HostSessionMembership : StateFieldLane.Envelope) ||
                    rule.Disposition != (i == 4 ? StateFieldDisposition.InstallHostSessionMembership : StateFieldDisposition.ConsumeAsFraming) ||
                    rule.AnchorKind != StateFieldAnchor.WorldParticipantRosterField || rule.AnchorName != rule.FieldName ||
                    rule.CaptureToken != Capture[i] || rule.CodecToken != Codec[i] ||
                    rule.CaptureFile != "Network/Steam/WorldParticipantRosterCodec.cs" || rule.CodecFile != rule.CaptureFile ||
                    rule.InstallFile != (i == 4 ? "Network/Steam/WorldPresentationMembership.cs" : "") ||
                    rule.InstallToken != (i == 4 ? "foreach (ulong incoming in nextPeers) AddPeer(incoming);" : "") || !string.IsNullOrEmpty(rule.SerializationCondition))
                    result.Add(Failure(rule.FieldName, "roster owner, lane or source site changed"));
            }
            foreach (string field in Fields) if (!seen.Contains(field)) result.Add(Failure(field, "missing required roster member"));
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateRecordType(string payload, Type type)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            if (type == null || !type.IsSealed || type.FullName != "GraveyardKeeperCoop.Network.WorldParticipantRoster" || type.BaseType != typeof(object))
                result.Add(Failure("type", "exact sealed roster record required"));
            if (type == null) return result.ToArray();
            FieldInfo[] fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fields.Length != 5) result.Add(Failure("shape", "exact five-field shape required"));
            foreach (var field in fields)
                if (!IsField(field.Name) || field.FieldType != (field.Name == "Actors" ? typeof(ulong[]) : typeof(ulong)) || !field.IsAssembly || field.IsInitOnly)
                    result.Add(Failure(field.Name, "unknown or mistyped member"));
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            string codec = read?.Invoke("Network/Steam/WorldParticipantRosterCodec.cs") ?? "";
            string transport = read?.Invoke("Network/Steam/SteamP2PManager.RunningGameJoin.cs") ?? "";
            string sink = read?.Invoke("Network/Steam/WorldPresentationMembership.cs") ?? "";
            Require(codec, "internal static byte[] Write(", "TrySnapshot(() => actors.Count", result);
            Require(codec, "internal static bool TryRead(", "!EnsureCoverage()", result);
            Require(sink, "internal bool ApplyHostRoster(", "generation != mutationGeneration", result);
            Require(sink, "internal bool ApplyHostRoster(", "RosterEquals(frozen)", result);
            Require(sink, "internal bool ApplyHostRoster(", "foreach (ulong incoming in nextPeers) AddPeer(incoming);", result);
            Require(sink, "private void AddPeer(", "!peers.Add(peerSteamId)", result);
            Require(sink, "private void AddPeer(", "peerLifetimes[peerSteamId] = new object();", result);
            Require(sink, "internal bool TryBuildHostRoster(", "WorldParticipantRosterCodec.EnsureCoverage()", result);
            Require(transport, "private void BroadcastWorldParticipantRoster()", "IsWorldRosterSendProofCurrent", result);
            Require(transport, "private void ApplyWorldParticipantRoster(", "!ReferenceEquals(pendingWorldParticipantRoster, pending)", result);
            Require(transport, "private void RetryPendingWorldParticipantRoster()", "!IsWorldRosterClientProofCurrent(session, lobby)", result);
            Require(transport, "private void DeferWorldParticipantRoster(", "!ReferenceEquals(pendingWorldParticipantRoster, existing)", result);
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
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.WorldParticipantRosterPayloadId, field ?? "", message);
    }
}
