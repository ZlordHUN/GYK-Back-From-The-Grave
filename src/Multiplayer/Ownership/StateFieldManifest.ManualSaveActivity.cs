using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateManualSaveActivityPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = ManualSaveActivityPayloadId, PrimaryFile = "Multiplayer/Session/ManualSaveActivityCodec.cs",
                CaptureSiteToken = "internal static byte[] Write(bool active)",
                CodecSiteToken = "internal static bool TryRead(ref MsgReader reader, out bool active)",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime },
                BuildRules = () => Rules(
                    Rule("Opcode", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.ManualSaveActivityField, "Opcode",
                        "Op.ManualSaveActivity", "new MsgWriter(Op.ManualSaveActivity, 2)", string.Empty,
                        "Multiplayer/Session/ManualSaveActivityCodec.cs", "Multiplayer/Session/ManualSaveActivityCodec.cs", string.Empty),
                    Rule("Active", StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                        StateFieldDisposition.InstallSenderSession, StateFieldAnchor.ManualSaveActivityField, "Active",
                        "bool active", "writer.Write((byte)(active ? 1 : 0));", "RemoteSaveStartedAt[sender.m_SteamID] = now;",
                        "Multiplayer/Session/ManualSaveActivityCodec.cs", "Multiplayer/Session/ManualSaveActivityCodec.cs",
                        "Multiplayer/Session/ManualSaveIndicatorSync.cs"))
            }
        };
    }

    internal static class ManualSaveActivityVocabulary
    {
        internal static bool IsPayload(string payload) => string.Equals(payload, StateFieldManifest.ManualSaveActivityPayloadId, StringComparison.OrdinalIgnoreCase);
        internal static bool IsField(string name) => name == "Opcode" || name == "Active";
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules)
        {
            var result = new List<StateFieldDiagnostic>();
            if (!IsPayload(payload)) return result.ToArray();
            var seen = new HashSet<string>();
            foreach (var r in rules ?? new StateFieldRule[0])
            {
                if (r == null || !IsField(r.FieldName) || !seen.Add(r.FieldName))
                { result.Add(Failure(r?.FieldName, "unknown/repeated save activity scalar")); continue; }
                bool active = r.FieldName == "Active";
                if (r.Ownership != StateOwnershipKind.SessionRuntime || !r.Serialized ||
                    r.Lane != (active ? StateFieldLane.SenderSessionRuntime : StateFieldLane.Envelope) ||
                    r.Disposition != (active ? StateFieldDisposition.InstallSenderSession : StateFieldDisposition.ConsumeAsFraming) ||
                    r.AnchorKind != StateFieldAnchor.ManualSaveActivityField || r.AnchorName != r.FieldName ||
                    r.CaptureToken != (active ? "bool active" : "Op.ManualSaveActivity") ||
                    r.CodecToken != (active ? "writer.Write((byte)(active ? 1 : 0));" : "new MsgWriter(Op.ManualSaveActivity, 2)") ||
                    r.CaptureFile != "Multiplayer/Session/ManualSaveActivityCodec.cs" || r.CodecFile != r.CaptureFile ||
                    r.InstallToken != (active ? "RemoteSaveStartedAt[sender.m_SteamID] = now;" : "") ||
                    r.InstallFile != (active ? "Multiplayer/Session/ManualSaveIndicatorSync.cs" : "") ||
                    !string.IsNullOrEmpty(r.SerializationCondition)) result.Add(Failure(r.FieldName, "save activity owner or source role drift"));
            }
            if (!seen.Contains("Opcode") || !seen.Contains("Active")) result.Add(Failure("shape", "exact two-byte activity frame required"));
            return result.ToArray();
        }
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read)
        {
            var result = new List<StateFieldDiagnostic>();
            string codec = read?.Invoke("Multiplayer/Session/ManualSaveActivityCodec.cs") ?? "";
            string sink = read?.Invoke("Multiplayer/Session/ManualSaveIndicatorSync.cs") ?? "";
            foreach (var pin in new[]
            {
                new[] { codec, "internal static byte[] Write(", "!EnsureCoverage()" },
                new[] { codec, "internal static bool TryRead(", "reader.Length != 2" },
                new[] { codec, "internal static bool TryRead(", "value > 1" },
                new[] { sink, "public static void HandleRemote(", "ManualSaveActivityCodec.TryRead" },
                new[] { sink, "public static void HandleRemote(", "if (!current()) return;" },
                new[] { sink, "private static void Broadcast(", "reliable.TryQueueGuardedBatch" }
            })
                if (!ControlFieldSourcePin.ContainsInMethod(pin[0], pin[1], pin[2])) result.Add(Failure(pin[1], "missing method-local guard " + pin[2]));
            return result.ToArray();
        }
        private static StateFieldDiagnostic Failure(string name, string message) => new StateFieldDiagnostic(
            StateFieldDiagnosticCode.WireVocabularyMismatch, StateFieldManifest.ManualSaveActivityPayloadId, name ?? "", message);
    }

    internal static class ControlFieldSourcePin
    {
        internal static bool ContainsInMethod(string source, string marker, string token)
        {
            int start = source.IndexOf(marker, StringComparison.Ordinal), depth = 0;
            int open = start < 0 ? -1 : source.IndexOf('{', start);
            if (open >= 0) for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0)
                    return source.Substring(start, i - start + 1).IndexOf(token, StringComparison.Ordinal) >= 0;
            }
            return false;
        }
    }
}
